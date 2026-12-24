using System.Buffers.Binary;
using RecursiveAI.OneMail.Pst.Ltp;
using RecursiveAI.OneMail.Pst.Ndb;

namespace RecursiveAI.OneMail.Pst.Messaging;

// A commit writes a changed folder's property context and tables again from what it reads of them, so whatever cannot be read would be gone. Before an edit
// changes anything, every structure the commit will rewrite is read whole; if one cannot be, the edit is refused and nothing is written.
public sealed partial class PstWritableStore
{
    private const uint MessageStoreNid = 0x21;          // MS-PST 2.4.3
    private const ushort PidTagWastebasket = 0x35E3;     // PidTagIpmWastebasketEntryId

    // What has been read whole, by the blocks read (blocks never change), and whether a table's cells share values. Nodes that name the same blocks are read once.
    private readonly Dictionary<(Bid Data, Bid Sub, bool Table), bool> _sound = [];

    // The nodes read whole so far, and whether each is a table. A node that was refused must not get in: a commit vouches for what these then hold.
    private readonly Dictionary<uint, bool> _checked = [];

    // Tables that read correctly but share values between cells: changing them row by row would free what another row still uses.
    private readonly HashSet<uint> _rewriteOnly = [];

    private static PstEditException Damaged(Nid nid, string what) =>
        new(PstEditFailure.Damaged, $"node {nid} is damaged ({what}); changing it would lose what cannot be read. Nothing was written");

    private bool IsFolder(Nid nid, out NodeEntry node)
    {
        node = default;
        return nid.Type == NidType.NormalFolder && _ed.TryGetNode(nid, out node);
    }

    // The folder, once it and its row in its parent's table can be rewritten without loss.
    private FolderState Editable(Nid folder)
    {
        FolderState f = FolderOrThrow(folder);
        var above = new HashSet<uint> { folder.Value };
        for (Nid at = f.Parent, below = folder; at != below && IsFolder(at, out NodeEntry node); below = at, at = node.Parent)
        {
            if (!above.Add(at.Value))
            {
                throw new PstEditException(PstEditFailure.Damaged, $"folder {folder} is inside a loop of folders that contain each other. Nothing was written");
            }
        }

        if (!f.IsNew)
        {
            CheckFolder(folder);
        }

        Nid parent = f.Parent;
        if (parent != folder && IsFolder(parent, out _) && !(_folders.TryGetValue(parent.Value, out FolderState? p) && p.IsNew))
        {
            CheckTable(TableNid(parent, NidType.HierarchyTable));
        }

        return f;
    }

    private void CheckFolder(Nid folder)
    {
        CheckProperties(folder);
        CheckTable(TableNid(folder, NidType.HierarchyTable));
        CheckTable(TableNid(folder, NidType.ContentsTable));
        CheckTable(TableNid(folder, NidType.AssocContentsTable));
    }

    // True when the node was read whole before. Otherwise its blocks are checked, and the caller reads its content and records it.
    private bool Checked(Nid nid, bool table, out NodeEntry node)
    {
        if (!_ed.TryGetNode(nid, out node))
        {
            throw Damaged(nid, "the node is missing");
        }

        if (_sound.TryGetValue((node.Data, node.Sub, table), out bool shares))
        {
            if (shares)
            {
                _rewriteOnly.Add(nid.Value);
            }

            _checked[nid.Value] = table;
            return true;
        }

        if (_ed.CheckNodeBlocks(node.Data, node.Sub) is { } wrong)
        {
            throw Damaged(nid, wrong);
        }

        return false;
    }

    private long ValueBytesAllowed => _ed.Source.Length + (1 << 20);

