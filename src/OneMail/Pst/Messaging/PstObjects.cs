using System.Runtime.CompilerServices;
using RecursiveAI.OneMail.Mapi;
using RecursiveAI.OneMail.Pst.Ltp;
using RecursiveAI.OneMail.Pst.Ndb;

namespace RecursiveAI.OneMail.Pst.Messaging;

/// <summary>
/// A folder of a PST or OST (MS-PST 2.4.4): its property context, and, through the hierarchy, contents and associated-contents
/// tables, its subfolders and messages. The folder's own properties are read when it is opened; its tables are read when enumerated.
/// </summary>
/// <remarks>
/// A search folder (<see cref="IsSearchFolder"/>) is read but not evaluated: <see cref="EnumerateMessages"/> lists the result table
/// the file stored, which may be stale, and its criteria are not interpreted. Folder loops and nesting beyond
/// <see cref="PstReaderOptions.MaxFolderDepth"/> are cut with a <see cref="MapiDefectKind.FolderLoop"/> defect.
/// </remarks>
public sealed class PstFolder : MapiObject
{
    private readonly PstContext _ctx;

    private PstFolder(PstStore store, PstContext ctx, Nid nid, PstFolder? parent, int depth)
        : base(parent)
    {
        Store = store;
        _ctx = ctx;
        Nid = nid;
        ParentFolder = parent;
        Depth = depth;
    }

    /// <summary>The store the folder belongs to.</summary>
    public PstStore Store { get; }

    /// <summary>The folder's NID.</summary>
    public Nid Nid { get; }

    /// <summary>The parent folder as it was reached, or null for the root and for a folder opened directly by NID.</summary>
    public PstFolder? ParentFolder { get; }

    /// <summary>How many folders lie between this one and the root (0 for the root).</summary>
    public int Depth { get; }

    /// <summary>The display name (PidTagDisplayName), or null.</summary>
    public string? Name => GetString(MapiPid.DisplayName);

    /// <summary>The container class (PidTagContainerClass, for example <c>IPF.Note</c>), or null.</summary>
    public string? ContainerClass => GetString(0x3613);

    /// <summary>True for a search folder (node type 3).</summary>
    public bool IsSearchFolder => Nid.Type == NidType.SearchFolder;

    /// <summary>The message count the folder's property context states (PidTagContentCount), or null. The tables are the truth.</summary>
    public int? ContentCount => GetInt32(0x3602);

    /// <summary>
    /// The names from below the root down to this folder, joined by <c>/</c>; empty for the root. A <c>/</c> inside a name is kept as it is.
    /// A name that would take the path past 32,768 characters or 512 folders is left out of it, with a <see cref="MapiDefectKind.LimitReached"/> defect.
    /// </summary>
    public string Path
    {
        get
        {
            var names = new List<string>();
            for (PstFolder f = this; f.ParentFolder is not null; f = f.ParentFolder)
            {
                if (f._named)
                {
                    names.Add(f.Name ?? string.Empty);
                }
            }

            names.Reverse();
            return PstFolderPath.Join(names);
        }
    }

    internal static PstFolder? Open(PstStore store, PstContext ctx, Nid nid, PstFolder? parent, int depth)
    {
        string location = "folder " + nid;
        if (!ctx.File.Nodes.TryGet(nid, out NodeEntry e))
        {
            ctx.Report(parent, MapiDefectKind.NodeMissing, location, 0, $"folder node {nid} is listed by its parent but is not in the node tree");
            return null;
        }

        var f = new PstFolder(store, ctx, nid, parent, depth);
        if (!PstFolderLoader.LoadProperties(ctx, f, PstNode.Of(e), location, nid: nid.Value))
        {
            return null;
        }

        // Recovery applies the same limit and lists what it drops among its own defects.
        if (ctx.NodesDecide)
        {
            f.DropLongText(MapiPid.DisplayName, location);
            f.DropLongText(0x3613, location);
        }

        f.JoinPath(location);
        return f;
    }

    // A folder name or container class is a few characters; a much larger value is damage, and every path below the folder would repeat it.
    private const long MaxTextBytes = 64 * 1024;

    // The longest path and the most folders one path names, as in recovery.
    private const int MaxPathChars = 32 * 1024;
    private const int MaxPathParts = 512;

    private int _pathChars;
    private int _pathParts;
    private bool _named = true;

    private void DropLongText(ushort id, string location)
    {
        foreach (MapiProperty p in Properties)
        {
            if (p.Tag.Id == id && p.Source is PstLazyValue lazy && lazy.EncodedLength() > MaxTextBytes)
            {
                Properties.Remove(p.Tag);
                _ctx.Report(this, MapiDefectKind.LimitReached, location, 0, $"property {p.Tag} is larger than {MaxTextBytes} bytes and is left out");
                return;
            }
        }
    }

