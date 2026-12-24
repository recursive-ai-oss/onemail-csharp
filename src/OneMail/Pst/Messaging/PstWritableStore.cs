using System.Buffers.Binary;
using System.Text;
using RecursiveAI.OneMail.Mapi;
using RecursiveAI.OneMail.Pst.Ltp;
using RecursiveAI.OneMail.Pst.Ndb;

namespace RecursiveAI.OneMail.Pst.Messaging;

/// <summary>Options for <see cref="PstStore.OpenForWriting(string, PstWriteOptions?)"/>.</summary>
public sealed class PstWriteOptions
{
    /// <summary>The kinds of suspicious finding to accept when opening. The default accepts none: such a file is refused with the reasons.</summary>
    public NdbOpenRisks Allow { get; init; } = NdbOpenRisks.None;

    /// <summary>True (the default) to overwrite freed blocks and pages with zeros once the commit that freed them is done. False leaves them.</summary>
    public bool ZeroFreedSpace { get; init; } = true;

    /// <summary>The time written as the last-modified time of items. Null (the default) uses the clock.</summary>
    public DateTimeOffset? Timestamp { get; init; }

    /// <summary>True (the default) to add the properties a PST item needs and the item lacks, as <see cref="PstBuilderOptions.AddRequiredProperties"/> does.</summary>
    public bool AddRequiredProperties { get; init; } = true;

    /// <summary>How deep embedded messages may nest before they are left out with a defect. The default is 32.</summary>
    public int MaxEmbeddingDepth { get; init; } = 32;

    /// <summary>
    /// How many table rows may be waiting before the store commits by itself at the end of an operation; this bounds memory for long runs of changes.
    /// 0 turns it off, and the caller commits. The default is 20,000.
    /// </summary>
    public int AutoCommitRows { get; init; } = 20_000;

    /// <summary>Limits for the node database reader; null for the defaults.</summary>
    public NdbOptions? Ndb { get; init; }

    // How a commit changes a folder's tables: Auto changes big tables row by row and writes small ones whole. The other two exist so tests and the durability runs can pin one.
    internal PstTableUpdates TableUpdates { get; init; }
}

/// <summary>How a commit changes the rows of a table that exists already.</summary>
internal enum PstTableUpdates
{
    /// <summary>Row by row when the table is big and few rows change; otherwise the table is written whole.</summary>
    Auto = 0,

    /// <summary>Row by row whenever the table allows it.</summary>
    Incremental = 1,

    /// <summary>Always written whole.</summary>
    Rewrite = 2,
}

/// <summary>
/// An existing Unicode PST open for changes: add, replace, move and delete items and folders, and commit them crash-consistently. Changes wait until
/// <see cref="Commit"/>; disposing without committing drops them. <see cref="View"/> shows the file as of the last commit.
/// Every edit throws <see cref="PstEditException"/> with <see cref="PstEditFailure.Damaged"/>, before writing anything, when a folder it would rewrite cannot be
/// read whole (see <c>docs/pst-writing.md</c>, "Editing a damaged store").
/// </summary>
/// <remarks>
/// The commit path was reviewed within this project (not an outside audit), and Outlook and its repair tool <c>scanpst.exe</c> checked edited files (see
/// <c>docs/pst-writing.md</c>). Keep a copy of files you cannot lose.
/// A read or write that fails part-way through a change leaves the store fit only to be disposed (later edits and <see cref="Commit"/> throw
/// <see cref="InvalidOperationException"/>); the file holds the last commit.
/// Search folders' criteria and update queues are not maintained: a client rebuilds a search folder when it opens it (MS-PST 2.4.8).
/// </remarks>
public sealed partial class PstWritableStore : IDisposable, IAsyncDisposable
{
    private readonly NdbEditor _ed;
    private readonly PstWriteOptions _options;
    private readonly List<PstWriteDefect> _defects = [];
    private readonly Dictionary<uint, FolderState> _folders = [];
    private readonly HashSet<uint> _touched = [];
    private PstStore _view = null!;
    private PstViewLink _link = null!;
    private PstItemWriter _items = null!;
    private int _seededNames;
    private int _pendingRows;
    private bool _dirty;       // an edit since the last commit; folders merely looked at do not count
    private bool _broken;
    private bool _disposed;

