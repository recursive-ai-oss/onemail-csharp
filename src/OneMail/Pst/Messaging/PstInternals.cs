using System.Buffers.Binary;
using System.Text;
using RecursiveAI.OneMail.Mapi;
using RecursiveAI.OneMail.Pst.Ltp;
using RecursiveAI.OneMail.Pst.Ndb;

namespace RecursiveAI.OneMail.Pst.Messaging;

/// <summary>State shared by everything read from one open store: the file, the limits, the name map and the store's defect list.</summary>
internal sealed class PstContext
{
    private const int MaxObjectDefects = 1000;
    private const int MaxObjectDefectsOnceFull = 16;

    private readonly List<MapiDefect> _defects = [];

    public PstContext(NdbFile file, PstReaderOptions options)
    {
        _file = file;
        Options = options;
        Ltp = options.Ltp ?? new LtpOptions();
    }

    private readonly NdbFile _file;

    /// <summary>Set for the view of a writable store.</summary>
    public PstViewLink? Link { get; set; }

    public NdbFile File => Link?.File ?? _file;

    /// <summary>How often the file has changed under this context; 0 unless a writable store has committed or rolled back.</summary>
    public long Version => Link?.Editor.Generation ?? 0;

    /// <summary>
    /// Notes, when an object is read from a writable store's view, which of its blocks are already missing, so that <see cref="EnsureHeld"/> does not
    /// take damage for a removal. Reading such a part then reports the damage, as it would have before any commit.
    /// </summary>
    public PstNode AsRead(PstNode node) => Link is null ? node : node with { DataMissing = !Holds(node.Data), SubMissing = !Holds(node.Sub) };

    /// <summary>
    /// Called before anything is read on demand through an object's node. Blocks are never rewritten and BIDs never reused (MS-PST 2.2.2.2),
    /// so while the object's blocks are in the block tree, what it reads is what it was when the object was read.
    /// </summary>
    public void EnsureHeld(in PstNode node)
    {
        if (Link is null)
        {
            return;
        }

        EnsureOpen();
        if (Link.Editor.Generation != 0 && !((node.DataMissing || Holds(node.Data)) && (node.SubMissing || Holds(node.Sub))))
        {
            throw new PstContentGoneException("A commit has replaced or deleted this item since it was read from the writable store's View, and the part asked for was not read before then. Open the item again from View.");
        }
    }

    public bool FolderDeleted(Nid folder) => Link is { Closed: false } && Link.Editor.Generation != 0 && !File.Nodes.TryGet(folder, out _);

    /// <summary>The same for a folder's tables, which are listed again after every change to them.</summary>
    public void EnsureFolder(Nid folder)
    {
        if (Link is null)
        {
            return;
        }

        EnsureOpen();
        if (FolderDeleted(folder))
        {
            throw new PstContentGoneException("This folder was deleted by a commit since it was read from the writable store's View.");
        }
    }

    private void EnsureOpen()
    {
        ObjectDisposedException.ThrowIf(Link!.Closed, typeof(PstWritableStore));
        if (Link.Editor.Failed)
        {
            throw new PstContentGoneException("A write to this store failed, so what was not read before then cannot be trusted. Open the file again.");
        }
    }

    private bool Holds(Bid bid) => bid.IsNull || File.Blocks.TryGet(bid, out _);

    public PstReaderOptions Options { get; }

    public LtpOptions Ltp { get; }

    private PstNameMap _names = PstNameMap.Empty;

    public PstNameMap Names
    {
        get => Link?.Names ?? _names;
        set => _names = value;
    }

    /// <summary>Whether a folder table row that names no node may be answered by the folder's unlisted nodes.</summary>
    public bool NodesDecide { get; set; } = true;

    /// <summary>The expanded size of the file's content, at most <paramref name="times"/> its length.</summary>
    public long ContentBytes(int times) => File.ContentBytes(times);

    // What has been opened one by one, by NID or through a folder's own list, rather than by a walk over the store. Each is counted once.
    private PstWalkState _opened = new() { LimitsBytes = true };

