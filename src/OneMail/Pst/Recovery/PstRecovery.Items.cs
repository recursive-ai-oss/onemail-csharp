using System.Security.Cryptography;
using System.Buffers.Binary;
using System.Linq;
using RecursiveAI.OneMail.Mapi;
using RecursiveAI.OneMail.Pst.Messaging;
using RecursiveAI.OneMail.Pst.Ndb;
using RecursiveAI.OneMail.Recovery;

namespace RecursiveAI.OneMail.Pst.Recovery;

public sealed partial class PstRecovery
{
    private const uint NidRootFolder = 0x122;

    private readonly Dictionary<uint, FolderFact> _unreachedFolders = [];
    private readonly Dictionary<string, string?> _classByPath = new(StringComparer.Ordinal);

    // The longest folder path kept, and the most folders one path names. Every folder keeps its own path, so long names down a deep tree
    // would otherwise take memory in proportion to the depth squared.
    private const int MaxPathChars = 32 * 1024;
    private const int MaxPathParts = 512;

    // A folder name or container class is a few characters; a much larger value is damage, and every path below the folder would repeat it.
    private const long MaxFolderTextBytes = 64 * 1024;

    private long Marker() => _file.Defects.Count + _file.DroppedDefects + (_store?.Defects.Count ?? 0) + (_store?.DroppedDefects ?? 0);

    // ---- hierarchy ----

    // Which messages the live folders list, and whether each folder's table read cleanly. A message the node tree holds that no table lists is
    // soft-deleted only when the tables around it are trustworthy; a damaged table says nothing about its rows.
    private void WalkHierarchy(CancellationToken ct)
    {
        if (_store!.Root is null)
        {
            _hierarchyClean = false;
            return;
        }

        long start = Marker();
        long tables = 0;
        var walk = new PstWalkState { LimitsBytes = true };
        foreach (PstFolder f in _store.EnumerateFolders(ct))
        {
            DropOversized(f, MapiPid.DisplayName, f.Nid);
            DropOversized(f, 0x3613, f.Nid);
            string path = f.ParentFolder is { } up ? ChildPath(_folders[up.Nid.Value].Path, f.Name ?? string.Empty, f.Nid) : string.Empty;
            if (f.IsSearchFolder)
            {
                Remember(f.Nid.Value, new FolderFact(path, f.ContainerClass, true));
                continue;
            }

            long t0 = Marker();
            foreach (Nid id in f.MessageIds(PstMessageSet.All, walk, ct))
            {
                _listed.Add(id.Value);
            }

            long delta = Marker() - t0;
            tables += delta;
            Remember(f.Nid.Value, new FolderFact(path, f.ContainerClass, delta == 0));
        }

        _hierarchyClean = Marker() - start - tables == 0;
    }

    // The parent's path and the name, or the parent's path alone when the two would be too long: the folder's items are then filed there.
    private string ChildPath(string parent, string name, Nid nid)
    {
        int parts = 1 + parent.AsSpan().Count('/') + name.AsSpan().Count('/');
        if (parent.Length + 1L + name.Length > MaxPathChars || parts > MaxPathParts)
        {
            Defect(PstRecoveryDefectKind.LimitReached, 0, $"folder {nid}: its path would be longer than {MaxPathChars} characters or {MaxPathParts} folders; the folder's own name is left out of it");
            return parent;
        }

        return parent.Length == 0 ? name : parent + "/" + name;
    }

    private void Remember(uint nid, FolderFact fact)
    {
        _folders[nid] = fact;
        _classByPath.TryAdd(fact.Path, fact.ContainerClass);
    }

    private void DropOversized(MapiObject o, ushort id, Nid nid)
    {
        foreach (MapiProperty p in o.Properties)
        {
            if (p.Tag.Id == id && p.Source is PstLazyValue lazy && lazy.EncodedLength() > MaxFolderTextBytes)
            {
                o.Properties.Remove(p.Tag);
                Defect(PstRecoveryDefectKind.LimitReached, 0, $"folder {nid}: property {p.Tag} is larger than {MaxFolderTextBytes} bytes and is left out");
                return;
            }
        }
    }