    private void CheckProperties(Nid nid)
    {
        if (Checked(nid, table: false, out NodeEntry node))
        {
            return;
        }

        if (!PropertyContext.TryOpen(_ed.Committed, nid, out PropertyContext? pc, out _) || pc is null)
        {
            throw Damaged(nid, "the property context cannot be read");
        }

        using (pc)
        {
            var ids = new HashSet<ushort>();
            long bytes = 0;
            foreach (PcProperty p in pc)
            {
                // An object's content is a subnode the rewrite would not take along.
                long length = p.Type == 0x000D ? -1 : pc.ReadValue(p)?.Length ?? -1;
                bytes += length;
                if (length < 0 || bytes > ValueBytesAllowed || !ids.Add(p.Id))
                {
                    throw Damaged(nid, $"property 0x{p.Id:x4} cannot be read and written again");
                }
            }

            if (pc.Heap.Defects.Count > 0)
            {
                throw Damaged(nid, pc.Heap.Defects[0].Detail);
            }
        }

        _sound[(node.Data, node.Sub, false)] = false;
        _checked[nid.Value] = false;
    }

    // MS-PST 2.3.4: the row index and the row matrix must pair off one to one, and every cell's value must be there.
    private void CheckTable(Nid nid)
    {
        if (Checked(nid, table: true, out NodeEntry node))
        {
            return;
        }

        if (!TableContext.TryOpen(_ed.Committed, nid, out TableContext? table, out _) || table is null)
        {
            throw Damaged(nid, "the table cannot be read");
        }

        using (table)
        {
            byte[] row = new byte[table.RowSize];
            var rows = new HashSet<uint>();
            var values = new List<(uint Hnid, int Column, uint Row)>();
            long previous = -1;
            foreach (TcRowIndexEntry e in table.EnumerateRowIndex())
            {
                if (e.RowId <= previous || !rows.Add(e.RowIndex) || !table.TryReadRow(e.RowIndex, row) || table.GetRow(row).RowId != e.RowId)
                {
                    throw Damaged(nid, $"row 0x{e.RowId:x} is listed twice, out of order, or does not match the row matrix");
                }

                previous = e.RowId;
                TableRow cells = table.GetRow(row);
                for (int i = 0; i < table.Columns.Count; i++)
                {
                    if (table.Columns[i].Id is not (0x67F2 or 0x67F3) && cells.TryGetCell(i, out LtpValueRef v) && v.Kind is LtpValueKind.Heap or LtpValueKind.Subnode)
                    {
                        values.Add((v.Hnid, i, e.RowIndex));
                    }
                }
            }

            // In the order of the values' places, so that each heap block is read once however many rows the table has.
            values.Sort(static (a, b) => a.Hnid.CompareTo(b.Hnid));
            long bytes = 0;
            uint last = 0;
            bool shared = false;
            foreach ((uint hnid, int column, uint index) in values)
            {
                TcColumn c = table.Columns[column];
                long length = table.GetValueLength(new LtpValueRef((hnid & 0x1F) == 0 ? LtpValueKind.Heap : LtpValueKind.Subnode, hnid, 0, 0));
                bytes += length;
                if (length < 0 || bytes > ValueBytesAllowed)
                {
                    throw Damaged(nid, $"the value of column 0x{c.Tag:x8} in matrix row {index} cannot be read");
                }

                shared |= hnid == last;
                last = hnid;
            }

            if (table.Defects.Count > 0)
            {
                throw Damaged(nid, table.Defects[0].Detail);
            }

            // A row past the ones the index lists would be left out of the rewrite.
            if (table.TryReadRow((uint)rows.Count, row))
            {
                throw Damaged(nid, "the row matrix holds rows the row index does not list");
            }

            if (shared)
            {
                _rewriteOnly.Add(nid.Value);
            }

            _sound[(node.Data, node.Sub, true)] = shared;
            _checked[nid.Value] = true;
        }
    }

    // After a commit, what this store wrote over a node it had read whole is whole too.
    private void KeepChecks()
    {
        foreach ((uint nid, bool table) in _checked)
        {
            if (_ed.TryGetNode(new Nid(nid), out NodeEntry node) && _sound.TryAdd((node.Data, node.Sub, table), false))
            {
                _rewriteOnly.Remove(nid);
            }
        }
    }