    // The version of the file the tallies count. A commit changes what there is to count, so they start over.
    private long _tallied;

    private void Renew()
    {
        if (_tallied != Version)
        {
            _tallied = Version;
            _opened = new() { LimitsBytes = true };
            _folders.Clear();
            _folderBytes = 0;
        }
    }

    /// <summary>
    /// The tally a message opened outside a walk counts against: by NID (folder 0) or through a folder's own list. It runs on while the caller
    /// goes on to messages it has not opened, as a pass over the store does, and starts again when the caller comes back to one: a message
    /// opened again, or a folder listed again. So a store held open for long does not run into the limit by being used.
    /// </summary>
    public PstWalkState Tally(uint folder, Nid message)
    {
        Renew();
        if (!_opened.Add(message, folder))
        {
            _opened = new() { LimitsBytes = true };
            _opened.Add(message, folder);
        }

        return _opened;
    }

    private const long FolderFloor = 32L << 20;
    private const long MostPerFolder = 2 << 20;
    private readonly HashSet<uint> _folders = [];
    private long _folderBytes;

    /// <summary>
    /// Counts the heap of a folder (or the store) about to be read in full, once for each NID. Folders may share one heap, so together they
    /// are bounded: at twice the file's content, which folders each with a heap of its own stay under, or 32 MiB.
    /// </summary>
    public bool TryTakeFolder(uint nid, long heap)
    {
        Renew();
        if (_folders.Contains(nid))
        {
            return true;
        }

        // No folder costs more than this: its walk and the values it holds are limited.
        long bytes = Math.Min(heap, MostPerFolder);
        if (bytes > FolderFloor - _folderBytes && bytes > (2 * Math.Min(ContentBytes(32), long.MaxValue / 2)) - _folderBytes)
        {
            return false;
        }

        _folderBytes += bytes;
        _folders.Add(nid);
        return true;
    }

    private Dictionary<uint, List<Nid>>? _childNodes;
    private NdbFile? _childNodesOf;

    /// <summary>The folder and message nodes whose node tree entry names <paramref name="folder"/> as parent. The index is built on first use, which only a damaged file needs.</summary>
    public IReadOnlyList<Nid> ChildNodes(Nid folder)
    {
        if (_childNodes is null || _childNodesOf != File)
        {
            _childNodesOf = File;
            _childNodes = [];
            foreach (NodeEntry e in File.Nodes)
            {
                if (e.Nid.Type is NidType.NormalFolder or NidType.SearchFolder or NidType.NormalMessage or NidType.AssocMessage)
                {
                    if (!_childNodes.TryGetValue(e.Parent.Value, out List<Nid>? list))
                    {
                        _childNodes[e.Parent.Value] = list = [];
                    }

                    list.Add(e.Nid);
                }
            }
        }

        return _childNodes.TryGetValue(folder.Value, out List<Nid>? children) ? children : [];
    }

    public IReadOnlyList<MapiDefect> Defects => _defects;

    /// <summary>When set (by recovery), collects the values that could not be read and are kept empty.</summary>
    public HashSet<(MapiObject Owner, ushort Id)>? Unreadable { get; set; }

    private readonly List<MapiDefect> _containerLosses = [];

    /// <summary>What was lost outside any one message: folders, and messages that could not be returned at all.</summary>
    public IReadOnlyList<MapiDefect> ContainerLosses => _containerLosses;

    public void Lose(MapiDefect defect)
    {
        if (_containerLosses.Count < 100 && !_containerLosses.Contains(defect))
        {
            _containerLosses.Add(defect);
        }
    }

    public int Dropped { get; private set; }