    // The folder path of a node the hierarchy did not reach, from the parent links in the node tree.
    private FolderFact FolderOf(uint nid, int depth = 0)
    {
        if (nid == NidRootFolder)
        {
            return new FolderFact(string.Empty, null, true);
        }

        if (_folders.TryGetValue(nid, out FolderFact? known))
        {
            return known;
        }

        if (_unreachedFolders.TryGetValue(nid, out FolderFact? cached))
        {
            return cached;
        }

        FolderFact result;
        if (depth > 32)
        {
            Defect(PstRecoveryDefectKind.LimitReached, 0, $"the chain of parent folders above node {new Nid(nid)} is longer than 32 or loops; the folders further up are left out of the path");
        }

        if (depth > 32 || !_entries.TryGetValue(nid, out NodeEntry e) || new Nid(nid).Type != NidType.NormalFolder)
        {
            result = new FolderFact(string.Empty, null, false);
        }
        else
        {
            string? name = null;
            string? cls = null;
            if (_store!.TryGetFolder(new Nid(nid), out PstFolder? pf) && pf is not null)
            {
                DropOversized(pf, MapiPid.DisplayName, pf.Nid);
                DropOversized(pf, 0x3613, pf.Nid);
                name = pf.Name;
                cls = pf.ContainerClass;
            }

            string parent = FolderOf(e.Parent.Value, depth + 1).Path;
            string leaf = string.IsNullOrEmpty(name) ? "Folder " + nid.ToString("x", System.Globalization.CultureInfo.InvariantCulture) : name.Replace('/', '_');
            result = new FolderFact(ChildPath(parent, leaf, new Nid(nid)), cls, false);
        }

        _unreachedFolders[nid] = result;
        _classByPath.TryAdd(result.Path, result.ContainerClass);
        return result;
    }

    // ---- blocks no node names ----

    // Messages whose property context is in a block that neither the live nor any stale node refers to. The block of a node is accounted for by walking
    // the node's data and subnode trees; what is left over and starts like a property context is a candidate.
    private void FindNodelessMessages(NdbRecoveredIndex index, IEnumerable<NodeEntry> reached, IEnumerable<NodeEntry> best, IEnumerable<NodeEntry> old, CancellationToken ct)
    {
        // One walker for every node: a block already met, and so everything below it, is not walked again.
        var referenced = new PstNodeWalker(_file, int.MaxValue, readLeaves: false);
        void Account(NodeEntry e) => referenced.Walk(e);

        foreach (NodeEntry e in reached)
        {
            ct.ThrowIfCancellationRequested();
            Account(e);
        }

        foreach (NodeEntry e in best)
        {
            Account(e);
        }

        foreach (NodeEntry e in old)
        {
            Account(e);
        }

        byte[] buf = new byte[_file.MaxBlockDataSize];
        HashSet<UInt128>? live = null;
        var candidates = new List<BlockEntry>();
        foreach (BlockEntry b in index.Blocks.Values)
        {
            ct.ThrowIfCancellationRequested();
            if (b.Bid.IsInternal || referenced.HasVisited(b.Bid))
            {
                continue;
            }

            if (!_file.TryReadBlock(b, buf, out int len, out NdbCheck check) || !(check.SignatureValid && check.CrcValid))
            {
                continue;
            }

            // MS-PST 2.3.1.1 HNHDR: ibHnpm (2), bSig 0xEC, bClientSig; 0xBC is a property context (2.3.1.2).
            if (len < 12 || buf[2] != 0xEC || buf[3] != 0xBC)
            {
                continue;
            }

            live ??= LiveMessageFingerprints(reached, buf);
            if (live.Contains(Fingerprint(buf.AsSpan(0, len))))
            {
                continue;
            }

            candidates.Add(b);
        }

        foreach (BlockEntry b in candidates)
        {
            uint alias = NewFake(NidType.NormalMessage);
            var entry = new NodeEntry(new Nid(alias), b.Bid, default, default);
            index.Nodes[alias] = entry;
            _entries[alias] = entry;
            _nodeless[alias] = !_nodesIntact || (_blocksIntact && (_liveBlocks?.Contains(b.Bid.Normalized.Value) ?? false));
        }
    }

    private static UInt128 Fingerprint(ReadOnlySpan<byte> data) => BinaryPrimitives.ReadUInt128LittleEndian(SHA256.HashData(data));