    // New names can be added to the name-to-ID map (MS-PST 2.4.7) only if writing it again keeps every entry it has.
    private bool NameMapIsWhole(int namesRead)
    {
        Nid nid = new(PstBuilder.NidNameToIdMap);
        if (!_ed.TryGetNode(nid, out NodeEntry node) || _ed.CheckNodeBlocks(node.Data, node.Sub) is not null
            || !PropertyContext.TryOpen(_ed.Committed, nid, out PropertyContext? pc, out _) || pc is null)
        {
            return false;
        }

        using (pc)
        {
            long entries = 0;
            foreach (PcProperty p in pc)
            {
                if (p.Id == 0x0003)
                {
                    entries = pc.ReadValue(p)?.Length ?? -1;
                }
            }

            return entries == 8L * namesRead && pc.Heap.Defects.Count == 0;
        }
    }

    // ---- deleting folders ----------------------------------------------------------------------------------------------------------------

    private Nid Wastebasket()
    {
        // MS-PST 2.4.3.1: an EntryID is four flag bytes, the store's UID and the NID.
        Dictionary<ushort, (ushort Type, byte[] Value)> store = FolderState.ReadProperties(_ed.Committed, new Nid(MessageStoreNid));
        return store.TryGetValue(PidTagWastebasket, out (ushort Type, byte[] Value) id) && id.Value.Length == 24
            ? new Nid(BinaryPrimitives.ReadUInt32LittleEndian(id.Value.AsSpan(20))) : default;
    }

    // The folder and every folder under it, parents first, with each one's subfolders that are search folders. A folder is under another when the
    // other's hierarchy table lists it and its own node names that one as its parent.
    private (List<Nid> Folders, List<Nid> SearchFolders) Subtree(Nid folder)
    {
        var folders = new List<Nid> { folder };
        var search = new List<Nid>();
        var seen = new HashSet<uint> { folder.Value };
        var above = new HashSet<uint>();
        for (Nid at = folder; IsFolder(at, out NodeEntry n) && above.Add(at.Value); at = n.Parent)
        {
        }

        Nid wastebasket = Wastebasket();
        var tables = new HashSet<(Bid, Bid)>();
        var listed = new Dictionary<uint, HashSet<uint>>();
        for (int i = 0; i < folders.Count; i++)
        {
            Nid current = folders[i];
            if (current == wastebasket)
            {
                throw new PstEditException(PstEditFailure.InvalidFolderOperation, "the store's Deleted Items folder cannot be deleted");
            }

            if (!_ed.Committed.Nodes.TryGet(current, out _))
            {
                continue;   // made in this transaction: nothing committed to read
            }

            CheckFolder(current);
            Nid table = TableNid(current, NidType.HierarchyTable);
            using OldTable hierarchy = OldTable.Open(_ed.Committed, table, PstItemWriter.HierarchyColumns);
            // A folder has one parent, so two folders never have the same rows.
            if (hierarchy.RowCount > 0 && _ed.TryGetNode(table, out NodeEntry blocks) && !tables.Add((blocks.Data, blocks.Sub)))
            {
                throw Damaged(current, "its hierarchy table is another folder's too");
            }

            foreach (uint id in hierarchy.RowIds())
            {
                Nid child = new(id);
                if (child.Type is not (NidType.NormalFolder or NidType.SearchFolder) || !_ed.TryGetNode(child, out NodeEntry node))
                {
                    continue;
                }

                if (node.Parent == current)
                {
                    if (seen.Add(id))
                    {
                        (child.Type == NidType.SearchFolder ? search : folders).Add(child);
                    }
                }
                else if (!above.Contains(id) && !MovedAway(id) && !Listed(node.Parent).Contains(id))
                {
                    // Its own parent does not list it, so this listing is the only one: without it the folder could not be found.
                    throw Damaged(current, $"it is the only folder that lists {child}, which names another as its parent");
                }
            }
        }

        return (folders, search);

        // Moved since the last commit: the committed table read here still lists it, and the commit takes it out.
        bool MovedAway(uint id) => _folders.TryGetValue(id, out FolderState? f) && f.Moved;

        HashSet<uint> Listed(Nid parent)
        {
            if (!listed.TryGetValue(parent.Value, out HashSet<uint>? ids))
            {
                using OldTable t = OldTable.Open(_ed.Committed, TableNid(parent, NidType.HierarchyTable), PstItemWriter.HierarchyColumns);
                listed[parent.Value] = ids = [.. t.RowIds()];
            }

            return ids;
        }
    }
}