    public void Report(MapiObject? owner, MapiDefectKind kind, string location, long offset, string detail)
    {
        var d = new MapiDefect(kind, location, offset, detail);
        // One object's list is bounded too, and more tightly once the store's list is full: many objects may share what is wrong.
        if (owner is not null && owner.Defects.Count < (_defects.Count < Options.MaxDefects ? MaxObjectDefects : MaxObjectDefectsOnceFull))
        {
            owner.AddDefect(d);
        }

        // A value of a folder is its name or its like, not a message; a folder nested past the limit takes its messages with it.
        if (owner is null or PstFolder
            && ((kind != MapiDefectKind.ValueUnreadable && Conversion.SourceLosses.IsLoss(d))
                || (kind == MapiDefectKind.FolderLoop && detail.Contains("nested deeper", StringComparison.Ordinal))))
        {
            Lose(d);
        }

        if (_defects.Count >= Options.MaxDefects)
        {
            Dropped++;
            return;
        }

        _defects.Add(d);
        if (_defects.Count == Options.MaxDefects)
        {
            _defects.Add(new MapiDefect(MapiDefectKind.DefectLimitReached, string.Empty, 0, $"more than {Options.MaxDefects} defects; the rest are only counted"));
        }
    }

    /// <summary>Passes on what the lists-tables-properties layer found in a heap, once the object that used it is read.</summary>
    public void ReportHeap(MapiObject? owner, string location, HeapNode heap)
    {
        foreach (LtpDefect d in heap.Defects)
        {
            Report(owner, MapiDefectKind.LowerLayerDefect, location, d.Offset, d.Kind + ": " + d.Detail);
        }
    }

    public void ReportLtp(MapiObject? owner, string location, IReadOnlyList<LtpDefect> defects)
    {
        foreach (LtpDefect d in defects)
        {
            Report(owner, MapiDefectKind.LowerLayerDefect, location, d.Offset, d.Kind + ": " + d.Detail);
        }
    }
}

/// <summary>Where a heap-on-node lives: the data and subnode blocks of a node or subnode.</summary>
internal readonly record struct PstNode(Bid Data, Bid Sub)
{
    /// <summary>Blocks the node named that the block tree did not list when the object was read: damage, which no commit caused.</summary>
    public bool DataMissing { get; init; }

    /// <summary>The same for the subnode block.</summary>
    public bool SubMissing { get; init; }

    public bool TryOpenHeap(PstContext ctx, out HeapNode? heap, out IReadOnlyList<LtpDefect> defects) =>
        HeapNode.TryOpen(ctx.File, Data, Sub, out heap, out defects, ctx.Ltp);

    public static PstNode Of(in NodeEntry e) => new(e.Data, e.Sub);

    public static PstNode Of(in SubnodeEntry e) => new(e.Data, e.Sub);
}

/// <summary>
/// The name-to-ID map (MS-PST 2.4.7): a property context at NID_NAME_TO_ID_MAP whose entry, GUID and string streams give the
/// (property set, number or string) behind each named property ID. The hash buckets only speed up searches and are not read.
/// </summary>
internal sealed class PstNameMap
{
    public const uint NidNameToIdMap = 0x61;
    private const int MaxNameChars = 4096;
    private const ushort PidTagNameidStreamGuid = 0x0002;
    private const ushort PidTagNameidStreamEntry = 0x0003;
    private const ushort PidTagNameidStreamString = 0x0004;

    public static readonly PstNameMap Empty = new([]);

    private readonly Dictionary<ushort, MapiNamedProperty> _names;

    private PstNameMap(Dictionary<ushort, MapiNamedProperty> names) => _names = names;

    public int Count => _names.Count;

    public MapiNamedProperty? Get(ushort id) => _names.TryGetValue(id, out MapiNamedProperty n) ? n : null;

    public IEnumerable<KeyValuePair<ushort, MapiNamedProperty>> Entries => _names;