    private HashSet<UInt128> LiveMessageFingerprints(IEnumerable<NodeEntry> reached, byte[] buf)
    {
        var set = new HashSet<UInt128>();
        foreach (NodeEntry e in reached)
        {
            if (e.Nid.Type is not (NidType.NormalMessage or NidType.AssocMessage) || e.Data.IsNull || e.Data.IsInternal)
            {
                continue;
            }

            if (_file.Blocks.TryGet(e.Data, out BlockEntry be) && _file.TryReadBlock(be, buf, out int len, out _))
            {
                set.Add(Fingerprint(buf.AsSpan(0, len)));
            }
        }

        return set;
    }

    // ---- items ----

    /// <summary>
    /// Enumerates the recoverable messages in node ID order, one at a time. Without <see cref="PstRecoveryOptions.Forensic"/>: messages the live
    /// structure reaches and messages rebuilt from a damaged index. With it: also soft-deleted, stale, superseded and free-space messages.
    /// </summary>
    /// <param name="cancellationToken">Cancels the walk.</param>
    /// <returns>The items; each message is valid until the recovery is disposed. Never throws for malformed content.</returns>
    public IEnumerable<PstRecoveredItem> EnumerateItems(CancellationToken cancellationToken = default)
    {
        var ids = new List<uint>(_entries.Count);
        foreach (uint nid in _entries.Keys)
        {
            if (new Nid(nid).Type is NidType.NormalMessage or NidType.AssocMessage)
            {
                ids.Add(nid);
            }
        }

        ids.Sort();
        int emitted = 0;

        // Items may share blocks, and each lists where its blocks lie: the ranges listed over all items are bounded by what the file holds.
        long rangesLeft = (_file.Length / 16) + 65536;
        var shared = new PstNodeWalker.Shared(4 * rangesLeft);
        var walk = new PstWalkState { LimitsBytes = true };
        foreach (uint nid in ids)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (emitted >= _options.MaxItems)
            {
                yield break;
            }

            PstRecoveredItem? item = Classify(nid, walk, shared, ref rangesLeft);
            if (item is not null)
            {
                emitted++;
                yield return item;
            }
        }
    }

    private PstRecoveredItem? Classify(uint nid, PstWalkState walk, PstNodeWalker.Shared shared, ref long rangesLeft)
    {
        NodeEntry entry = _entries[nid];
        bool forensic = _options.Forensic;
        RecoveryStatus status;
        bool inFolder;
        string reason;
        var kinds = new List<PstRecoveryDefectKind>();
        uint folderNid = entry.Parent.Value;
        FolderFact folder;

        if (_reached.Contains(nid))
        {
            folder = FolderOf(folderNid);
            bool listed = _listed.Contains(nid);
            _folders.TryGetValue(folderNid, out FolderFact? hf);
            if (listed)
            {
                status = RecoveryStatus.Live;
                reason = "reached by the node tree and listed by its folder";
                inFolder = true;
            }
            else if (hf is not null && hf.TableClean && _hierarchyClean)
            {
                if (!forensic)
                {
                    return null;
                }

                status = RecoveryStatus.SoftDeleted;
                reason = "the node tree holds the message but its folder's contents table does not list it";
                kinds.Add(PstRecoveryDefectKind.NotListedByFolder);
                inFolder = false;
            }
            else if (hf is null && _hierarchyClean && _nodesIntact)
            {
                if (!forensic)
                {
                    return null;
                }

                status = RecoveryStatus.SoftDeleted;
                reason = "the node tree holds the message but its folder is no longer in the folder hierarchy";
                kinds.Add(PstRecoveryDefectKind.FolderNotInHierarchy);
                inFolder = false;
            }
            else
            {
                status = RecoveryStatus.Live;
                reason = "reached by the node tree; whether its folder still lists it could not be read";
                kinds.Add(PstRecoveryDefectKind.ListingUnknown);
                inFolder = true;
            }
        }
        else if (_rebuilt.Contains(nid))
        {
            folder = FolderOf(folderNid);
            status = RecoveryStatus.Orphaned;
            reason = "node index entry rebuilt from a scan of the file; the node tree does not reach it";
            kinds.Add(PstRecoveryDefectKind.IndexEntryRebuilt);
            inFolder = true;
        }
        else if (_stale.Contains(nid))
        {
            folder = FolderOf(folderNid);
            status = RecoveryStatus.Orphaned;
            reason = "named only by an older page of the node tree; the live tree no longer holds the node";
            inFolder = false;
        }
        else if (_superseded.Contains(nid))
        {
            folder = FolderOf(folderNid);
            status = RecoveryStatus.Orphaned;
            reason = "an earlier version of a node the live tree holds under another data block";
            kinds.Add(PstRecoveryDefectKind.SupersededVersion);
            inFolder = false;
        }
        else if (_nodeless.TryGetValue(nid, out bool listedByBlockTree))
        {
            folder = new FolderFact(string.Empty, null, false);
            status = listedByBlockTree ? RecoveryStatus.Orphaned : RecoveryStatus.FreeSpace;
            reason = listedByBlockTree
                ? "a message block the block tree still lists that no node refers to"
                : "a message block no node and no block tree entry refers to";
            kinds.Add(PstRecoveryDefectKind.SubnodesNotFound);
            inFolder = false;
        }
        else
        {
            return null;
        }

        long losses = _file.Losses;
        _store!.Context.Unreadable = [];
        PstMessage? message = _store.OpenMessage(new Nid(nid), null, "nid " + new Nid(nid), walk);
        if (message?.MessageClass is null)
        {
            // A block that only looks like a property context is often a folder's or the store's, not a message: not worth a defect.
            if (!_nodeless.ContainsKey(nid))
            {
                _defects.Add(new PstRecoveryDefect(PstRecoveryDefectKind.NodeUnreadable, entry.Data.IsNull ? 0 : BlockOffset(entry.Data), $"node {new Nid(nid)} (data block {entry.Data}) does not read as a message"));
            }

            return null;
        }

        // Recipients, attachments, embedded messages and large values load on demand. All are asked for here, so that what a limit cuts or
        // cannot be found is known before the item is tagged.
        bool damaged = false;
        bool limited = false;
        Inspect(message, ref damaged, ref limited);
        damaged |= _file.Losses != losses;

        var walker = new PstNodeWalker(_file, _options.MaxBlocksPerItem, shared: shared);
        walker.Walk(entry);
        if (walker.Truncated || limited)
        {
            kinds.Add(PstRecoveryDefectKind.LimitReached);
        }

        if (limited)
        {
            _defects.Add(new PstRecoveryDefect(PstRecoveryDefectKind.LimitReached, BlockOffset(entry.Data), $"a limit left out or cut part of node {new Nid(nid)} (see the message's defects)"));
        }

        if (walker.Truncated)
        {
            _defects.Add(new PstRecoveryDefect(PstRecoveryDefectKind.LimitReached, BlockOffset(entry.Data), $"node {new Nid(nid)} uses more than {_options.MaxBlocksPerItem} blocks; the byte ranges of the rest are not listed"));
        }

        var lost = new List<ByteRange>(walker.Lost);
        foreach (Bid b in walker.Missing)
        {
            if (_damagedBlocks.TryGetValue(b.Normalized.Value, out ByteRange r))
            {
                lost.Add(r);
            }
        }

        if (walker.HasMissing || walker.HasDamaged)
        {
            kinds.Add(walker.HasDamaged ? PstRecoveryDefectKind.BlockDamaged : PstRecoveryDefectKind.BlockMissing);
            if (status != RecoveryStatus.FreeSpace)
            {
                status = RecoveryStatus.Partial;
                reason += "; " + Math.Max(1, walker.Missing.Count + walker.Damaged.Count) + " block(s) it needs are missing or damaged";
            }
        }
        else if (damaged || limited || walker.Truncated)
        {
            if (damaged)
            {
                kinds.Add(PstRecoveryDefectKind.MessageDamaged);
            }

            if (status is RecoveryStatus.Live)
            {
                status = RecoveryStatus.Partial;
                reason += damaged ? "; the messaging layer repaired or skipped part of it" : "; a limit left part of it unread";
            }
        }

        // Block ranges past the end of a truncated file are not in the file; what is left of them is the part that was.
        long length = _file.Length;
        var clipped = new List<ByteRange>(lost.Count);
        foreach (ByteRange l in lost)
        {
            if (l.Offset < length)
            {
                clipped.Add(new ByteRange(l.Offset, Math.Min(l.Length, length - l.Offset)));
            }
        }

        lost = [.. RecoveryProvenance.Merge(clipped)];
        IReadOnlyList<ByteRange> ranges = RecoveryProvenance.Merge(walker.Ranges);
        long most = Math.Max(16, rangesLeft);
        bool shortened = ranges.Count + (long)lost.Count > most;
        if (shortened)
        {
            ranges = [.. ranges.Take((int)most)];
            lost = [.. lost.Take((int)(most - ranges.Count))];
        }

        if (shortened || walker.Unlisted)
        {
            kinds.Add(PstRecoveryDefectKind.LimitReached);
            _defects.Add(new PstRecoveryDefect(PstRecoveryDefectKind.LimitReached, BlockOffset(entry.Data), $"not every byte range of node {new Nid(nid)} is listed: together the items name more ranges than the file holds blocks, which only items sharing blocks do"));
        }

        rangesLeft -= ranges.Count + lost.Count;
        long at = ranges.Count > 0 ? ranges[0].Offset : 0;
        var mail = new List<MailDefect>(kinds.Count);
        foreach (PstRecoveryDefectKind k in kinds)
        {
            mail.Add(new MailDefect(DefectFamily, k.ToString(), at, false));
        }

        bool real = _reached.Contains(nid) || _rebuilt.Contains(nid) || _stale.Contains(nid);
        var provenance = new RecoveryProvenance(status)
        {
            Format = MailFormat.Pst,
            Ranges = ranges,
            Lost = lost,
            Defects = mail,
            Nid = real ? nid : null,
            Bid = entry.Data.Value,
            Reason = reason,
        };
        return new PstRecoveredItem(message, provenance, folder.Path, inFolder, new Nid(nid).Type == NidType.AssocMessage);
    }

    private long BlockOffset(Bid bid) => _file.Blocks.TryGet(bid, out BlockEntry e) ? (long)e.Block.Ib : 0;

    // Loads everything the message holds and says whether something is missing (damaged) or was left out by a limit (limited).
    private void Inspect(MapiMessage m, ref bool damaged, ref bool limited)
    {
        InspectValues(m, ref damaged, ref limited);
        foreach (MapiRecipient r in m.Recipients)
        {
            InspectValues(r, ref damaged, ref limited);
            Note(r.Defects, ref damaged, ref limited);
        }

        foreach (MapiAttachment a in m.Attachments)
        {
            InspectValues(a, ref damaged, ref limited);
            if (a.EmbeddedMessage is { } embedded)
            {
                Inspect(embedded, ref damaged, ref limited);
            }

            Note(a.Defects, ref damaged, ref limited);
        }

        Note(m.Defects, ref damaged, ref limited);
    }

    private void InspectValues(MapiObject o, ref bool damaged, ref bool limited)
    {
        foreach (MapiProperty p in o.Properties)
        {
            // A name from the store's damaged name map is gone from every item that uses it.
            damaged |= _namesDamaged && p.Tag.Id >= 0x8000 && p.Name is null;

            if (p.Source is not PstLazyValue lazy)
            {
                continue;
            }

            // Admit reports what a message may not load; a value longer than MaxValueBytes reads as empty when asked for. Nothing is read here: a
            // block that fails when read is found by the walk of the node's blocks.
            if (!lazy.Admit())
            {
                limited = true;
                continue;
            }

            (bool complete, long length) = lazy.Inspect();
            limited |= length > _store!.Context.Ltp.MaxValueBytes;
            damaged |= !complete;
        }
    }

    private static void Note(IReadOnlyList<MapiDefect> defects, ref bool damaged, ref bool limited)
    {
        foreach (MapiDefect d in defects)
        {
            if (d.Kind == MapiDefectKind.LimitReached)
            {
                limited = true;
            }
            else if (Conversion.SourceLosses.IsLoss(d) || d.Kind is MapiDefectKind.NodeMissing or MapiDefectKind.ContextUnreadable or MapiDefectKind.ValueUnreadable or MapiDefectKind.LowerLayerDefect
                or MapiDefectKind.EmbeddedObjectMissing or MapiDefectKind.EmbeddingTooDeep)
            {
                damaged = true;
            }
        }
    }
}