    private void JoinPath(string location)
    {
        if (ParentFolder is not { } up)
        {
            return;
        }

        string name = Name ?? string.Empty;
        long chars = up._pathChars + 1L + name.Length;
        int parts = up._pathParts + 1 + name.AsSpan().Count('/');
        _named = chars <= MaxPathChars && parts <= MaxPathParts;
        _pathChars = _named ? (int)chars : up._pathChars;
        _pathParts = _named ? parts : up._pathParts;
        if (!_named)
        {
            _ctx.Report(this, MapiDefectKind.LimitReached, location, 0, $"the folder's path would be longer than {MaxPathChars} characters or {MaxPathParts} folders; its name is left out of it");
        }
    }

    private Nid TableNid(NidType type) => new((Nid.Value & ~0x1Fu) | (uint)type);

    private bool IsSelfOrAncestor(Nid candidate)
    {
        for (PstFolder? f = this; f is not null; f = f.ParentFolder)
        {
            if (f.Nid == candidate)
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>Lists the subfolders in the order of the hierarchy table, one at a time.</summary>
    /// <param name="cancellationToken">Cancels the enumeration.</param>
    /// <returns>The subfolders; a subfolder whose node is missing or unreadable is skipped with a defect.</returns>
    public IEnumerable<PstFolder> EnumerateSubfolders(CancellationToken cancellationToken = default) => WalkSubfolders(new PstWalkState(), cancellationToken);

    // A walk over the whole store passes what it has been to, so that a folder listed again is not opened again.
    internal IEnumerable<PstFolder> WalkSubfolders(PstWalkState walk, CancellationToken cancellationToken)
    {
        if (Depth >= _ctx.Options.MaxFolderDepth)
        {
            _ctx.Report(this, MapiDefectKind.FolderLoop, "folder " + Nid, 0, $"folders are nested deeper than {_ctx.Options.MaxFolderDepth}; the subfolders are not read");
            yield break;
        }

        foreach (Nid child in ChildIds(TableNid(NidType.HierarchyTable), "hierarchy of " + Nid, NidType.NormalFolder, null, walk, cancellationToken))
        {
            if (IsSelfOrAncestor(child))
            {
                _ctx.Report(this, MapiDefectKind.FolderLoop, "folder " + Nid, 0, $"the hierarchy table lists {child}, which is this folder or one of its ancestors; it is skipped");
                continue;
            }

            if (!walk.Folders.Add(child.Value))
            {
                _ctx.Report(this, MapiDefectKind.FolderLoop, "folder " + child, 0, $"{child} is listed by more than one hierarchy table; it is walked once");
                continue;
            }

            if (PstFolder.Open(Store, _ctx, child, this, Depth + 1) is { } f)
            {
                yield return f;
            }
        }
    }

    /// <summary>Lists the subfolders asynchronously; see <see cref="EnumerateSubfolders"/>.</summary>
    /// <param name="cancellationToken">Cancels the enumeration.</param>
    /// <returns>The subfolders.</returns>
    public async IAsyncEnumerable<PstFolder> EnumerateSubfoldersAsync([EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        await ValueTask.CompletedTask.ConfigureAwait(false);
        foreach (PstFolder f in EnumerateSubfolders(cancellationToken))
        {
            yield return f;
        }
    }

    /// <summary>Lists the NIDs of the folder's messages without opening them.</summary>
    /// <param name="set">Which messages. A search folder has one result table; <see cref="PstMessageSet.Associated"/> adds nothing there.</param>
    /// <param name="cancellationToken">Cancels the enumeration.</param>
    /// <returns>The NIDs in table order. A row that names no node may be answered, last, by a node of the folder that no row lists (docs/ambiguities.md P3).</returns>
    public IEnumerable<Nid> EnumerateMessageIds(PstMessageSet set = PstMessageSet.Normal, CancellationToken cancellationToken = default) =>
        MessageIds(set, null, cancellationToken);

    // True once a commit of the writable store has deleted this folder. A walk of the whole store passes over it; asking the folder itself throws.
    internal bool Deleted => _ctx.FolderDeleted(Nid);

    // A writable store's view can change while a listing of it is being consumed. The listing is then taken whole, as the folder stands now, and
    // what a commit deletes before its turn comes is passed over.
    private IEnumerable<Nid> Listed(IEnumerable<Nid> ids)
    {
        if (_ctx.Link is null)
        {
            return ids;
        }

        return Snapshot();

        IEnumerable<Nid> Snapshot()
        {
            _ctx.EnsureFolder(Nid);
            long version = _ctx.Version;
            foreach (Nid id in ids.ToArray())
            {
                if (_ctx.Version != version)
                {
                    if (Deleted)
                    {
                        yield break;
                    }

                    _ctx.EnsureFolder(Nid);
                    if (!_ctx.File.Nodes.TryGet(id, out _))
                    {
                        continue;
                    }
                }

                yield return id;
            }
        }
    }

    internal IEnumerable<Nid> MessageIds(PstMessageSet set, PstWalkState? walk, CancellationToken cancellationToken)
    {
        if ((set & PstMessageSet.Normal) != 0)
        {
            // A search folder's rows are links to other folders' messages, so no node can stand in for one.
            if (IsSearchFolder)
            {
                var once = new PstWalkState();
                IEnumerable<Nid> rows = PstFolderLoader.RowIds(_ctx, this, TableNid(NidType.SearchContentsTable), "contents of " + Nid, cancellationToken, walk: walk).Select(static id => new Nid(id));
                foreach (Nid id in Listed(rows))
                {
                    if (once.Add(id))
                    {
                        yield return id;
                    }
                }
            }
            else
            {
                foreach (Nid id in ChildIds(TableNid(NidType.ContentsTable), "contents of " + Nid, NidType.NormalMessage, null, walk, cancellationToken))
                {
                    yield return id;
                }
            }
        }

        if ((set & PstMessageSet.Associated) != 0 && !IsSearchFolder)
        {
            foreach (Nid id in ChildIds(TableNid(NidType.AssocContentsTable), "associated contents of " + Nid, NidType.AssocMessage, null, walk, cancellationToken))
            {
                yield return id;
            }
        }
    }

    // The children a hierarchy or contents table lists, in table order. A row's identifier is the child's NID (MS-PST 2.4.4), and the child's node
    // names its folder. When a row names no node, the nodes decide (docs/ambiguities.md P3): the children of this folder that no row lists stand in
    // for such rows and come last, provided there are no more of them than of those rows. With more, which node a row meant cannot be told, and the
    // rows are left as missing.
    // A child listed by two rows is returned once.
    private IEnumerable<Nid> ChildIds(Nid table, string location, NidType type, Action<int, int, HashSet<uint>?>? complete, PstWalkState? walk, CancellationToken cancellationToken) =>
        Listed(TableChildIds(table, location, type, complete, walk, cancellationToken));

    private IEnumerable<Nid> TableChildIds(Nid table, string location, NidType type, Action<int, int, HashSet<uint>?>? complete, PstWalkState? walk, CancellationToken cancellationToken)
    {
        List<Nid>? missing = null;
        int rows = 0;
        int again = 0;
        var once = new PstWalkState();
        foreach (uint id in PstFolderLoader.RowIds(_ctx, this, table, location, cancellationToken, walk: walk))
        {
            rows++;
            var child = new Nid(id);
            if (!_ctx.NodesDecide || _ctx.File.Nodes.TryGet(child, out _))
            {
                if (once.Add(child))
                {
                    yield return child;
                }
                else
                {
                    again++;
                }
            }
            else
            {
                (missing ??= []).Add(child);
            }
        }

        if (again > 0)
        {
            _ctx.Report(this, MapiDefectKind.DuplicateListing, location, 0, $"{again} row(s) list a child an earlier row lists; it is returned once");
        }

        if (missing is null)
        {
            complete?.Invoke(rows, 0, null);
            yield break;
        }

        bool searchRows = type == NidType.NormalFolder && missing.Exists(static m => m.Type == NidType.SearchFolder);
        List<Nid> unlisted = [.. _ctx.ChildNodes(Nid).Where(c => (c.Type == type || (searchRows && c.Type == NidType.SearchFolder)) && !IsSelfOrAncestor(c))];
        if (unlisted.Count > 0)
        {
            var listed = new HashSet<uint>(PstFolderLoader.RowIds(_ctx, this, table, location, cancellationToken, report: false));
            unlisted.RemoveAll(c => listed.Contains(c.Value));
            complete?.Invoke(rows, missing.Count, listed);
        }
        else
        {
            complete?.Invoke(rows, missing.Count, [.. PstFolderLoader.RowIds(_ctx, this, table, location, cancellationToken, report: false)]);
        }

        int stand = unlisted.Count <= missing.Count ? unlisted.Count : 0;
        for (int i = 0; i < stand; i++)
        {
            _ctx.Report(this, MapiDefectKind.RowIdMismatch, location, 0, $"a row names a node that does not exist; {unlisted[i]}, a node of this folder that no row lists, is read instead");
            yield return unlisted[i];
        }

        for (int i = stand; i < missing.Count; i++)
        {
            yield return missing[i];
        }
    }

    /// <summary>Lists the folder's messages, opening each when it is reached. The working set does not grow with the folder.</summary>
    /// <param name="set">Which messages.</param>
    /// <param name="cancellationToken">Cancels the enumeration.</param>
    /// <returns>The messages; one whose node is missing or unreadable is skipped with a defect.</returns>
    public IEnumerable<PstMessage> EnumerateMessages(PstMessageSet set = PstMessageSet.Normal, CancellationToken cancellationToken = default)
    {
        foreach (Nid id in EnumerateMessageIds(set, cancellationToken))
        {
            if (Store.OpenMessage(id, this, "message " + id) is { } m)
            {
                yield return m;
            }
        }
    }

    // The folder's messages as part of a walk over the whole store: a message an earlier folder returned is not returned again.
    internal IEnumerable<PstMessage> WalkMessages(PstMessageSet set, PstWalkState walk, CancellationToken cancellationToken)
    {
        int repeats = 0;
        foreach ((PstMessageSet part, NidType tableType, NidType type) in new[] { (PstMessageSet.Normal, NidType.ContentsTable, NidType.NormalMessage), (PstMessageSet.Associated, NidType.AssocContentsTable, NidType.AssocMessage) })
        {
            if ((set & part) == 0)
            {
                continue;
            }

            Nid table = TableNid(tableType);
            if (Deleted)
            {
                yield break;
            }

            _ctx.EnsureFolder(Nid);
            if (!_ctx.File.Nodes.TryGet(table, out NodeEntry entry))
            {
                continue;
            }

            (Bid, Bid) blocks = (entry.Data, entry.Sub);
            string location = (part == PstMessageSet.Normal ? "contents of " : "associated contents of ") + Nid;
            IEnumerable<Nid> ids;
            if (walk.Tables.TryGetValue(blocks, out (int Rows, int Missing, HashSet<uint>? Listed) read))
            {
                // The rows are those an earlier folder returned. Only this folder's own nodes that stand for missing rows are new.
                repeats += read.Rows - read.Missing;
                ids = [];
                if (read.Missing > 0)
                {
                    _ctx.Report(this, MapiDefectKind.NodeMissing, location, 0, $"{read.Missing} row(s) of a table shared with an earlier folder name nodes that do not exist");
                    List<Nid> own = [.. _ctx.ChildNodes(Nid).Where(c => c.Type == type && !read.Listed!.Contains(c.Value))];
                    ids = own.Count <= read.Missing ? own : [];
                }
            }
            else
            {
                Action<int, int, HashSet<uint>?>? complete = entry.Data.IsNull ? null : (rows, missing, listed) => walk.Tables[blocks] = (rows, missing, listed);
                ids = ChildIds(table, location, type, complete, walk, cancellationToken);
            }

            foreach (Nid id in ids)
            {
                if (!walk.Add(id))
                {
                    repeats++;
                }
                else if (Store.OpenMessage(id, this, "message " + id, walk) is { } m)
                {
                    yield return m;
                }
            }
        }

        if (repeats > 0)
        {
            _ctx.Report(this, MapiDefectKind.DuplicateListing, "folder " + Nid, 0, $"{repeats} message(s) listed here were returned with an earlier folder and are not returned again");
        }
    }

    /// <summary>Lists the folder's messages asynchronously; see <see cref="EnumerateMessages"/>.</summary>
    /// <param name="set">Which messages.</param>
    /// <param name="cancellationToken">Cancels the enumeration.</param>
    /// <returns>The messages.</returns>
    public async IAsyncEnumerable<PstMessage> EnumerateMessagesAsync(PstMessageSet set = PstMessageSet.Normal, [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        await ValueTask.CompletedTask.ConfigureAwait(false);
        foreach (PstMessage m in EnumerateMessages(set, cancellationToken))
        {
            yield return m;
        }
    }
}

/// <summary>
/// A message of a PST or OST, or a message embedded in an attachment (MS-PST 2.4.5): the message property context is read when the
/// message is opened; recipients (the recipient table) and attachments (the attachment table and attachment property contexts)
/// are read on first use. Values stored in subnodes (large bodies, attachment data) are read only when asked for.
/// </summary>
public sealed class PstMessage : MapiMessage
{
    /// <summary>NID_RECIPIENT_TABLE (MS-PST 2.4.5.3): the subnode holding a message's recipient table.</summary>
    internal const uint NidRecipientTable = 0x692;

    /// <summary>NID_ATTACHMENT_TABLE (MS-PST 2.4.6.1): the subnode holding a message's attachment table.</summary>
    internal const uint NidAttachmentTable = 0x671;

    private readonly PstContext _ctx;
    private readonly PstNode _node;
    private readonly string _location;
    private readonly int _depth;

    internal PstMessage(PstStore store, PstContext ctx, Nid nid, PstNode node, PstFolder? folder, MapiObject? parent, int depth, string location, PstWalkState? walk = null)
        : base(parent)
    {
        Store = store;
        _ctx = ctx;
        Nid = nid;
        _node = ctx.AsRead(node);
        Folder = folder;
        _depth = depth;
        _location = location;
        Budget = parent is PstAttachment { Parent: PstMessage outer } ? outer.Budget : new PstMessageBudget(ctx, walk);
        using var watch = new PstDamageWatch(ctx, Budget, this, location);
        Loaded = PstFolderLoader.LoadProperties(ctx, this, _node, location, Budget);
    }

    // Shared by a message and everything embedded in it.
    internal PstMessageBudget Budget { get; }

    // False when the message may load no more; reported once per list.
    private bool TakeObject(string location, string what)
    {
        if (Budget.TryTakeObject())
        {
            return true;
        }

        _ctx.Report(this, MapiDefectKind.LimitReached, location, 0, $"{what} are left out: {Budget.Limit}, and the messages of one walk only so many objects (PstReaderOptions.MaxWalkObjects)");
        return false;
    }

    // A subnode tree that cannot be read takes the recipient and attachment tables with it; an empty list must not pass for the whole.
    private bool ReportLostSubnodes(HeapNode heap, string location, string what)
    {
        bool lost = false;
        foreach (LtpDefect d in heap.Defects)
        {
            if (d.Kind == LtpDefectKind.SubnodesUnreadable)
            {
                lost = true;
                _ctx.Report(this, MapiDefectKind.LowerLayerDefect, location, d.Offset, d.Kind + ": " + d.Detail + "; the " + what + " are lost");
            }
        }

        return lost;
    }

    // MS-PST 2.4.5.3: every message has a recipient table. Writers leave it out when there is nobody to list, so its absence is a loss
    // only when the message itself names someone (PidTagDisplayTo, Cc, Bcc: MS-OXOMSG 2.2.1.7 to 2.2.1.9, empty when there is nobody).
    private void ReportAbsentRecipientTable(string location)
    {
        foreach (ushort id in (ReadOnlySpan<ushort>)[0x0E04, 0x0E03, 0x0E02])
        {
            if (GetString(id) is { } names && names.AsSpan().Trim("; \0").Length > 0)
            {
                _ctx.Report(this, MapiDefectKind.RecipientCountMismatch, location, 0, "the message names recipients but has no recipient table");
                return;
            }
        }
    }

    // MS-PST 2.4.6.1: the attachment table is there when mfHasAttach (MS-OXCMSG 2.2.1.6) is set, which PidTagHasAttachments repeats.
    private void ReportAbsentAttachmentTable(string location)
    {
        if (((GetInt32(0x0E07) ?? 0) & 0x10) != 0 || GetBoolean(0x0E1B) == true)
        {
            _ctx.Report(this, MapiDefectKind.AttachmentCountMismatch, location, 0, "the message says it has attachments but has neither an attachment table nor an attachment");
        }
    }

    private bool TakeHeap(HeapNode heap, string location, string what)
    {
        if (Budget.TryTakeHeap(heap.Length))
        {
            return true;
        }

        _ctx.Report(this, MapiDefectKind.LimitReached, location, 0, $"{what} are left out: {Budget.Limit}");
        return false;
    }

    internal PstMessage(PstStore store, PstContext ctx, Nid nid, PstNode node, PstFolder? folder, int depth, string location, PstWalkState? walk = null)
        : this(store, ctx, nid, node, folder, null, depth, location, walk)
    {
    }

    internal bool Loaded { get; }

    /// <summary>The store the message belongs to.</summary>
    public PstStore Store { get; }

    /// <summary>The message's NID; for an embedded message, the NID of its subnode.</summary>
    public Nid Nid { get; }

    /// <summary>The folder it was listed by, or null for an embedded message and for a message opened directly by NID.</summary>
    public PstFolder? Folder { get; }

    /// <summary>True when the message is embedded in an attachment of another message.</summary>
    public bool IsEmbedded => Parent is PstAttachment;

    /// <summary>True for a folder-associated message (node type 8): a rule, a view or a setting rather than mail.</summary>
    public bool IsAssociated => Nid.Type == NidType.AssocMessage;

    internal int Depth => _depth;

    private protected override bool ReadFromFile => true;

    /// <inheritdoc/>
    protected override IReadOnlyList<MapiRecipient> LoadRecipients()
    {
        _ctx.EnsureHeld(_node);
        using var watch = new PstDamageWatch(_ctx, Budget, this, _location);
        var list = new List<MapiRecipient>();
        if (!_node.TryOpenHeap(_ctx, out HeapNode? heap, out _) || heap is null)
        {
            return list;
        }

        using (heap)
        {
            if (heap.Subnodes is not { } subs)
            {
                if (!ReportLostSubnodes(heap, _location + " recipients", "recipients"))
                {
                    ReportAbsentRecipientTable(_location + " recipients");
                }

                return list;
            }

            if (!subs.TryGet(new Nid(NidRecipientTable), out SubnodeEntry entry))
            {
                ReportAbsentRecipientTable(_location + " recipients");
                return list;
            }

            string loc = _location + " recipients";
            if (!HeapNode.TryOpen(_ctx.File, entry, out HeapNode? th, out IReadOnlyList<LtpDefect> why, _ctx.Ltp) || th is null)
            {
                _ctx.ReportLtp(this, loc, why);
                _ctx.Report(this, MapiDefectKind.ContextUnreadable, loc, 0, "the recipient table's heap cannot be read; the message has no recipients");
                return list;
            }

            using (th)
            {
                if (!TakeHeap(th, loc, "recipients"))
                {
                    return list;
                }

                if (!TableContext.TryOpen(th, out TableContext? tc) || tc is null)
                {
                    _ctx.ReportHeap(this, loc, th);
                    _ctx.Report(this, MapiDefectKind.ContextUnreadable, loc, 0, "the recipient table is not a table context; the message has no recipients");
                    return list;
                }

                using (tc)
                {
                    PstNode tnode = _ctx.AsRead(PstNode.Of(entry));
                    byte[] row = new byte[Math.Max(4, tc.RowSize)];
                    int rows = tc.RowCount;
                    int unread = 0;
                    for (uint r = 0; r < rows; r++)
                    {
                        if (list.Count >= _ctx.Options.MaxRecipients)
                        {
                            _ctx.Report(this, MapiDefectKind.LimitReached, loc, 0, $"more than {_ctx.Options.MaxRecipients} recipients; the rest are not read");
                            break;
                        }

                        if (!TakeObject(loc, "recipients"))
                        {
                            break;
                        }

                        if (!tc.TryReadRow(r, row))
                        {
                            unread++;
                            continue;
                        }

                        var rcp = new PstRecipient(this);
                        FillFromRow(tc, tnode, th, row, rcp, loc + " " + r);
                        list.Add(rcp);
                    }

                    // What the table layer says is about rows and blocks; this says what was lost with them.
                    if (unread > 0)
                    {
                        _ctx.Report(this, MapiDefectKind.ContextUnreadable, loc, 0, $"{unread} of {rows} rows of the recipient table cannot be read");
                    }

                    _ctx.ReportHeap(this, loc, th);
                }
            }
        }

        return list;
    }

    // MS-PST 2.3.4: every cell that exists in a row is a property of the row's object. The table's own row ID and row version
    // columns are bookkeeping and are left out.
    private void FillFromRow(TableContext tc, PstNode tnode, HeapNode th, byte[] rowBytes, MapiObject target, string loc)
    {
        TableRow row = tc.GetRow(rowBytes);
        int count = 0;
        for (int c = 0; c < tc.Columns.Count; c++)
        {
            TcColumn col = tc.Columns[c];
            if (PstProperties.IsRowBookkeeping(col.Id) || !row.TryGetCell(c, out LtpValueRef v))
            {
                continue;
            }

            MapiProperty made = PstProperties.Make(_ctx, tnode, th, target, loc, col.Id, col.Type, v);
            if (Budget.TryTakeCell(++count, tc.RowSize, PstProperties.HeldBytes(made)))
            {
                target.Properties.Add(made);
            }
            else
            {
                _ctx.Report(target, MapiDefectKind.LimitReached, loc, 0, $"property 0x{col.Id:X4} is left out: {Budget.Limit}");
            }
        }
    }

    /// <inheritdoc/>
    protected override IReadOnlyList<MapiAttachment> LoadAttachments()
    {
        _ctx.EnsureHeld(_node);
        using var watch = new PstDamageWatch(_ctx, Budget, this, _location);
        var list = new List<MapiAttachment>();
        if (!_node.TryOpenHeap(_ctx, out HeapNode? heap, out _) || heap is null)
        {
            return list;
        }

        using (heap)
        {
            if (heap.Subnodes is not { } subs)
            {
                if (!ReportLostSubnodes(heap, _location + " attachments", "attachments"))
                {
                    ReportAbsentAttachmentTable(_location + " attachments");
                }

                return list;
            }

            string loc = _location + " attachments";
            var nids = new List<Nid>();
            bool fromTable = false;
            if (subs.TryGet(new Nid(NidAttachmentTable), out SubnodeEntry tableEntry))
            {
                if (HeapNode.TryOpen(_ctx.File, tableEntry, out HeapNode? th, out IReadOnlyList<LtpDefect> why, _ctx.Ltp) && th is not null)
                {
                    using (th)
                    {
                        if (!TakeHeap(th, loc, "attachments"))
                        {
                            return list;
                        }

                        if (TableContext.TryOpen(th, out TableContext? tc) && tc is not null)
                        {
                            using (tc)
                            {
                                byte[] row = new byte[Math.Max(4, tc.RowSize)];
                                int rows = tc.RowCount;
                                for (uint r = 0; r < rows && nids.Count < _ctx.Options.MaxAttachments; r++)
                                {
                                    if (tc.TryReadRow(r, row))
                                    {
                                        nids.Add(new Nid(System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(row)));
                                    }
                                }

                                fromTable = true;
                                if (rows > nids.Count && nids.Count >= _ctx.Options.MaxAttachments)
                                {
                                    _ctx.Report(this, MapiDefectKind.LimitReached, loc, 0, $"more than {_ctx.Options.MaxAttachments} attachments; the rest are not read");
                                }

                                _ctx.ReportHeap(this, loc, th);
                            }
                        }
                        else
                        {
                            _ctx.ReportHeap(this, loc, th);
                            _ctx.Report(this, MapiDefectKind.ContextUnreadable, loc, 0, "the attachment table is not a table context; the attachment subnodes are used instead");
                            CollectAttachmentSubnodes(subs, nids);
                        }
                    }
                }
                else
                {
                    _ctx.ReportLtp(this, loc, why);
                    _ctx.Report(this, MapiDefectKind.ContextUnreadable, loc, 0, "the attachment table's heap cannot be read; the attachment subnodes are used instead");
                    CollectAttachmentSubnodes(subs, nids);
                }
            }
            else
            {
                // MS-PST 2.4.6.1 has the table list every attachment; one without a table is damage. The subnodes are the attachments.
                CollectAttachmentSubnodes(subs, nids);
                if (nids.Count > 0)
                {
                    _ctx.Report(this, MapiDefectKind.AmbiguousAttachmentTableMissing, loc, 0, $"the message has {nids.Count} attachment subnodes but no attachment table; the subnodes are used");
                }
                else
                {
                    ReportAbsentAttachmentTable(loc);
                }
            }

            foreach (Nid nid in fromTable ? MatchRows(nids, subs, loc) : nids)
            {
                if (!subs.TryGet(nid, out SubnodeEntry e))
                {
                    continue;
                }

                if (!TakeObject(loc, "attachments"))
                {
                    break;
                }

                var a = new PstAttachment(Store, _ctx, this, e, _depth, loc + " " + nid);
                if (a.Loaded)
                {
                    list.Add(a);
                }
            }
        }

        return list;
    }

    // The attachments the table's rows stand for. The subnodes decide (docs/ambiguities.md P3): a row that names no subnode, or one a row before it
    // has named, takes the next attachment subnode no row names, and subnodes left over after the rows are attachments too.
    private List<Nid> MatchRows(List<Nid> rows, SubnodeTree subs, string loc)
    {
        var subnodes = new List<Nid>();
        CollectAttachmentSubnodes(subs, subnodes);
        var claimed = new HashSet<uint>();
        var named = new bool[rows.Count];
        for (int i = 0; i < rows.Count; i++)
        {
            // A writer may not give attachments the attachment node type, so a row may name any subnode that is not a table or a value.
            named[i] = rows[i].Value is not (NidAttachmentTable or NidRecipientTable) && rows[i].Type != NidType.Ltp
                && subs.TryGet(rows[i], out _) && claimed.Add(rows[i].Value);
        }

        var result = new List<Nid>(rows.Count);
        int next = 0;
        bool TakeUnnamed(out Nid nid)
        {
            while (next < subnodes.Count)
            {
                nid = subnodes[next++];
                if (claimed.Add(nid.Value))
                {
                    return true;
                }
            }

            nid = default;
            return false;
        }

        for (int i = 0; i < rows.Count; i++)
        {
            if (named[i])
            {
                result.Add(rows[i]);
            }
            else if (TakeUnnamed(out Nid other))
            {
                _ctx.Report(this, MapiDefectKind.RowIdMismatch, loc, 0, $"an attachment table row names {rows[i]}; the attachment subnode {other} is read for it");
                result.Add(other);
            }
            else if (claimed.Contains(rows[i].Value))
            {
                _ctx.Report(this, MapiDefectKind.RowIdMismatch, loc, 0, $"the attachment table names {rows[i]} twice; it is read once");
            }
            else
            {
                _ctx.Report(this, MapiDefectKind.NodeMissing, loc, 0, $"the attachment table lists {rows[i]}, which is not a subnode of the message");
            }
        }

        while (result.Count < _ctx.Options.MaxAttachments && TakeUnnamed(out Nid extra))
        {
            _ctx.Report(this, MapiDefectKind.RowIdMismatch, loc, 0, $"the attachment subnode {extra} has no row in the attachment table; it is read as an attachment");
            result.Add(extra);
        }

        return result;
    }

    private void CollectAttachmentSubnodes(SubnodeTree subs, List<Nid> into)
    {
        foreach (SubnodeEntry e in subs.Entries)
        {
            if (e.Nid.Type == NidType.Attachment && into.Count < _ctx.Options.MaxAttachments)
            {
                into.Add(e.Nid);
            }
        }
    }
}

/// <summary>A recipient of a <see cref="PstMessage"/>: one row of its recipient table. Its properties are the row's cells.</summary>
public sealed class PstRecipient : MapiRecipient
{
    internal PstRecipient(PstMessage parent)
        : base(parent)
    {
    }
}

/// <summary>
/// An attachment of a <see cref="PstMessage"/> (MS-PST 2.4.6): the attachment object's property context. Its data
/// (PidTagAttachDataBinary) is lazy when stored in a subnode and is read through <see cref="MapiAttachment.OpenData"/> as a stream.
/// A message attached to a message is <see cref="MapiAttachment.EmbeddedMessage"/>.
/// </summary>
public sealed class PstAttachment : MapiAttachment
{
    private readonly PstStore _store;
    private readonly PstContext _ctx;
    private readonly PstNode _node;
    private readonly string _location;
    private readonly int _depth;

    internal PstAttachment(PstStore store, PstContext ctx, PstMessage parent, SubnodeEntry entry, int parentDepth, string location)
        : base(parent)
    {
        _store = store;
        _ctx = ctx;
        _node = ctx.AsRead(PstNode.Of(entry));
        _location = location;
        _depth = parentDepth + 1;
        Nid = entry.Nid;
        Loaded = PstFolderLoader.LoadProperties(ctx, this, _node, location, parent.Budget);
    }

    internal bool Loaded { get; }

    /// <summary>The attachment's NID: a subnode of its message.</summary>
    public Nid Nid { get; }

    /// <summary>The size the attachment states (PidTagAttachSize), or null.</summary>
    public int? Size => GetInt32(MapiPid.AttachSize);

    /// <inheritdoc/>
    protected override MapiMessage? LoadEmbeddedMessage()
    {
        // PidTagAttachDataObject (0x3701, type Object) names a subnode of this attachment that is the embedded message's own node:
        // its data is a message property context, its subnodes the message's recipient and attachment tables (MS-PST 2.4.6.2.2).
        if (Properties.Get(MapiPid.AttachDataBinary, MapiType.EmbeddedObject) is null)
        {
            return null;
        }

        _ctx.EnsureHeld(_node);
        bool declared = AttachMethodValue == 5;
        using var watch = new PstDamageWatch(_ctx, (Parent as PstMessage)?.Budget, this, _location);
        if (!_node.TryOpenHeap(_ctx, out HeapNode? heap, out _) || heap is null)
        {
            return null;
        }

        using (heap)
        {
            PcProperty p = default;
            SubnodeEntry e = default;
            string? why = null;
            if (!PropertyContext.TryOpen(heap, out PropertyContext? pc) || pc is null)
            {
                why = "the attachment is not a property context";
            }
            else if (!pc.TryGet(MapiPid.AttachDataBinary, out p))
            {
                why = "the attachment has no object property";
            }
            else if (heap.Subnodes is not { } subs)
            {
                why = "the attachment has no subnodes";
            }
            else
            {
                // MS-PST 2.3.3.5: a PtypObject value is an allocation holding the object's subnode NID and size. A value that is a
                // subnode NID itself is read the same way, as an ambiguity.
                uint nid = 0;
                if (p.Value.Kind == LtpValueKind.Heap && heap.ReadValue(p.Value) is { Length: >= 4 } obj)
                {
                    nid = System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(obj);
                }
                else if (p.Value.Kind == LtpValueKind.Subnode)
                {
                    nid = p.Value.Hnid;
                    _ctx.Report(this, MapiDefectKind.AmbiguousObjectReference, _location, 0, "the object property is a subnode NID, not the NID-and-size structure; the NID is used");
                }

                if (nid == 0)
                {
                    why = $"the object property holds no subnode NID (value is {p.Value.Kind})";
                }
                else if (!subs.TryGet(new Nid(nid), out e))
                {
                    // The subnodes decide: the message an attachment holds can be only its one message subnode.
                    SubnodeEntry[] messages = [.. subs.Entries.Where(static s => s.Nid.Type == NidType.NormalMessage).Take(2)];
                    if (declared && messages.Length == 1)
                    {
                        e = messages[0];
                        _ctx.Report(this, MapiDefectKind.RowIdMismatch, _location, 0, $"the object property names {new Nid(nid)}, which is not a subnode; the message subnode {e.Nid} is used");
                    }
                    else
                    {
                        why = $"subnode {new Nid(nid)} is not among the attachment's {subs.Entries.Count} subnodes";
                    }
                }
            }

            if (why is not null)
            {
                if (declared)
                {
                    _ctx.Report(this, MapiDefectKind.EmbeddedObjectMissing, _location, 0, "the attachment method says an embedded message, but " + why);
                }

                return null;
            }

            if (_depth > _ctx.Options.MaxEmbeddingDepth)
            {
                _ctx.Report(this, MapiDefectKind.EmbeddingTooDeep, _location, 0, $"embedded messages are nested deeper than {_ctx.Options.MaxEmbeddingDepth}; the object stays a raw value");
                return null;
            }

            if (Parent is PstMessage owner && !owner.Budget.TryTakeEmbedded())
            {
                _ctx.Report(this, MapiDefectKind.LimitReached, _location, 0, "the embedded message is left out: one message holds too many embedded messages, counting every level; the object stays a raw value");
                return null;
            }

            // An object attachment that is not a message (OLE data) is not a property context; that is not a defect unless it was declared a message.
            if (!declared && !(HeapNode.TryOpen(_ctx.File, e, out HeapNode? probe, out _, _ctx.Ltp) && probe is not null && Dispose(probe) == 0xBC))
            {
                return null;
            }

            var m = new PstMessage(_store, _ctx, e.Nid, PstNode.Of(e), null, this, _depth, _location + " embedded");
            if (!m.Loaded || (!declared && m.MessageClass is null))
            {
                return null;
            }

            return m;
        }

        static int Dispose(HeapNode h)
        {
            int sig = h.ClientSignature;
            h.Dispose();
            return sig;
        }
    }
}

/// <summary>Joins folder names, the outermost first. Nothing is put before a name while the path is still empty.</summary>
internal static class PstFolderPath
{
    public static string Join(List<string> names)
    {
        int first = 0;
        while (first < names.Count && names[first].Length == 0)
        {
            first++;
        }

        return string.Join('/', names.GetRange(first, names.Count - first));
    }
}