    public static PstNameMap Read(PstContext ctx)
    {
        if (!ctx.File.Nodes.TryGet(new Nid(NidNameToIdMap), out _))
        {
            return Empty;
        }

        if (!PropertyContext.TryOpen(ctx.File, new Nid(NidNameToIdMap), out PropertyContext? pc, out IReadOnlyList<LtpDefect> why, ctx.Ltp) || pc is null)
        {
            ctx.ReportLtp(null, "nid 0x61", why);
            ctx.Report(null, MapiDefectKind.ContextUnreadable, "nid 0x61", 0, "the name-to-ID map is not a readable property context; named properties stay unresolved");
            return Empty;
        }

        using (pc)
        {
            // The streams are bounded by what the limit on named properties can use; a damaged file can claim hundreds of megabytes.
            int limit = Math.Clamp(ctx.Options.MaxNamedProperties, 0, 0x8000);
            byte[] guids = ReadStream(ctx, pc, PidTagNameidStreamGuid, 16 * 0x8000);
            byte[] entries = ReadStream(ctx, pc, PidTagNameidStreamEntry, 8 * (limit + 1));
            byte[] strings = ReadStream(ctx, pc, PidTagNameidStreamString, 16 << 20);
            var names = new Dictionary<ushort, MapiNamedProperty>();
            var texts = new Dictionary<uint, string>();
            long textLeft = strings.Length;
            int refused = 0;
            int count = Math.Min(entries.Length / 8, Math.Max(0, ctx.Options.MaxNamedProperties));
            if (entries.Length / 8 > count)
            {
                ctx.Report(null, MapiDefectKind.LimitReached, "nid 0x61", count * 8L, $"more than {count} named properties; only the first {count} are read");
            }

            if ((entries.Length % 8) != 0)
            {
                ctx.Report(null, MapiDefectKind.NamedPropertyEntryStreamInvalid, "nid 0x61", entries.Length, "the entry stream's length is not a multiple of eight; the partial entry is ignored");
            }

            for (int i = 0; i < count; i++)
            {
                ReadOnlySpan<byte> e = entries.AsSpan(i * 8, 8);
                uint dw = BinaryPrimitives.ReadUInt32LittleEndian(e);
                ushort word = BinaryPrimitives.ReadUInt16LittleEndian(e[4..]);
                ushort propIdx = BinaryPrimitives.ReadUInt16LittleEndian(e[6..]);
                if (propIdx >= 0x7FFF)
                {
                    ctx.Report(null, MapiDefectKind.NamedPropertyEntryStreamInvalid, "nid 0x61", i * 8L, $"entry {i} has property index 0x{propIdx:X4}, which would leave the named range");
                    continue;
                }

                ushort id = (ushort)(0x8000 + propIdx);
                bool isString = (word & 1) != 0;
                int g = word >> 1;
                Guid set;
                if (g == 1)
                {
                    set = MapiPropertySets.Mapi;
                }
                else if (g == 2)
                {
                    set = MapiPropertySets.PublicStrings;
                }
                else if (g >= 3)
                {
                    long at = (g - 3L) * 16;
                    if (at + 16 > guids.Length)
                    {
                        ctx.Report(null, MapiDefectKind.NamedPropertyGuidStreamInvalid, "nid 0x61", i * 8L, $"entry {i} names GUID index {g - 3}, past the end of the GUID stream");
                        continue;
                    }

                    set = new Guid(guids.AsSpan((int)at, 16));
                }
                else
                {
                    set = Guid.Empty;
                }

                MapiNamedProperty name;
                if (isString)
                {
                    // MS-PST 2.4.7.4: dwPropertyID is the offset of a 4-byte byte length followed by UTF-16LE characters.
                    if (dw > strings.Length - 4L || BinaryPrimitives.ReadUInt32LittleEndian(strings.AsSpan((int)dw)) > strings.Length - dw - 4L)
                    {
                        ctx.Report(null, MapiDefectKind.NamedPropertyReferenceInvalid, "nid 0x61", i * 8L, $"entry {i} names a string at offset {dw}, outside the string stream");
                        continue;
                    }

                    int len = (int)BinaryPrimitives.ReadUInt32LittleEndian(strings.AsSpan((int)dw)) & ~1;

                    // Any number of entries may name one string, or strings that overlap: each string is decoded once, and all of
                    // them together hold no more than the stream does.
                    if (!texts.TryGetValue(dw, out string? text))
                    {
                        if (len > 2 * MaxNameChars || len > textLeft)
                        {
                            refused++;
                            continue;
                        }

                        textLeft -= len;
                        texts[dw] = text = Encoding.Unicode.GetString(strings, (int)dw + 4, len);
                    }

                    name = new MapiNamedProperty(set, text);
                }
                else
                {
                    name = new MapiNamedProperty(set, dw);
                }

                if (!names.TryAdd(id, name))
                {
                    ctx.Report(null, MapiDefectKind.NamedPropertyIndexMismatch, "nid 0x61", i * 8L, $"property index 0x{propIdx:X4} is named twice; the first name is kept");
                }
            }

            if (refused > 0)
            {
                ctx.Report(null, MapiDefectKind.LimitReached, "nid 0x61", 0, $"{refused} named properties stay without a name: a name is longer than {MaxNameChars} characters, or the names overlap and hold more than the string stream");
            }

            ctx.ReportHeap(null, "nid 0x61", pc.Heap);
            return new PstNameMap(names);
        }
    }