    internal PstWritableStore(NdbEditor editor, PstWriteOptions options)
    {
        _ed = editor;
        _options = options;
        editor.ChangesHeld = () => _dirty && !_broken && !_disposed;
        Reload();
    }

    /// <summary>The file as of the last commit, for reading. Each commit and rollback makes a new one.</summary>
    /// <remarks>
    /// <para>Commits also happen inside <see cref="DeleteFolder"/>, at the end of an operation once <see cref="PstWriteOptions.AutoCommitRows"/> rows are waiting,
    /// and in <see cref="ReplaceMessage"/> of an item changed since the last commit.</para>
    /// <para>Folders and items read from an earlier view stay usable. Properties read with them stay as they were. Listings show the file as it is
    /// when they start; a listing under way during a commit passes over what that commit deleted. What an item had not read by then (recipients,
    /// attachments, attachment data, embedded messages, large values) is read from the file, unchanged, while the item's blocks are in it.</para>
    /// <para>Once a commit has replaced or deleted an item, reading such a part of it, or passing it to a writer that needs that part, throws
    /// <see cref="InvalidOperationException"/>; listing a deleted folder throws it too. After the store is disposed it is
    /// <see cref="ObjectDisposedException"/>. Open the item again from the current view. An item never comes back with parts silently missing.</para>
    /// </remarks>
    public PstStore View => _view;

    /// <summary>
    /// The node database editor underneath. While this store has changes waiting, its <see cref="NdbEditor.Commit"/> and <see cref="NdbEditor.Rollback"/>
    /// throw <see cref="InvalidOperationException"/>: they would keep or drop the nodes without the folder tables that list them. Nodes and blocks changed
    /// through it directly are the caller's responsibility; the store does not list them or check them.
    /// </summary>
    public NdbEditor Database => _ed;

    /// <summary>What the item writer changed or left out of the items added so far.</summary>
    public IReadOnlyList<PstWriteDefect> Defects => _defects;

    /// <summary>True when changes are waiting for <see cref="Commit"/>.</summary>
    public bool HasChanges => _ed.HasChanges || _dirty;

    // Where the store cannot be read again, what it holds about the file before is stale: applying it again would count the same changes twice.
    private void Reload()
    {
        try
        {
            ReloadCore();
        }
        catch
        {
            _broken = true;
            throw;
        }
    }

    private void ReloadCore()
    {
        // The view before is not closed: objects read from it go on, through the new one, for as long as their blocks are in the file.
        _link ??= new PstViewLink(_ed);
        if (!PstStore.TryOpen(_ed.Source, leaveOpen: true, out PstStore? view, out IReadOnlyList<MapiDefect> why, _options.Ndb is null ? null : new PstReaderOptions { Ndb = _options.Ndb }) || view is null)
        {
            throw new IOException("the store cannot be read after the commit: " + string.Join("; ", why));
        }

        _view = view;
        _link.Show(view.Database, view.Context.Names);
        view.Context.Link = _link;
        _items = new PstItemWriter(_ed, new PstBuilderOptions { AddRequiredProperties = _options.AddRequiredProperties, MaxEmbeddingDepth = _options.MaxEmbeddingDepth },
            _options.Timestamp ?? DateTimeOffset.UtcNow, _defects,
            nextEmbeddedMessage: () => _ed.AllocateNid(NidType.NormalMessage),
            noteAttachmentIndex: index => _ed.RaiseNidCounter(NidType.Attachment, index));
        PstNameMap names = _view.Context.Names;
        _items.SeedNames(names.Entries, NameMapIsWhole(names.Count));
        _seededNames = _items.NameCount;
        ReleaseFolders();
        _touched.Clear();
        _pendingRows = 0;
        _dirty = false;
    }