    private static byte[] ReadStream(PstContext ctx, PropertyContext pc, ushort id, int max)
    {
        if (!pc.TryGet(id, out PcProperty p))
        {
            return [];
        }

        long length = pc.GetValueLength(p);
        if (length < 0)
        {
            return [];
        }

        if (length <= max)
        {
            return pc.ReadValue(p) ?? [];
        }

        ctx.Report(null, MapiDefectKind.LimitReached, "nid 0x61", max, $"stream 0x{id:X4} of the name-to-ID map is longer than {max} bytes; the rest is not read");
        byte[] head = new byte[max];
        int read = pc.ReadValue(p, 0, head);
        return read == max ? head : head[..Math.Max(0, read)];
    }
}

/// <summary>Turns property context entries and table cells into <see cref="MapiProperty"/> values.</summary>
internal static class PstProperties
{
    /// <summary>Property IDs 0x67F2 and 0x67F3 are the table's own row identifier and row version (MS-PST 2.3.4.1), not properties of the object.</summary>
    public static bool IsRowBookkeeping(ushort id) => id is 0x67F2 or 0x67F3;

    /// <summary>The bytes of a value that is in memory; zero for one read on demand.</summary>
    public static long HeldBytes(MapiProperty p)
    {
        if (p.IsLazy)
        {
            return 0;
        }

        long bytes = 0;
        for (int i = 0; i < p.ValueCount; i++)
        {
            bytes += p.GetByteLength(i);
        }

        return bytes;
    }

    /// <summary>
    /// Makes the property for one reference. Values held in a heap allocation (at most a few KiB) are copied; values held in a
    /// subnode are read only when asked for. Multi-valued values are split into their elements.
    /// </summary>
    public static MapiProperty Make(PstContext ctx, PstNode node, HeapNode heap, MapiObject owner, string location, ushort id, ushort type, in LtpValueRef v)
    {
        var tag = new MapiTag(id, type);
        MapiNamedProperty? name = null;
        if (tag.IsNamed)
        {
            name = ctx.Names.Get(id);
            if (name is null)
            {
                ctx.Report(owner, MapiDefectKind.NamedPropertyUnmapped, location, 0, $"property ID 0x{id:X4} has no entry in the name-to-ID map; it is kept without a name");
            }
        }

        bool multi = LtpPropertyTypes.IsMultiValue(type);
        byte[] bytes;
        switch (v.Kind)
        {
            case LtpValueKind.Empty:
                bytes = [];
                break;
            case LtpValueKind.Inline:
                bytes = new byte[Math.Clamp(v.InlineSize, 0, 8)];
                for (int i = 0; i < bytes.Length; i++)
                {
                    bytes[i] = (byte)(v.InlineValue >> (8 * i));
                }

                break;
            case LtpValueKind.Heap:
                byte[]? read = heap.ReadValue(v);
                if (read is null)
                {
                    ctx.Report(owner, MapiDefectKind.ValueUnreadable, location, 0, $"the value of property 0x{id:X4}{type:X4} cannot be read; it is kept empty");
                    ctx.Unreadable?.Add((owner, id));
                }

                bytes = read ?? [];
                break;
            default:
                return MapiProperty.CreateLazy(tag, new PstLazyValue(ctx, node, v, type, owner, location), name);
        }

        if (!multi)
        {
            return MapiProperty.CreateOwned(tag, bytes, name);
        }

        return MapiProperty.CreateMulti(tag, PstLazyValue.Split(ctx, owner, location, type, bytes), name);
    }
}

/// <summary>The bytes of a value that lives in a subnode: read when first asked for, through a heap opened just for the read.</summary>
internal sealed class PstLazyValue(PstContext ctx, PstNode node, LtpValueRef value, ushort type, MapiObject owner, string location) : MapiValueSource
{
    private byte[][]? _elements;
    private long _length = -1;
    private bool _refused;

    private bool IsMulti => LtpPropertyTypes.IsMultiValue(type);

    /// <summary>True once the value is known not to be whole: blocks of it are gone or cannot be read. Set by the first use of the value.</summary>
    public bool IsIncomplete { get; private set; }

    private void Incomplete(string why)
    {
        IsIncomplete = true;
        ctx.Report(owner, MapiDefectKind.ValueUnreadable, location, 0, why);
    }

    public override int Count => IsMulti ? Elements().Length : 1;

    public override long GetLength(int index)
    {
        ctx.EnsureHeld(node);
        if (IsMulti)
        {
            return Elements()[index].Length;
        }

        Admit();
        return _length;
    }

    // The budget of the message the owner belongs to; folders and the store have none.
    private PstMessageBudget? Budget
    {
        get
        {
            for (MapiObject? o = owner; o is not null; o = o.Parent)
            {
                if (o is PstMessage m)
                {
                    return m.Budget;
                }
            }

            return null;
        }
    }

    private PstDamageWatch Watch() => new(ctx, Budget, owner, location);

    /// <summary>
    /// Counts the value against what its message may load, once, before its first use. The size is that of the blocks the data tree lists;
    /// no size the file declares is used. A value that does not fit reads as empty, with a <see cref="MapiDefectKind.LimitReached"/> defect.
    /// </summary>
    /// <returns>False when the value does not fit.</returns>
    public bool Admit()
    {
        if (_length >= 0)
        {
            return !_refused;
        }

        using var watch = Watch();

        if (!node.TryOpenHeap(ctx, out HeapNode? h, out _) || h is null)
        {
            _length = 0;
            return true;
        }

        using (h)
        {
            (long bytes, long blocks, bool cut, bool sized, bool incomplete) = Measure(h);
            if (Budget is { } budget)
            {

                // Each block listed costs something too: a tree may list an empty block any number of times.
                if (!budget.TryTake(bytes, PstMessageBudget.BlockCost * blocks))
                {
                    ctx.Report(owner, MapiDefectKind.LimitReached, location, 0, $"a value of {bytes} bytes is left empty: {budget.Limit}");
                    _refused = true;
                    IsIncomplete = true;
                    _length = 0;
                    return false;
                }
            }

            // A tree that could not be opened is asked for again, so that the heap says what is wrong with the value.
            _length = sized ? bytes : Math.Max(0, h.GetValueLength(value));
            if (incomplete)
            {
                Incomplete("a subnode value is not whole: blocks of it are missing");
            }

            if (cut)
            {
                ctx.Report(owner, MapiDefectKind.LimitReached, location, 0, $"a value is cut to {_length} bytes: its data tree lists blocks again beyond what the file holds, or more blocks than the limit");
            }

            return true;
        }
    }