    // Forgets what the transaction knew about folders, closing the committed tables it kept open.
    private void ReleaseFolders()
    {
        foreach (FolderState f in _folders.Values)
        {
            f.Dispose();
        }

        _folders.Clear();
    }

    // False once a failure has left the store fit only to be disposed.
    internal bool Usable => !_broken && !_ed.Failed;

    private void ThrowIfDisposed()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_broken)
        {
            throw new InvalidOperationException("a commit failed part-way; the store can only be disposed, and the file holds the last commit");
        }
    }

    // ---- items -------------------------------------------------------------------------------------------------------------------------

    /// <summary>
    /// Adds an item to a folder (MS-PST 2.4.5 and 2.4.6). The item is streamed into the file; the folder's tables are rewritten at commit. When its source
    /// does not read whole, what there is goes in, cut values are left out, and <see cref="Defects"/> says so
    /// (<see cref="PstWriteDefectKind.SourceIncomplete"/>): look there before removing the source.
    /// </summary>
    /// <param name="folder">The folder's NID (a normal folder).</param>
    /// <param name="message">The item as a property bag, with its recipients and attachments.</param>
    /// <param name="associated">True for a folder-associated item (a rule, view or setting).</param>
    /// <returns>The new item's NID.</returns>
    /// <exception cref="PstEditException">There is no such folder (<see cref="PstEditFailure.FolderNotFound"/>), or every NID index of the item type is taken (<see cref="PstEditFailure.NidSpaceExhausted"/>). A property whose value does not fit its type is not an error: it is left out and reported in <see cref="Defects"/>. Nothing was written: the file still holds the last commit.</exception>
    /// <exception cref="ObjectDisposedException">The store is disposed, or <paramref name="message"/> still has parts to read from a source that has been closed. The item was not added.</exception>
    /// <exception cref="InvalidOperationException"><paramref name="message"/> still has parts to read and a commit has removed them (see <see cref="View"/>). The item was not added.</exception>
    public Nid AddMessage(Nid folder, MapiMessage message, bool associated = false)
    {
        ThrowIfDisposed();
        ArgumentNullException.ThrowIfNull(message);
        FolderState f = Editable(folder);
        Nid nid;
        do
        {
            // A damaged table may still list a number the counters have not reached.
            nid = _ed.AllocateNid(associated ? NidType.AssocMessage : NidType.NormalMessage);
        }
        while (f.CommittedCells(this, associated, nid.Value) is not null);

        PstWrittenMessage w = WriteWhole(message, nid, folder, associated, "message " + nid, f.Columns(associated));
        f.AddRow(associated, nid.Value, w.Row, unread: !associated && (w.Flags & 1) == 0);
        _touched.Add(nid.Value);
        Pending(1);
        return nid;
    }

    /// <summary>
    /// Replaces an item's content, keeping its NID and folder. Its old blocks are freed at commit, so an item of a store (this one or another) that does not
    /// read whole is refused as a replacement; one whose blocks fail their checks but lose nothing is taken and reported in <see cref="Defects"/>.
    /// </summary>
    /// <param name="message">The item's NID.</param>
    /// <param name="replacement">The new content.</param>
    /// <exception cref="PstEditException">There is no such item, or <paramref name="replacement"/> is a store item that does not read whole
    /// (<see cref="PstEditFailure.Damaged"/>). Nothing was written: the file still holds the last commit.</exception>
    /// <exception cref="InvalidOperationException"><paramref name="replacement"/> still has parts to read and a commit has removed them (see <see cref="View"/>).
    /// The item keeps the content of the last commit.</exception>
    /// <exception cref="ObjectDisposedException">The store is disposed, or <paramref name="replacement"/> still has parts to read from a source that has been closed.
    /// The item keeps the content of the last commit.</exception>
    public void ReplaceMessage(Nid message, MapiMessage replacement)
    {
        ThrowIfDisposed();
        ArgumentNullException.ThrowIfNull(replacement);
        CommitIfTouched(message.Value);
        NodeEntry node = MessageNodeOrThrow(message);
        bool associated = message.Type == NidType.AssocMessage;
        FolderState f = Editable(node.Parent);
        // Write first: if the item cannot be written, the folder's committed row is still in place.
        PstWrittenMessage w = WriteWhole(replacement, message, node.Parent, associated, "message " + message, f.Columns(associated), wholeOnly: true);
        f.RemoveCommittedRow(this, associated, message.Value);
        f.AddRow(associated, message.Value, w.Row, unread: !associated && (w.Flags & 1) == 0);
        _touched.Add(message.Value);
        Pending(1);
    }

    // An item that stops part-way (a source that has been closed, or has changed) must leave nothing for the next commit to take along.
    private PstWrittenMessage WriteWhole(MapiMessage message, Nid nid, Nid folder, bool associated, string location, (ushort Id, ushort Type)[] columns,
        bool wholeOnly = false)
    {
        _ed.BeginItem();
        try
        {
            PstWrittenMessage w = _items.WriteMessage(message, nid, folder, associated, location, columns, wholeOnly);
            _ed.EndItem();
            return w;
        }
        catch
        {
            _ed.DiscardItem();
            throw;
        }
    }

    /// <summary>Deletes an item, freeing its blocks (and zeroing them, unless the options say not to) at commit. There is no Deleted Items step: it is gone.</summary>
    /// <param name="message">The item's NID.</param>
    /// <exception cref="PstEditException">There is no such item. Nothing was written: the file still holds the last commit.</exception>
    public void DeleteMessage(Nid message)
    {
        ThrowIfDisposed();
        NodeEntry node = MessageNodeOrThrow(message);
        bool associated = message.Type == NidType.AssocMessage;
        FolderState f = Editable(node.Parent);
        if (!f.DropAddedRow(associated, message.Value, out _))
        {
            f.RemoveCommittedRow(this, associated, message.Value);
        }

        _ed.RemoveNode(message);
        _touched.Remove(message.Value);
        Pending(1);
    }

    /// <summary>Moves an item to another folder: the item's node keeps its blocks, and only the two folders' tables and its parent change.</summary>
    /// <param name="message">The item's NID.</param>
    /// <param name="destination">The destination folder's NID.</param>
    /// <exception cref="PstEditException">There is no such item or folder. Nothing was written: the file still holds the last commit.</exception>
    public void MoveMessage(Nid message, Nid destination)
    {
        ThrowIfDisposed();
        NodeEntry node = MessageNodeOrThrow(message);
        if (node.Parent == destination)
        {
            return;
        }

        bool associated = message.Type == NidType.AssocMessage;
        FolderState from = Editable(node.Parent);
        FolderState to = Editable(destination);
        byte[]?[]? cells;
        bool unread;
        (ushort Id, ushort Type)[] fromColumns = from.Columns(associated);
        (ushort Id, ushort Type)[] toColumns = to.Columns(associated);
        if (from.DropAddedRow(associated, message.Value, out byte[]?[]? added))
        {
            cells = added;
            unread = !associated && from.LastDroppedUnread;
        }
        else
        {
            cells = from.CommittedCells(this, associated, message.Value)
                ?? throw new PstEditException(PstEditFailure.Damaged, $"folder {node.Parent} does not list item {message}, which names it as its folder. Nothing was written");
            unread = from.RemoveCommittedRow(this, associated, message.Value);
        }

        byte[]?[] row = cells is null ? new byte[]?[toColumns.Length] : Remap(cells, fromColumns, toColumns);
        to.AddRow(associated, message.Value, row, unread);
        _ed.SetNodeParent(message, destination);
        Pending(1);
    }

    // ---- folders -----------------------------------------------------------------------------------------------------------------------

    /// <summary>Creates a folder under another (MS-PST 2.4.4): its property context and its hierarchy, contents and associated-contents tables.</summary>
    /// <param name="parent">The parent folder's NID.</param>
    /// <param name="name">The display name.</param>
    /// <param name="containerClass">The container class (such as <c>IPF.Note</c>), or null for none.</param>
    /// <returns>The new folder's NID.</returns>
    /// <exception cref="PstEditException">There is no such parent. Nothing was written: the file still holds the last commit.</exception>
    public Nid CreateFolder(Nid parent, string name, string? containerClass = "IPF.Note")
    {
        ThrowIfDisposed();
        ArgumentNullException.ThrowIfNull(name);
        FolderState p = Editable(parent);
        Nid nid;
        do
        {
            // The folder's tables are numbered after it, and writing them must not take the place of nodes a damaged store still holds.
            nid = _ed.AllocateNid(NidType.NormalFolder);
        }
        while (new[] { NidType.SearchFolder, NidType.HierarchyTable, NidType.ContentsTable, NidType.AssocContentsTable, NidType.SearchContentsTable }
            .Any(t => _ed.TryGetNode(TableNid(nid, t), out _)));

        // The folder's three tables take its index, and the repair tool of Outlook wants their counters to reach it.
        _ed.RaiseNidCounter(NidType.HierarchyTable, nid.Index);
        _ed.RaiseNidCounter(NidType.ContentsTable, nid.Index);
        _ed.RaiseNidCounter(NidType.AssocContentsTable, nid.Index);
        var f = new FolderState(this, nid, parent, isNew: true) { Name = name, ContainerClass = containerClass };
        _folders[nid.Value] = f;
        p.AddedChildren[nid.Value] = default;
        p.ChildrenChanged = true;
        _touched.Add(nid.Value);
        Pending(1);
        return nid;
    }

    /// <summary>Changes a folder's display name.</summary>
    /// <param name="folder">The folder's NID.</param>
    /// <param name="name">The new name.</param>
    /// <exception cref="PstEditException">There is no such folder. Nothing was written: the file still holds the last commit.</exception>
    public void RenameFolder(Nid folder, string name)
    {
        ThrowIfDisposed();
        ArgumentNullException.ThrowIfNull(name);
        FolderState f = Editable(folder);
        f.Name = name;
        f.Renamed = true;
        Pending(1);
    }

    /// <summary>Moves a folder, with everything in it, under another: only the folder's parent and the two hierarchy tables change.</summary>
    /// <param name="folder">The folder's NID.</param>
    /// <param name="destination">The new parent's NID.</param>
    /// <exception cref="PstEditException">There is no such folder, or the destination is the folder itself or inside it. Nothing was written: the file still holds the last commit.</exception>
    public void MoveFolder(Nid folder, Nid destination)
    {
        ThrowIfDisposed();
        FolderState f = Editable(folder);
        FolderState to = Editable(destination);
        if (f.Parent == folder)
        {
            throw new PstEditException(PstEditFailure.InvalidFolderOperation, "the root folder cannot be moved");
        }

        // The root's children (the top of the store, the search root, the spam-search folder) are fixtures of the store: Outlook
        // never moves them and its repair tool rejects a store where they have another parent.
        if (to.Parent == destination || FolderOrThrow(f.Parent).Parent == f.Parent)
        {
            throw new PstEditException(PstEditFailure.InvalidFolderOperation, "the root's own subfolders cannot be moved, and nothing can be moved into the root");
        }

        var passed = new HashSet<uint>();
        for (Nid at = destination; passed.Add(at.Value); )
        {
            if (at == folder)
            {
                throw new PstEditException(PstEditFailure.InvalidFolderOperation, "a folder cannot be moved into itself");
            }

            Nid up = FolderOrThrow(at).Parent;
            if (up == at)
            {
                break;
            }

            at = up;
        }

        if (f.Parent == destination)
        {
            return;
        }

        FolderState from = Editable(f.Parent);
        // A folder moved twice in one transaction was never in the middle parent's committed table; one moved back is simply where it was.
        Nid origin = f.Parent;
        if (from.AddedChildren.Remove(folder.Value, out Nid cameFrom))
        {
            origin = cameFrom;
        }
        else if (!f.IsNew)
        {
            from.RemovedChildren.Add(folder.Value);
        }

        from.ChildrenChanged = true;
        if (!f.IsNew && origin == destination)
        {
            to.RemovedChildren.Remove(folder.Value);
        }
        else
        {
            to.AddedChildren[folder.Value] = f.IsNew ? default : origin;
        }

        to.ChildrenChanged = true;
        f.Parent = destination;
        f.Moved = true;
        if (!f.IsNew)
        {
            _ed.SetNodeParent(folder, destination);
        }

        Pending(1);
    }

    /// <summary>
    /// Deletes a folder with its subfolders and items. The folder is unlinked and committed first, so a stop part-way leaves a consistent file;
    /// the items are then freed in batches, each committed. Changes that were waiting are committed before anything else.
    /// </summary>
    /// <param name="folder">The folder's NID.</param>
    /// <exception cref="PstEditException">There is no such folder; it is the root, one of the root's own subfolders, or is or holds the store's Deleted Items
    /// folder; or a table of it or of a folder under it is damaged (<see cref="PstEditFailure.Damaged"/>).</exception>
    public void DeleteFolder(Nid folder)
    {
        ThrowIfDisposed();
        FolderState f = Editable(folder);
        if (f.Parent == folder)
        {
            throw new PstEditException(PstEditFailure.InvalidFolderOperation, "the root folder cannot be deleted");
        }

        if (Editable(f.Parent).Parent == f.Parent)
        {
            throw new PstEditException(PstEditFailure.InvalidFolderOperation, "the root's own subfolders cannot be deleted");
        }

        Subtree(folder);   // every refusal comes before the first write
        Commit();
        (List<Nid> folders, List<Nid> search) = Subtree(folder);
        FolderState parent = Editable(FolderOrThrow(folder).Parent);
        var items = new HashSet<uint>();
        var tables = new HashSet<(Bid, Bid)>();
        var gone = folders.Select(static n => n.Value).ToHashSet();
        try
        {
            for (int i = folders.Count - 1; i >= 0; i--)
            {
                UnlinkFolder(folders[i], items, tables);
            }

            foreach (Nid child in search)
            {
                _ed.RemoveNode(TableNid(child, NidType.SearchContentsTable));
                _ed.RemoveNode(child);
            }

            parent.RemovedChildren.Add(folder.Value);
            parent.ChildrenChanged = true;
            Pending(1);
            Commit();
        }
        catch
        {
            // Some of the folders are gone from the editor and the hierarchy does not know it yet.
            _broken = true;
            throw;
        }

        foreach (uint id in items)
        {
            // Only an item whose own node says it is in a folder being deleted: a row naming some other folder's item must not take it along.
            Nid item = new(id);
            if (_ed.TryGetNode(item, out NodeEntry node) && gone.Contains(node.Parent.Value))
            {
                _ed.RemoveNode(item);
            }

            if (_ed.PendingBytes > 4 << 20)
            {
                _ed.CommitOwned();
            }
        }

        _ed.CommitOwned();
        Reload();
    }

    // Removes a folder's own nodes and collects the items its tables list (the caller frees them after the commit).
    private void UnlinkFolder(Nid folder, HashSet<uint> items, HashSet<(Bid, Bid)> tables)
    {
        foreach (NidType type in new[] { NidType.ContentsTable, NidType.AssocContentsTable })
        {
            Nid table = TableNid(folder, type);
            // Tables that share their blocks have the same rows: read once.
            if (!_ed.TryGetNode(table, out NodeEntry node) || !tables.Add((node.Data, node.Sub)))
            {
                continue;
            }

            using var rows = OldTable.Open(_ed.Committed, table, type == NidType.ContentsTable ? PstItemWriter.ContentsColumns : PstItemWriter.AssocColumns);
            items.UnionWith(rows.RowIds().Where(static id => new Nid(id).Type is NidType.NormalMessage or NidType.AssocMessage));
        }

        _ed.RemoveNode(TableNid(folder, NidType.HierarchyTable));
        _ed.RemoveNode(TableNid(folder, NidType.ContentsTable));
        _ed.RemoveNode(TableNid(folder, NidType.AssocContentsTable));
        // A search folder numbered like this one has its result table where this folder's would be.
        if (!_ed.TryGetNode(TableNid(folder, NidType.SearchFolder), out _))
        {
            _ed.RemoveNode(TableNid(folder, NidType.SearchContentsTable));
        }

        _ed.RemoveNode(folder);
    }

    // ---- commit ------------------------------------------------------------------------------------------------------------------------

    /// <summary>
    /// Writes the tables and counts that the changes touched, then commits crash-consistently: after a stop at any point the file opens with all of the
    /// changes since the last commit or none of them. Does nothing when there are no changes.
    /// </summary>
    /// <exception cref="IOException">A write failed; the store can only be disposed, and the file holds the last commit.</exception>
    /// <remarks>Whatever else stops a commit part-way also leaves the store fit only to be disposed.</remarks>
    public void Commit()
    {
        ThrowIfDisposed();
        if (!HasChanges)
        {
            return;
        }

        try
        {
            FlushFolders();
            _ed.CommitOwned();
        }
        catch
        {
            // Half of the changes may be in the node tree: a second attempt would apply them again.
            _broken = true;
            throw;
        }

        KeepChecks();
        Reload();
    }

    /// <summary>Drops every change since the last commit.</summary>
    public void Rollback()
    {
        ThrowIfDisposed();
        try
        {
            _ed.RollbackOwned();
        }
        catch
        {
            _broken = true;
            throw;
        }

        Reload();
    }

    private void Pending(int rows)
    {
        _dirty = true;
        _pendingRows += rows;
        if (_options.AutoCommitRows > 0 && (_pendingRows >= _options.AutoCommitRows || _ed.PendingBytes > 16 << 20))
        {
            Commit();
        }
    }

    private void CommitIfTouched(uint nid)
    {
        if (_touched.Contains(nid))
        {
            Commit();
        }
    }

    /// <inheritdoc/>
    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        if (_link is not null)
        {
            _link.Closed = true;
        }

        ReleaseFolders();
        _view?.Dispose();
        _ed.Dispose();
    }

    /// <inheritdoc/>
    public ValueTask DisposeAsync()
    {
        Dispose();
        return ValueTask.CompletedTask;
    }

    // ---- lookups -----------------------------------------------------------------------------------------------------------------------

    internal static Nid TableNid(Nid folder, NidType type) => new((folder.Value & ~0x1Fu) | (uint)type);

    private FolderState FolderOrThrow(Nid nid)
    {
        if (_folders.TryGetValue(nid.Value, out FolderState? f))
        {
            return f;
        }

        if (nid.Type != NidType.NormalFolder || !_ed.TryGetNode(nid, out NodeEntry node))
        {
            throw new PstEditException(PstEditFailure.FolderNotFound, $"there is no folder {nid}");
        }

        f = new FolderState(this, nid, node.Parent, isNew: false);
        _folders[nid.Value] = f;
        return f;
    }

    private NodeEntry MessageNodeOrThrow(Nid nid)
    {
        if (nid.Type is not (NidType.NormalMessage or NidType.AssocMessage) || !_ed.TryGetNode(nid, out NodeEntry node))
        {
            throw new PstEditException(PstEditFailure.ItemNotFound, $"there is no item {nid}");
        }

        return node;
    }

    internal NdbFile Committed => _ed.Committed;

    // Maps a row's cells from one column list to another by property tag; cells the destination has no column for are dropped.
    internal static byte[]?[] Remap(byte[]?[] cells, (ushort Id, ushort Type)[] from, (ushort Id, ushort Type)[] to)
    {
        var result = new byte[]?[to.Length];
        for (int i = 0; i < to.Length; i++)
        {
            int j = Array.IndexOf(from, to[i]);
            if (j >= 0 && j < cells.Length)
            {
                result[i] = cells[j];
            }
        }

        return result;
    }

    internal static byte[] I32(int v)
    {
        byte[] b = new byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(b, v);
        return b;
    }

    internal static byte[] Utf16(string s) => Encoding.Unicode.GetBytes(s);
}