    private (long Bytes, long Blocks, bool Cut, bool Sized, bool Incomplete) Measure(HeapNode h)
    {
        if (value.Kind == LtpValueKind.Subnode && h.Subnodes is { } subs && subs.TryGet(new Nid(value.Hnid), out SubnodeEntry entry))
        {
            bool sized = ctx.File.TryGetDataSize(entry.Data, out long length, out int leaves, out bool cut, out bool incomplete);
            return (length, leaves, cut, sized, incomplete);
        }

        // A value outside the node's own heap names a subnode (MS-PST 2.3.3.2); here there is none by that name.
        return (Math.Max(0, h.GetValueLength(value)), 0, false, false, value.Kind == LtpValueKind.Subnode);
    }

    /// <summary>
    /// The stored size of the value in bytes, a multi-valued one with its offsets, found without reading it. A data tree many values share is
    /// listed once.
    /// </summary>
    public long EncodedLength()
    {
        ctx.EnsureHeld(node);
        if (!node.TryOpenHeap(ctx, out HeapNode? h, out _) || h is null)
        {
            return 0;
        }

        using (h)
        {
            return Measure(h).Bytes;
        }
    }

    /// <summary>
    /// The stored size, and whether the value is all there: its subnode exists and its data tree lists every block, none cut off. Found without
    /// reading the data; a block that fails only when read is not seen here.
    /// </summary>
    public (bool Complete, long Length) Inspect()
    {
        ctx.EnsureHeld(node);
        if (!node.TryOpenHeap(ctx, out HeapNode? h, out _) || h is null)
        {
            return (false, 0);
        }

        using (h)
        {
            if (value.Kind != LtpValueKind.Subnode)
            {
                return (true, Math.Max(0, h.GetValueLength(value)));
            }

            if (h.Subnodes is not { } subs || !subs.TryGet(new Nid(value.Hnid), out SubnodeEntry entry))
            {
                return (false, 0);
            }

            long losses = ctx.File.Losses;
            bool opened = ctx.File.TryGetDataSize(entry.Data, out long length, out _, out bool cut, out bool incomplete);
            return (opened && !cut && !incomplete && ctx.File.Losses == losses, length);
        }
    }

    public override byte[] Read(int index)
    {
        ctx.EnsureHeld(node);
        if (IsMulti)
        {
            return Elements()[index];
        }

        if (!Admit())
        {
            return [];
        }

        using var watch = Watch();
        if (!node.TryOpenHeap(ctx, out HeapNode? h, out _) || h is null)
        {
            ctx.Report(owner, MapiDefectKind.ValueUnreadable, location, 0, "the heap holding a subnode value cannot be reopened; the value is empty");
            return [];
        }

        using (h)
        {
            byte[]? b = h.ReadValue(value);
            if (b is null)
            {
                ctx.Report(owner, MapiDefectKind.ValueUnreadable, location, 0, "a subnode value cannot be read (missing, damaged or over the size limit); it is empty");
            }

            return b ?? [];
        }
    }

    public override Stream OpenRead(int index)
    {
        ctx.EnsureHeld(node);
        using var watch = Watch();
        if (IsMulti)
        {
            return new MemoryStream(Elements()[index], writable: false);
        }

        if (!Admit() || !node.TryOpenHeap(ctx, out HeapNode? h, out _) || h is null)
        {
            return new MemoryStream([], writable: false);
        }

        return new PstValueStream(ctx, node, h, value, Math.Max(0, h.GetValueLength(value)), () => Incomplete("a subnode value cannot be read to its end"), Watch);
    }

    private byte[][] Elements()
    {
        if (_elements is null)
        {
            byte[] whole = [];
            using var watch = Watch();
            if (Admit() && node.TryOpenHeap(ctx, out HeapNode? h, out _) && h is not null)
            {
                using (h)
                {
                    if (h.ReadValue(value) is { } read)
                    {
                        whole = read;
                    }
                    else
                    {
                        ctx.Report(owner, MapiDefectKind.ValueUnreadable, location, 0, "a multi-valued property cannot be read; it has no elements");
                        foreach (MapiProperty p in owner.Properties)
                        {
                            if (ReferenceEquals(p.Source, this))
                            {
                                ctx.Unreadable?.Add((owner, p.Tag.Id));
                            }
                        }
                    }
                }
            }

            _elements = Split(ctx, owner, location, type, whole);
        }

        return _elements;
    }

    /// <summary>Splits a multi-valued blob (MS-PST 2.3.3.4) into its elements. A blob that does not hold what its header says keeps the elements that fit.</summary>
    public static byte[][] Split(PstContext ctx, MapiObject owner, string location, ushort type, byte[] blob)
    {
        if (blob.Length == 0)
        {
            return [];
        }

        if (!LtpValues.TryGetMultiValueCount(type, blob, out int count))
        {
            ctx.Report(owner, MapiDefectKind.MultiValueLengthMismatch, location, 0, "a multi-valued property's header does not fit its value; it has no elements");
            return [];
        }

        if (count > Math.Max(0, ctx.Options.MaxProperties))
        {
            ctx.Report(owner, MapiDefectKind.LimitReached, location, 0, $"a multi-valued property has {count} elements; only the first {Math.Max(0, ctx.Options.MaxProperties)} are read");
            count = Math.Max(0, ctx.Options.MaxProperties);
        }

        var list = new List<byte[]>(Math.Min(count, 1024));
        for (int i = 0; i < count; i++)
        {
            if (!LtpValues.TryGetMultiValueElement(type, blob, i, out int off, out int len))
            {
                ctx.Report(owner, MapiDefectKind.MultiValueLengthMismatch, location, i, $"element {i} of a multi-valued property lies outside its value; the later elements are dropped");
                break;
            }

            list.Add(blob.AsSpan(off, len).ToArray());
        }

        return [.. list];
    }
}

/// <summary>A read-only seekable stream over one value held by a heap. It owns the heap and closes it on dispose.</summary>
internal sealed class PstValueStream(PstContext ctx, PstNode node, HeapNode heap, LtpValueRef value, long length, Action onShort, Func<PstDamageWatch> watching) : Stream
{
    private long _version = ctx.Version;
    private long _position;
    private HeapNode? _heap = heap;

    public override bool CanRead => true;

    public override bool CanSeek => true;

    public override bool CanWrite => false;

    public override long Length => length;

    public override long Position
    {
        get => _position;
        set => _position = value < 0 ? throw new ArgumentOutOfRangeException(nameof(value)) : value;
    }

    public override int Read(Span<byte> buffer)
    {
        ObjectDisposedException.ThrowIf(_heap is null, this);
        if (_version != ctx.Version)
        {
            // A commit since the last read: the old heap reads through a block tree whose pages may have been freed.
            long version = ctx.Version;
            ctx.EnsureHeld(node);
            if (!node.TryOpenHeap(ctx, out HeapNode? again, out _) || again is null)
            {
                throw new IOException("The value cannot be reopened after a commit.");
            }

            _heap.Dispose();
            _heap = again;
            _version = version;
        }

        if (_position >= length || buffer.IsEmpty)
        {
            return 0;
        }

        using PstDamageWatch watch = watching();
        int n = _heap.ReadValue(value, _position, buffer[..(int)Math.Min(buffer.Length, length - _position)]);
        if (n <= 0)
        {
            onShort();
        }

        _position += Math.Max(0, n);
        return Math.Max(0, n);
    }

    public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

    public override long Seek(long offset, SeekOrigin origin)
    {
        long p = origin switch
        {
            SeekOrigin.Begin => offset,
            SeekOrigin.Current => _position + offset,
            _ => length + offset,
        };
        return p < 0 ? throw new IOException("Seek before the start of the value.") : _position = p;
    }

    public override void Flush()
    {
    }

    public override void SetLength(long value) => throw new NotSupportedException();

    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _heap?.Dispose();
            _heap = null;
        }

        base.Dispose(disposing);
    }
}
