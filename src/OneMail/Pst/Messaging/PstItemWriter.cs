using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using RecursiveAI.OneArchive;
using RecursiveAI.OneArchive.Cfb;
using RecursiveAI.OneMail.Conversion;
using RecursiveAI.OneMail.Mapi;
using RecursiveAI.OneMail.Pst.Ltp;
using RecursiveAI.OneMail.Pst.Ndb;

namespace RecursiveAI.OneMail.Pst.Messaging;

/// <summary>What the folder needs to remember of a message it has just had written: its rows for the folder's tables and its flags.</summary>
internal sealed class PstWrittenMessage
{
    public byte[]?[] ContentsRow { get; init; } = [];
    public byte[]?[] AssocRow { get; init; } = [];

    /// <summary>The row for the columns the caller passed: those of the folder table it goes into.</summary>
    public byte[]?[] Row { get; init; } = [];
    public int Flags { get; init; }

    /// <summary>The values the tables carry for this message beyond its own properties (flags, size, status, last modification time), by column ID.</summary>
    public Dictionary<ushort, byte[]> Effective { get; init; } = [];
}

/// <summary>
/// Turns MAPI items into nodes (MS-PST 2.4.5 and 2.4.6): the message property context, the recipient and attachment tables, attachment objects,
/// embedded messages and value subnodes; keeps the name-to-ID map (2.4.7); writes the template tables at the end.
/// </summary>
internal sealed class PstItemWriter
{
    private const int MaxNamedProperties = 0x7FFF;
    private const int MaxChildren = 0xFFFF;

    // MS-PST 2.4.4.4.1, 2.4.4.5.1, 2.4.4.6.1, 2.4.8.6.2.1, 2.4.5.3.1 and 2.4.6.1.1: the template tables' columns.
    internal static readonly (ushort Id, ushort Type)[] HierarchyColumns =
    [
        (0x0E30, 0x102), (0x0E33, 0x14), (0x0E34, 0x102), (0x0E38, 3), (0x3001, 0x1F), (0x3602, 3), (0x3603, 3), (0x360A, 0xB), (0x3613, 0x1F), (0x6635, 3), (0x6636, 3),
    ];

    internal static readonly (ushort Id, ushort Type)[] ContentsColumns =
    [
        (0x0017, 3), (0x001A, 0x1F), (0x0036, 3), (0x0037, 0x1F), (0x0039, 0x40), (0x0042, 0x1F), (0x0057, 0xB), (0x0058, 0xB), (0x0070, 0x1F), (0x0071, 0x102),
        (0x0E03, 0x1F), (0x0E04, 0x1F), (0x0E06, 0x40), (0x0E07, 3), (0x0E08, 3), (0x0E17, 3), (0x0E30, 0x102), (0x0E33, 0x14), (0x0E34, 0x102), (0x0E38, 3),
        (0x0E3C, 0x102), (0x0E3D, 0x102), (0x1097, 3), (0x3008, 0x40), (0x3013, 0x102), (0x65C6, 3),
    ];

    internal static readonly (ushort Id, ushort Type)[] AssocColumns =
    [
        (0x001A, 0x1F), (0x0E07, 3), (0x0E17, 3), (0x3001, 0x1F), (0x6800, 0x1F), (0x6803, 0xB), (0x6805, 0x1003), (0x7003, 3), (0x7004, 0x102), (0x7005, 0x102),
        (0x7006, 0x1F), (0x7007, 3), (0x682F, 0x1F),
    ];

    internal static readonly (ushort Id, ushort Type)[] SearchContentsColumns =
    [
        (0x0017, 3), (0x001A, 0x1F), (0x0036, 3), (0x0037, 0x1F), (0x0042, 0x1F), (0x0057, 0xB), (0x0058, 0xB), (0x0E03, 0x1F), (0x0E04, 0x1F), (0x0E05, 0x1F), (0x0E06, 0x40),
        (0x0E07, 3), (0x0E08, 3), (0x0E17, 3), (0x0E2A, 0xB), (0x3008, 0x40), (0x67F1, 3),
    ];

    // The columns of the tables Outlook writes besides the ones MS-PST lists; read from files it wrote.
    internal static readonly (ushort Id, ushort Type)[] ReceiveFolderColumns = [(0x001A, 0x1F), (0x6605, 3)];

    internal static readonly (ushort Id, ushort Type)[] OutgoingQueueColumns =
    [
        (0x000F, 0x40), (0x0039, 0x40), (0x0E07, 3), (0x0E10, 3), (0x0E14, 3), (0x0E29, 0x1F), (0x0EA2, 3), (0x67F1, 3),
    ];

    internal static readonly (ushort Id, ushort Type)[] Template1Columns = [(0x0E33, 0x14), (0x0E37, 0x102), (0x0E38, 3)];

    internal static readonly (ushort Id, ushort Type)[] Template2Columns =
    [
        (0x001A, 0x1F), (0x0E30, 0x102), (0x0E31, 0x102), (0x0E33, 0x14), (0x0E34, 0x102), (0x0E38, 3), (0x0E3E, 0x102),
    ];

    internal static readonly (ushort Id, ushort Type)[] Template3Columns = [(0x0E33, 0x14), (0x3007, 0x40)];

    private static readonly (ushort Id, ushort Type)[] RecipientColumns =
    [
        (0x0C15, 3), (0x0E0F, 0xB), (0x0FF9, 0x102), (0x0FFE, 3), (0x0FFF, 0x102), (0x3001, 0x1F), (0x3002, 0x1F), (0x3003, 0x1F), (0x300B, 0x102), (0x3900, 3),
        (0x39FF, 0x1F), (0x3A40, 0xB),
    ];

    private static readonly (ushort Id, ushort Type)[] AttachmentColumns = [(0x0E20, 3), (0x3704, 0x1F), (0x3705, 3), (0x370B, 3)];

    private readonly INdbNodeSink _file;
    private readonly PstBuilderOptions _options;
    private readonly DateTimeOffset _timestamp;
    private readonly List<PstWriteDefect> _defects;
    private readonly Dictionary<MapiNamedProperty, ushort> _nameIds = [];
    private readonly List<MapiNamedProperty> _names = [];
    private bool _string8Seen;   // set while collecting: some property of the message being written is a PtypString8

    private sealed class Prop
    {
        public ushort Id;
        public ushort Type;
        public MapiProperty? Source;
        public byte[]? Bytes;
    }

    // Subnode NIDs that are unique within one top-level message: value subnodes, attachment objects and embedded messages.
    private sealed class Ctx
    {
        public uint Ltp;
        public uint Attach = 0x400;
        public EmbeddedExpansion? Expansion;
        public Nid NextLtp() => new((++Ltp << 5) | (uint)NidType.Ltp);
        public Nid NextAttachment() => new((Attach++ << 5) | (uint)NidType.Attachment);
    }

    // Where the file's NID counters come from: an embedded message takes the next NID of a top-level message, as in files Outlook wrote, and the highest
    // attachment index used is noted so the header's counter for attachments reaches it (the repair tool of Outlook checks both).
    private readonly Func<Nid>? _nextEmbeddedMessage;
    private readonly Action<uint>? _noteAttachmentIndex;

    public PstItemWriter(INdbNodeSink file, PstBuilderOptions options, DateTimeOffset timestamp, List<PstWriteDefect> defects,
        Func<Nid>? nextEmbeddedMessage = null, Action<uint>? noteAttachmentIndex = null)
    {
        _nextEmbeddedMessage = nextEmbeddedMessage;
        _noteAttachmentIndex = noteAttachmentIndex;
        _file = file;
        _options = options;
        _timestamp = timestamp;
        _defects = defects;
    }

    private int _incomplete;
    private int _cut;   // values left out because their source did not have them whole

    private void LeaveOut(MapiProperty p, string location)
    {
        _cut++;
        Report(PstWriteDefectKind.SourceIncomplete, location, $"property {p.Tag} is not whole in the source and was left out");
    }

    private void Report(PstWriteDefectKind kind, string location, string detail)
    {
        // What a source lacked is reported past the limit too: the other kinds must not crowd it out.
        if (_defects.Count < 10_000 || (kind == PstWriteDefectKind.SourceIncomplete && _incomplete++ < 10_000))
        {
            _defects.Add(new PstWriteDefect(kind, location, detail));
        }
    }

    private static byte[] I32(int v)
    {
        byte[] b = new byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(b, v);
        return b;
    }

    private static byte[] FileTime(DateTimeOffset t)
    {
        byte[] b = new byte[8];
        BinaryPrimitives.WriteInt64LittleEndian(b, t.UtcDateTime.ToFileTimeUtc());
        return b;
    }

    // ---- named properties (MS-PST 2.4.7) --------------------------------------------------------------------------------------------------

    private bool _namesFrozen;

    /// <summary>
    /// Starts from the names an existing file's map defines, so that a new item uses the same property IDs for them (ID 0x8000 + index). A map with gaps
    /// cannot be extended without renumbering, and one that was not read <paramref name="whole"/> would lose entries when written again: new names are then
    /// refused with a defect, and the names it has stay in use.
    /// </summary>
    internal void SeedNames(IEnumerable<KeyValuePair<ushort, MapiNamedProperty>> existing, bool whole = true)
    {
        _namesFrozen = !whole;
        var sorted = existing.OrderBy(static e => e.Key).ToList();
        for (int i = 0; i < sorted.Count; i++)
        {
            _namesFrozen |= sorted[i].Key != 0x8000 + i;

            _names.Add(sorted[i].Value);
            _nameIds.TryAdd(sorted[i].Value, sorted[i].Key);
        }
    }

    internal int NameCount => _names.Count;

    internal LtpNodeResult BuildNameMapNode() => BuildNameMap();

    private ushort NameId(MapiNamedProperty name)
    {
        if (_nameIds.TryGetValue(name, out ushort id))
        {
            return id;
        }

        if (_namesFrozen || _names.Count >= MaxNamedProperties)
        {
            return 0;
        }

        id = (ushort)(0x8000 + _names.Count);
        _nameIds[name] = id;
        _names.Add(name);
        return id;
    }

    private LtpNodeResult BuildNameMap()
    {
        // libpff refuses a map whose entry, GUID or string stream is empty, so a store that lacks a kind of name gets one (a numbered name in
        // the Common set, the public string "Keywords"). Nothing refers to them.
        if (!_names.Exists(static n => n.PropertySet != MapiPropertySets.Mapi && n.PropertySet != MapiPropertySets.PublicStrings))
        {
            NameId(new MapiNamedProperty(MapiPropertySets.Common, 0x8503u));
        }

        if (!_names.Exists(static n => n.IsString))
        {
            NameId(new MapiNamedProperty(MapiPropertySets.PublicStrings, "Keywords"));
        }

        var guids = new List<Guid>();
        var strings = new List<byte>();
        const int Buckets = 251;
        var entries = new byte[_names.Count * 8];
        var bucketRecords = new List<byte[]>[Buckets];
        for (int i = 0; i < _names.Count; i++)
        {
            MapiNamedProperty n = _names[i];
            int g;
            if (n.PropertySet == MapiPropertySets.Mapi)
            {
                g = 1;
            }
            else if (n.PropertySet == MapiPropertySets.PublicStrings)
            {
                g = 2;
            }
            else
            {
                int at = guids.IndexOf(n.PropertySet);
                if (at < 0)
                {
                    guids.Add(n.PropertySet);
                    at = guids.Count - 1;
                }

                g = 3 + at;
            }

            ushort word = (ushort)((g << 1) | (n.IsString ? 1 : 0));
            uint dw = n.Lid;
            uint hashed = n.Lid;
            if (n.IsString)
            {
                byte[] chars = Encoding.Unicode.GetBytes(n.Name!);
                dw = (uint)strings.Count;
                hashed = NdbChecksums.Crc32(chars);
                strings.AddRange(I32(chars.Length));
                strings.AddRange(chars);
                while (strings.Count % 4 != 0)
                {
                    strings.Add(0);
                }
            }

            BinaryPrimitives.WriteUInt32LittleEndian(entries.AsSpan(i * 8), dw);
            BinaryPrimitives.WriteUInt16LittleEndian(entries.AsSpan((i * 8) + 4), word);
            BinaryPrimitives.WriteUInt16LittleEndian(entries.AsSpan((i * 8) + 6), (ushort)i);

            // MS-PST 2.4.7.5: the bucket is (dword 0 XOR the low word of dword 1) modulo the bucket count; a string's record holds the CRC of its name.
            byte[] record = new byte[8];
            BinaryPrimitives.WriteUInt32LittleEndian(record, hashed);
            BinaryPrimitives.WriteUInt16LittleEndian(record.AsSpan(4), word);
            BinaryPrimitives.WriteUInt16LittleEndian(record.AsSpan(6), (ushort)i);
            (bucketRecords[(hashed ^ word) % Buckets] ??= []).Add(record);
        }

        var pc = new PropertyContextBuilder(_file.Blocks);
        pc.Set(0x0001, LtpPropertyTypes.PtypInteger32, I32(Buckets));
        var guidBytes = new byte[guids.Count * 16];
        for (int i = 0; i < guids.Count; i++)
        {
            guids[i].TryWriteBytes(guidBytes.AsSpan(i * 16));
        }

        pc.Set(0x0002, LtpPropertyTypes.PtypBinary, guidBytes);
        pc.Set(0x0003, LtpPropertyTypes.PtypBinary, entries);
        pc.Set(0x0004, LtpPropertyTypes.PtypBinary, strings.ToArray());
        for (int b = 0; b < Buckets; b++)
        {
            if (bucketRecords[b] is { } list)
            {
                pc.Set((ushort)(0x1000 + b), LtpPropertyTypes.PtypBinary, list.SelectMany(static r => r).ToArray());
            }
        }

        return pc.Build();
    }

    /// <summary>Writes the nodes that exist once per store: the name-to-ID map, the template tables and the store's own nodes.</summary>
    public void Finish(PstBuilder builder)
    {
        LtpNodeResult map = BuildNameMap();
        _file.AddNode(new NodeEntry(new Nid(PstBuilder.NidNameToIdMap), map.Data, map.WriteSubnodes(_file.Blocks), default));
        WriteTable(_file, new Nid(PstBuilder.NidHierarchyTemplate), HierarchyColumns, []);
        WriteTable(_file, new Nid(PstBuilder.NidContentsTemplate), ContentsColumns, []);
        WriteTable(_file, new Nid(PstBuilder.NidAssocContentsTemplate), AssocColumns, []);
        WriteTable(_file, new Nid(PstBuilder.NidSearchContentsTemplate), SearchContentsColumns, []);
        WriteTable(_file, new Nid(PstBuilder.NidRecipientTable), RecipientColumns, []);
        WriteTable(_file, new Nid(PstBuilder.NidAttachmentTable), AttachmentColumns, []);
        // Tables the repair tool of Outlook looks for in every store (not in MS-PST's list of mandatory nodes): the receive folder table with its one
        // row for the default message class (the empty string), the outgoing queue, and three further template tables.
        WriteTable(_file, new Nid(PstBuilder.NidReceiveFolderTable), ReceiveFolderColumns,
            [(1u, [[], I32(unchecked((int)PstBuilder.NidRootFolder))])]);
        WriteTable(_file, new Nid(PstBuilder.NidOutgoingQueueTable), OutgoingQueueColumns, []);
        WriteTable(_file, new Nid(PstBuilder.NidTemplate1), Template1Columns, []);
        WriteTable(_file, new Nid(PstBuilder.NidTemplate2), Template2Columns, []);
        WriteTable(_file, new Nid(PstBuilder.NidTemplate3), Template3Columns, []);
        // Two more nodes the repair tool of Outlook looks for (found by trying stores without them; MS-PST does not list them):
        // 0xC01, a heap-on-node (client signature 0x9C) holding an empty B-tree-on-heap with 16-byte keys and 4-byte values, which the tool calls
        // the HMP and otherwise recreates; and 0xEC1, a queue of 20-byte search update descriptors (MS-PST 2.4.8.1.1) holding one SUDT_SRCH_ADD for the
        // spam search folder, without which it reports the search folder as lacking an update queue.
        byte[] hmp = [0x18, 0, 0xEC, 0x9C, 0x20, 0, 0, 0, 0, 0, 0, 0, 0x40, 0, 0, 0, 0xB5, 0x10, 0x04, 0, 0, 0, 0, 0, 0x02, 0, 0, 0, 0x0C, 0, 0x10, 0, 0x18, 0];
        _file.AddNode(new NodeEntry(new Nid(0xC01), _file.Blocks.WriteData(hmp).Root, default, default));
        byte[] queue = new byte[20];
        BinaryPrimitives.WriteUInt16LittleEndian(queue.AsSpan(2), 0x0009);   // wSUDType = SUDT_SRCH_ADD; wFlags = 0
        BinaryPrimitives.WriteUInt32LittleEndian(queue.AsSpan(4), PstBuilder.NidSpamSearch);   // SUD_SRCH_ADD.nidSrch
        _file.AddNode(new NodeEntry(new Nid(0xEC1), _file.Blocks.WriteData(queue).Root, default, default));
        builder.WriteStoreNodes();
    }

    // ---- tables --------------------------------------------------------------------------------------------------------------------------------

    /// <summary>Writes a top-level table node: its columns and rows (cells in column order; null for an absent cell).</summary>
    public static void WriteTable(INdbNodeSink file, Nid nid, (ushort Id, ushort Type)[] columns, IEnumerable<(uint RowId, byte[]?[] Cells)> rows, bool streamHeap = false)
    {
        var tc = new TableContextBuilder(file.Blocks, columns, streamHeap: streamHeap, rowIdsAscending: streamHeap);
        int[] map = ColumnMap(tc, columns);
        foreach ((uint rowId, byte[]?[] cells) in rows)
        {
            tc.BeginRow(rowId);
            for (int i = 0; i < cells.Length; i++)
            {
                if (cells[i] is { } v)
                {
                    tc.SetCell(map[i], v);
                }
            }

            tc.EndRow();
        }

        LtpNodeResult r = tc.Build();
        file.AddNode(new NodeEntry(nid, r.Data, r.WriteSubnodes(file.Blocks), default));
    }

    private static int[] ColumnMap(TableContextBuilder tc, (ushort Id, ushort Type)[] columns)
    {
        int[] map = new int[columns.Length];
        for (int i = 0; i < columns.Length; i++)
        {
            map[i] = tc.FindColumn(columns[i].Id, columns[i].Type);
        }

        return map;
    }

    // ---- properties ---------------------------------------------------------------------------------------------------------------------------

    private static bool IsSupportedType(ushort type)
    {
        ushort baseType = (ushort)(type & ~LtpPropertyTypes.MultiValueFlag);
        bool multi = baseType != type;
        return baseType switch
        {
            0x0002 or 0x0003 or 0x0004 or 0x0005 or 0x0006 or 0x0007 or 0x0014 or 0x001E or 0x001F or 0x0040 or 0x0048 or 0x0102 => true,
            0x000A or 0x000B => !multi,
            _ => false,
        };
    }

    private List<Prop> Collect(MapiObject obj, string location, bool skipObject)
    {
        var list = new List<Prop>(obj.Properties.Count + 8);
        var seen = new HashSet<ushort>();
        foreach (MapiProperty p in obj.Properties)
        {
            ushort id = p.Id;
            ushort type = p.Tag.Type;
            if ((skipObject && type == 0x000D) || id is 0x67F2 or 0x67F3)
            {
                continue;   // the row ID and row version belong to a table, not to the object
            }

            if (CarriedContent.IsCutValue(obj, p))
            {
                LeaveOut(p, location);
                continue;
            }

            if (p.Tag.IsNamed)
            {
                if (p.Name is not { } name)
                {
                    Report(PstWriteDefectKind.NamedPropertyUnmapped, location, $"named property {p.Tag} has no name, so it cannot be mapped in this file");
                    continue;
                }

                id = NameId(name);
                if (id == 0)
                {
                    Report(PstWriteDefectKind.NamedPropertyLimit, location, $"{name} does not fit: a store holds {MaxNamedProperties} named properties at most");
                    continue;
                }
            }

            if ((type & ~LtpPropertyTypes.MultiValueFlag) == 0x001E)
            {
                _string8Seen = true;
            }

            if (!IsSupportedType(type))
            {
                Report(PstWriteDefectKind.UnsupportedType, location, $"property {p.Tag} has a type a property context cannot hold");
                continue;
            }

            int fixedSize = LtpPropertyTypes.FixedSize(type);
            if (fixedSize > 0 && p.GetByteLength(0) != fixedSize)
            {
                Report(PstWriteDefectKind.UnsupportedType, location, $"property {p.Tag} has {p.GetByteLength(0)} bytes, but its type needs {fixedSize}");
                continue;
            }

            if (!seen.Add(id))
            {
                Report(PstWriteDefectKind.DuplicateProperty, location, $"property 0x{id:X4} is listed twice; the first is kept");
                continue;
            }

            list.Add(new Prop { Id = id, Type = type, Source = p });
        }

        return list;
    }

    private static Prop? Find(List<Prop> props, ushort id)
    {
        foreach (Prop p in props)
        {
            if (p.Id == id)
            {
                return p;
            }
        }

        return null;
    }

    private void Ensure(List<Prop> props, ushort id, ushort type, byte[] value, string location)
    {
        if (Find(props, id) is not null)
        {
            return;
        }

        props.Add(new Prop { Id = id, Type = type, Bytes = value });
        Report(PstWriteDefectKind.PropertyAdded, location, $"property 0x{id:X4} is required in a PST item and was missing; added");
    }

    // MS-PST 2.3.3.4: a multi-valued property of strings or binaries is its count, the offset of each element, then the elements; the other
    // multi-valued types are their elements back to back.
    private static byte[] Pack(MapiProperty p)
    {
        int n = p.ValueCount;
        int element = LtpPropertyTypes.FixedElementSize(p.Tag.Type);
        using var ms = new MemoryStream();
        if (element > 0)
        {
            for (int i = 0; i < n; i++)
            {
                ms.Write(p.GetBytes(i).Span);
            }

            return ms.ToArray();
        }

        byte[] head = new byte[4 + (4 * n)];
        BinaryPrimitives.WriteUInt32LittleEndian(head, (uint)n);
        long at = head.Length;
        for (int i = 0; i < n; i++)
        {
            BinaryPrimitives.WriteUInt32LittleEndian(head.AsSpan(4 + (4 * i)), (uint)at);
            at += p.GetByteLength(i);
        }

        ms.Write(head);
        for (int i = 0; i < n; i++)
        {
            ms.Write(p.GetBytes(i).Span);
        }

        return ms.ToArray();
    }

    private static long ValueLength(Prop p)
    {
        if (p.Bytes is not null)
        {
            return p.Bytes.Length;
        }

        MapiProperty s = p.Source!;
        if (!s.IsMultiValued)
        {
            return s.GetByteLength(0);
        }

        long total = 0;
        for (int i = 0; i < s.ValueCount; i++)
        {
            total += s.GetByteLength(i);
        }

        return total;
    }

    private void SetProperty(PropertyContextBuilder pc, Prop p, string location)
    {
        if (p.Bytes is not null)
        {
            pc.Set(p.Id, p.Type, p.Bytes);
        }
        else if (p.Source!.IsMultiValued)
        {
            pc.Set(p.Id, p.Type, Pack(p.Source));
        }
        else if (p.Source.GetByteLength(0) > HeapNodeBuilder.MaxAllocation)
        {
            using Stream s = p.Source.OpenRead(0);
            pc.Set(p.Id, p.Type, s, p.Source.GetByteLength(0));
        }
        else
        {
            ReadOnlyMemory<byte> bytes = p.Source.GetBytes(0);
            if (p.Source.Source is PstLazyValue && bytes.Length < p.Source.GetByteLength(0))
            {
                LeaveOut(p.Source, location);   // a block that is listed but cannot be read
                return;
            }

            pc.Set(p.Id, p.Type, bytes.Span);
        }
    }

    private static void SetCell(TableContextBuilder tc, int column, Prop p)
    {
        if (p.Bytes is not null)
        {
            tc.SetCell(column, p.Bytes);
        }
        else if (p.Source!.IsMultiValued)
        {
            tc.SetCell(column, Pack(p.Source));
        }
        else if (p.Source.GetByteLength(0) > HeapNodeBuilder.MaxAllocation)
        {
            using Stream s = p.Source.OpenRead(0);
            tc.SetCell(column, s, p.Source.GetByteLength(0));
        }
        else
        {
            tc.SetCell(column, p.Source.GetBytes(0).Span);
        }
    }

    // ---- messages ------------------------------------------------------------------------------------------------------------------------------

    private sealed record WrittenObject(Bid Data, Bid Sub, long Size, int SizeValue, int Flags, int EffectiveStatus, byte[] LastModified, Dictionary<ushort, byte[]> Added);

    /// <summary>Writes a top-level message node and returns the rows its folder keeps.</summary>
    public PstWrittenMessage WriteMessage(MapiMessage message, Nid nid, Nid folder, bool associated, string location,
        (ushort Id, ushort Type)[]? columns = null, bool wholeOnly = false)
    {
        var ctx = new Ctx();
        int cutBefore = _cut;
        WrittenObject o = WriteMessageObject(message, nid.Value, ctx, 0, location);
        var eff = new Dictionary<ushort, byte[]>
        {
            [0x0E07] = I32(o.Flags),
            [0x0E08] = I32(o.SizeValue),
            [0x0E17] = I32(o.EffectiveStatus),
            [0x3008] = o.LastModified,
        };
        // A property the writer added (the message class of an item that had none) is in the folder's row too: a row without the class made Outlook stop working.
        foreach ((ushort id, byte[] value) in o.Added)
        {
            eff.TryAdd(id, value);
        }

        var written = new PstWrittenMessage
        {
            Flags = o.Flags,
            Effective = eff,
            ContentsRow = associated ? [] : MakeRow(message, ContentsColumns, eff),
            AssocRow = associated ? MakeRow(message, AssocColumns, eff) : [],
            Row = columns is null ? [] : MakeRow(message, columns, eff),
        };

        // Asked after everything has been read, which is what finds the defects.
        var lost = new LossReport();
        SourceLosses.Add(message, lost);
        if (wholeOnly && message is PstMessage && (_cut > cutBefore || lost.Any(static e => e.Name != SourceLosses.DamagedBlocks)))
        {
            throw new PstEditException(PstEditFailure.Damaged,
                $"{location}: the replacement is an item of a store that does not read whole, so replacing with it would keep less than its source holds. Nothing was written");
        }

        foreach (LossEntry e in lost.Take(20))
        {
            Report(PstWriteDefectKind.SourceIncomplete, e.Path.Length == 0 ? location : location + " " + e.Path, e.Name + ": " + e.Reason);
        }

        // The node goes in last: the rows read the message again, and a source that fails then must not leave a node behind (on a replacement, one whose
        // old blocks are already released).
        _file.AddNode(new NodeEntry(nid, o.Data, o.Sub, folder));
        if (ctx.Attach > 0x400)
        {
            _noteAttachmentIndex?.Invoke(ctx.Attach - 1);
        }

        return written;
    }

    internal static byte[]?[] MakeRow(MapiMessage m, (ushort Id, ushort Type)[] columns, Dictionary<ushort, byte[]> effective)
    {
        var cells = new byte[]?[columns.Length];
        for (int i = 0; i < columns.Length; i++)
        {
            (ushort id, ushort type) = columns[i];
            if (effective.TryGetValue(id, out byte[]? e))
            {
                cells[i] = e;
                continue;
            }

            MapiProperty? p = m.Properties.Get(id);
            if (p is null || CarriedContent.IsCutValue(m, p) || p.IsMultiValued)
            {
                continue;
            }

            if (type == 0x1F)
            {
                cells[i] = p.Type switch
                {
                    MapiType.UnicodeString => p.GetBytes(0).ToArray(),
                    MapiType.String8 => Encoding.Unicode.GetBytes(p.AsString(m.String8Encoding) ?? string.Empty),
                    _ => null,
                };
                if (cells[i] is { Length: > HeapNodeBuilder.MaxAllocation })
                {
                    cells[i] = null;
                }
            }
            else if (p.Tag.Type == type)
            {
                int fixedSize = LtpPropertyTypes.FixedSize(type);
                long len = p.GetByteLength(0);
                if ((fixedSize > 0 && len == fixedSize) || (fixedSize == 0 && type == 0x102 && len <= HeapNodeBuilder.MaxAllocation))
                {
                    cells[i] = p.GetBytes(0).ToArray();
                }
            }
        }

        return cells;
    }

    // The template tables declare these columns as PtypString. A value kept as PtypString8 would go to an extra column and leave the standard one empty,
    // and the repair tool of Outlook then reports the row as not matching its sub-object, so the value is written as PtypString.
    private void WidenStrings(List<Prop> props, (ushort Id, ushort Type)[] columns, MapiObject owner, string location)
    {
        foreach ((ushort id, ushort type) in columns)
        {
            if (type == 0x1F && Find(props, id) is { Type: 0x1E, Source: { } narrowSource } narrow)
            {
                narrow.Type = 0x1F;
                narrow.Bytes = Encoding.Unicode.GetBytes(narrowSource.AsString(owner.String8Encoding) ?? string.Empty);
                narrow.Source = null;
                Report(PstWriteDefectKind.PropertyAdjusted, location, $"property 0x{id:X4} was a PtypString8 and was written as PtypString");
            }
        }
    }

    private WrittenObject WriteMessageObject(MapiMessage m, uint key, Ctx ctx, int depth, string location)
    {
        NdbBlockBuilder blocks = _file.Blocks;
        bool outerString8 = _string8Seen;
        _string8Seen = false;
        List<Prop> props = Collect(m, location, skipObject: false);
        if (_options.AddRequiredProperties)
        {
            // The repair tool of Outlook looks for PidTagMessageClass as a Unicode string and reports a message whose class is a PtypString8 as having none.
            // It also compares each Unicode column of the folder's contents row with the property context and reports "row doesn't match sub-object" when
            // the context holds the value as PtypString8 (the subject, for one), so those values are written as PtypString too.
            WidenStrings(props, ContentsColumns, m, location);
        }

        long size = 0;
        var extra = new List<SubnodeEntry>();

        // Recipient table: required for every message, even with no recipients (MS-PST 2.4.5.3).
        IReadOnlyList<MapiRecipient> recipients = m.Recipients;
        if (recipients.Count > MaxChildren)
        {
            Report(PstWriteDefectKind.TooManyChildren, location, $"{recipients.Count} recipients; the first {MaxChildren} were written");
        }

        extra.Add(WriteRecipients(recipients, ctx, location, ref size));

        IReadOnlyList<MapiAttachment> attachments = m.Attachments;
        if (attachments.Count > MaxChildren)
        {
            Report(PstWriteDefectKind.TooManyChildren, location, $"{attachments.Count} attachments; the first {MaxChildren} were written");
        }

        if (attachments.Count > 0)
        {
            extra.AddRange(WriteAttachments(m, attachments, ctx, depth, location, ref size));
        }

        int flags = 0;
        if (Find(props, 0x0E07) is { } fp && fp.Type == 3 && ValueLength(fp) == 4)
        {
            flags = BinaryPrimitives.ReadInt32LittleEndian(fp.Bytes ?? fp.Source!.GetBytes(0).Span);
        }
        else
        {
            flags = attachments.Count > 0 ? 0x10 : 0;   // MSGFLAG_HASATTACH
        }

        // MS-OXCMSG 2.2.1.6: MSGFLAG_HASATTACH says the message has attachments. Outlook shows none for a message whose flags lack it, so a message
        // that has attachments gets the flag.
        if (attachments.Count > 0 && (flags & 0x10) == 0 && Find(props, 0x0E07) is { } flagProp)
        {
            flags |= 0x10;
            flagProp.Source = null;
            flagProp.Bytes = I32(flags);
            Report(PstWriteDefectKind.PropertyAdjusted, location, "PidTagMessageFlags lacked MSGFLAG_HASATTACH on a message with attachments; set");
        }

        // The other way round, the repair tool rejects a message that claims attachments it does not have (a recovered message whose attachment
        // table was lost keeps the flag it was saved with).
        if (attachments.Count == 0 && (flags & 0x10) != 0 && Find(props, 0x0E07) is { } staleFlag)
        {
            flags &= ~0x10;
            staleFlag.Source = null;
            staleFlag.Bytes = I32(flags);
            Report(PstWriteDefectKind.PropertyAdjusted, location, "PidTagMessageFlags had MSGFLAG_HASATTACH on a message with no attachments; cleared");
        }

        byte[] lastModified = FileTime(_timestamp);
        int status = 0;
        bool sizeAdded = false;
        int declared = props.Count;
        if (_options.AddRequiredProperties)
        {
            // MS-PST 2.4.5.1.1: the properties every message property context must have.
            Ensure(props, 0x001A, 0x1F, Encoding.Unicode.GetBytes("IPM.Note"), location);
            Ensure(props, 0x0E07, 3, I32(flags), location);
            // PidTagDisplayTo, ...Cc and ...Bcc (MS-OXOMSG 2.2.1.5 - 2.2.1.7) list the recipients' names by type, "; " between them. The repair tool
            // of Outlook derives them from the recipient table and reports a contents row that disagrees ("row doesn't match sub-object").
            foreach ((int type, ushort id) in new[] { (1, (ushort)0x0E04), (2, (ushort)0x0E03), (3, (ushort)0x0E02) })
            {
                if (Find(props, id) is null)
                {
                    string names = string.Join("; ", recipients.Where(r => (r.RecipientTypeValue ?? 1) == type && !string.IsNullOrEmpty(r.DisplayName)).Select(static r => r.DisplayName));
                    if (names.Length > 0)
                    {
                        Ensure(props, id, 0x1F, Encoding.Unicode.GetBytes(names), location);
                    }
                }
            }

            // PidTagMessageSize is the bytes in the data trees of the message node and all its subnodes, attachments and embedded messages included
            // (what Outlook writes, and what its repair tool checks the folder's row against). It depends on the size of the context it is in, so it is
            // filled in when that context is built.
            // MS-OXCMSG calls it read-only and computed by the store, so a value the item arrives with (it described the layout of the store it came
            // from) is replaced rather than kept; Outlook's repair tool rejects a folder row whose size is far from the node's.
            sizeAdded = true;
            if (Find(props, 0x0E08) is { } existingSize)
            {
                existingSize.Type = 3;
                existingSize.Bytes = I32(0);
                existingSize.Source = null;
            }
            else
            {
                Ensure(props, 0x0E08, 3, I32(0), location);
            }
            Ensure(props, 0x0E17, 3, I32(0), location);
            byte[] created = Find(props, 0x3008) is { } lm && lm.Type == 0x40 && ValueLength(lm) == 8 ? (lm.Bytes ?? lm.Source!.GetBytes(0).ToArray())
                : Find(props, 0x0039) is { } cs && cs.Type == 0x40 && ValueLength(cs) == 8 ? (cs.Bytes ?? cs.Source!.GetBytes(0).ToArray()) : lastModified;
            Ensure(props, 0x3007, 0x40, created, location);
            Ensure(props, 0x3008, 0x40, created, location);
            Ensure(props, 0x300B, 0x102, SearchKey(key, props), location);

            // MS-PST 2.4.5.1.1: PidTagMessageCodepage tells a reader how to decode the item's PtypString8 values. An item that took its code page
            // from somewhere else (an MSG's PidTagInternetCodepage, a locale, the enclosing message) would otherwise be read as windows-1252.
            if (_string8Seen && Find(props, 0x3FFD) is null && m.String8EncodingSource is not (MapiCodePageSource.MessageCodepage or MapiCodePageSource.Default)
                && m.String8Encoding.CodePage > 0)
            {
                Ensure(props, 0x3FFD, 3, I32(m.String8Encoding.CodePage), location);
            }
        }

        if (Find(props, 0x3008) is { } lmp && lmp.Type == 0x40 && ValueLength(lmp) == 8)
        {
            lastModified = lmp.Bytes ?? lmp.Source!.GetBytes(0).ToArray();
        }

        if (Find(props, 0x0E17) is { } sp && sp.Type == 3 && ValueLength(sp) == 4)
        {
            status = BinaryPrimitives.ReadInt32LittleEndian(sp.Bytes ?? sp.Source!.GetBytes(0).Span);
        }

        var pc = new PropertyContextBuilder(blocks, ctx.NextLtp);
        foreach (Prop p in props)
        {
            SetProperty(pc, p, location);
        }

        long extras = size;
        long messageSize = 0;
        LtpNodeResult r = sizeAdded
            ? pc.Build(0x0E08, own => { messageSize = own + extras; return (uint)Math.Min(int.MaxValue, messageSize); })
            : pc.Build();
        if (!sizeAdded)
        {
            messageSize = r.DataLength + r.SubnodeBytes + extras;
        }

        int sizeValue = Find(props, 0x0E08) is { Type: 3 } sv && ValueLength(sv) == 4 && !sizeAdded
            ? BinaryPrimitives.ReadInt32LittleEndian(sv.Bytes ?? sv.Source!.GetBytes(0).Span)
            : (int)Math.Min(int.MaxValue, messageSize);
        Bid sub = r.WriteSubnodes(blocks, extra);
        _string8Seen = outerString8;
        var added = new Dictionary<ushort, byte[]>();
        for (int i = declared; i < props.Count; i++)
        {
            if (props[i].Bytes is { } b)
            {
                added[props[i].Id] = b;
            }
        }

        return new WrittenObject(r.Data, sub, messageSize, sizeValue, flags, status, lastModified, added);
    }

    private static byte[] SearchKey(uint key, List<Prop> props)
    {
        // A stable 16 bytes for the message: a hash of its NID, class and subject.
        using var ms = new MemoryStream();
        ms.Write(I32((int)key));
        foreach (ushort id in new ushort[] { 0x001A, 0x0037 })
        {
            if (Find(props, id) is { Source: { } s } && s.GetByteLength(0) < 4096)
            {
                ms.Write(s.GetBytes(0).Span);
            }
        }

        return SHA256.HashData(ms.ToArray()).AsSpan(0, 16).ToArray();
    }

    private SubnodeEntry WriteRecipients(IReadOnlyList<MapiRecipient> recipients, Ctx ctx, string location, ref long size)
    {
        NdbBlockBuilder blocks = _file.Blocks;
        int count = Math.Min(recipients.Count, MaxChildren);
        var rows = new List<List<Prop>>(count);
        var columns = new List<(ushort Id, ushort Type)>(RecipientColumns);
        var known = new HashSet<uint>(columns.Select(static c => ((uint)c.Id << 16) | c.Type));
        for (int i = 0; i < count; i++)
        {
            List<Prop> props = Collect(recipients[i], location + " recipient " + i, skipObject: true);
            if (_options.AddRequiredProperties)
            {
                WidenStrings(props, RecipientColumns, recipients[i], location + " recipient " + i);
            }

            // MS-OXCMSG makes PidTagRecipientType a required recipient property. Outlook's repair tool treats a recipient table whose rows
            // lack it as unusable (it leaves the table out when it measures an embedded message), so a recipient without one is written as "To" (the property is reported as added).
            Ensure(props, 0x0C15, 3, [1, 0, 0, 0], location + " recipient " + i);
            rows.Add(props);
            foreach (Prop p in props)
            {
                if (known.Add(((uint)p.Id << 16) | p.Type))
                {
                    if (columns.Count >= 253)
                    {
                        Report(PstWriteDefectKind.UnsupportedType, location + " recipient " + i, $"property 0x{p.Id:X4} would be a 254th column of the recipient table; left out");
                        known.Remove(((uint)p.Id << 16) | p.Type);
                        p.Id = 0;
                        continue;
                    }

                    columns.Add((p.Id, p.Type));
                }
            }
        }

        var tc = new TableContextBuilder(blocks, columns, ctx.NextLtp);
        for (int i = 0; i < count; i++)
        {
            tc.BeginRow((uint)(i + 1));
            foreach (Prop p in rows[i])
            {
                if (p.Id == 0)
                {
                    continue;
                }

                SetCell(tc, tc.FindColumn(p.Id, p.Type), p);
            }

            tc.EndRow();
        }

        LtpNodeResult t = tc.Build();
        size += t.DataLength + t.SubnodeBytes;
        return new SubnodeEntry(new Nid(PstBuilder.NidRecipientTable), t.Data, t.WriteSubnodes(blocks));
    }

    private List<SubnodeEntry> WriteAttachments(MapiMessage m, IReadOnlyList<MapiAttachment> attachments, Ctx ctx, int depth, string location, ref long size)
    {
        NdbBlockBuilder blocks = _file.Blocks;
        var entries = new List<SubnodeEntry>();
        int count = Math.Min(attachments.Count, MaxChildren);
        var tc = new TableContextBuilder(blocks, AttachmentColumns, ctx.NextLtp);
        int[] map = ColumnMap(tc, AttachmentColumns);
        for (int i = 0; i < count; i++)
        {
            MapiAttachment a = attachments[i];
            string loc = location + " attachment " + i;
            Nid nid = ctx.NextAttachment();
            List<Prop> props = Collect(a, loc, skipObject: true);
            var extra = new List<SubnodeEntry>();
            MapiMessage? embedded = a.EmbeddedMessage;
            long embeddedSize = 0;
            if (embedded is not null)
            {
                if (depth + 1 > _options.MaxEmbeddingDepth)
                {
                    Report(PstWriteDefectKind.EmbeddingTooDeep, loc, $"embedded messages are nested deeper than {_options.MaxEmbeddingDepth}; the embedded message was left out");
                    embedded = null;
                }
                else if ((ctx.Expansion ??= new EmbeddedExpansion(m)).Enter(embedded) is var refusal && refusal != EmbeddedRefusal.None)
                {
                    // The first embedded message met is the top-level one's, so the record starts with the item being written.
                    Report(PstWriteDefectKind.EmbeddingTooDeep, loc, EmbeddedExpansion.Describe(refusal) + " It was left out.");
                    embedded = null;
                }
                else
                {
                    Nid embNid = _nextEmbeddedMessage?.Invoke() ?? ctx.NextLtp();
                    WrittenObject eo = WriteMessageObject(embedded, embNid.Value, ctx, depth + 1, loc + " embedded");
                    ctx.Expansion.Leave(embedded);
                    extra.Add(new SubnodeEntry(embNid, eo.Data, eo.Sub));
                    embeddedSize = eo.Size;
                    // MS-PST 2.3.3.5 and 2.4.6.2.2: the object property holds the embedded message's subnode NID and its size.
                    byte[] obj = new byte[8];
                    BinaryPrimitives.WriteUInt32LittleEndian(obj, embNid.Value);
                    BinaryPrimitives.WriteUInt32LittleEndian(obj.AsSpan(4), (uint)Math.Min(uint.MaxValue, eo.Size));
                    props.RemoveAll(static p => p.Id == 0x3701);
                    props.Add(new Prop { Id = 0x3701, Type = 0x000D, Bytes = obj });
                }
            }

            if (a.ObjectStorage is { } storage && embedded is null)
            {
                // An OLE attachment without its object is hidden by Outlook (it showed two of three attachments), and how Outlook stores the object
                // in a PST is not documented well enough to write it, so the storage is kept as the bytes of a compound file in an ordinary file attachment.
                props.RemoveAll(static p => p.Id is 0x3701 or 0x3705);
                props.Add(new Prop { Id = 0x3701, Type = 0x102, Bytes = StorageToCompoundFile(storage) });
                props.Add(new Prop { Id = 0x3705, Type = 3, Bytes = I32(1) });
                Report(PstWriteDefectKind.PropertyAdjusted, loc, "the attachment is an OLE object or a raw storage; it was written as a file attachment holding the storage as a compound file");
            }

            int method = Find(props, 0x3705) is { Type: 3 } mp && ValueLength(mp) == 4 ? BinaryPrimitives.ReadInt32LittleEndian(mp.Bytes ?? mp.Source!.GetBytes(0).Span) : (embedded is not null ? 5 : 1);
            if (_options.AddRequiredProperties)
            {
                // MS-PST 2.4.6.2.1: the properties every attachment object must have.
                Ensure(props, 0x3705, 3, I32(method), loc);
                Ensure(props, 0x370B, 3, I32(-1), loc);   // PidTagRenderingPosition: not inline
                // Outlook's PidTagAttachSize is the sum of the sizes of the attachment's property values, the embedded message counted whole in place of
                // the object property's eight bytes (0x0E20 itself, four bytes, included), and its repair tool reports any other value as invalid.
                // It is recomputed even when the item carries one: the sizes of what it describes change when the item is written again, and the tool
                // reports a size that disagrees with the attachment as invalid.
                long sum = 4;
                foreach (Prop p in props)
                {
                    if (p.Id != 0x0E20)
                    {
                        sum += p.Type == 0x000D ? embeddedSize : ValueLength(p);
                    }
                }

                byte[] sizeBytes = I32((int)Math.Min(int.MaxValue, sum));
                if (Find(props, 0x0E20) is { Type: 3 } existing)
                {
                    if (ValueLength(existing) != 4 || !(existing.Bytes ?? existing.Source!.GetBytes(0).ToArray()).AsSpan().SequenceEqual(sizeBytes))
                    {
                        existing.Source = null;
                        existing.Bytes = sizeBytes;
                        Report(PstWriteDefectKind.PropertyAdjusted, loc, "PidTagAttachSize disagreed with the attachment as written and was recomputed");
                    }
                }
                else
                {
                    Ensure(props, 0x0E20, 3, sizeBytes, loc);
                }
            }

            var pc = new PropertyContextBuilder(blocks, ctx.NextLtp);
            foreach (Prop p in props)
            {
                SetProperty(pc, p, loc);
            }

            LtpNodeResult r = pc.Build();
            size += r.DataLength + r.SubnodeBytes + embeddedSize;
            entries.Add(new SubnodeEntry(nid, r.Data, r.WriteSubnodes(blocks, extra)));

            // The attachment table row (MS-PST 2.4.6.1.1): size, file name, method, rendering position.
            tc.BeginRow(nid.Value);
            for (int c = 0; c < AttachmentColumns.Length; c++)
            {
                (ushort id, ushort type) = AttachmentColumns[c];
                Prop? p = Find(props, id);
                if (p is null || p.Type != type)
                {
                    if (id == 0x3704 && Find(props, 0x3704) is { Type: 0x1E, Source: { } s8 })
                    {
                        tc.SetCell(map[c], Encoding.Unicode.GetBytes(s8.AsString(a.String8Encoding) ?? string.Empty));
                    }

                    continue;
                }

                if (ValueLength(p) <= HeapNodeBuilder.MaxAllocation)
                {
                    SetCell(tc, map[c], p);
                }
            }

            tc.EndRow();
        }

        LtpNodeResult t = tc.Build();
        size += t.DataLength + t.SubnodeBytes;
        entries.Add(new SubnodeEntry(new Nid(PstBuilder.NidAttachmentTable), t.Data, t.WriteSubnodes(blocks)));
        return entries;
    }

    private static byte[] StorageToCompoundFile(MapiRawStorage storage)
    {
        using var ms = new MemoryStream();
        using (var w = new CompoundFileWriter(ms, new CompoundFileWriterOptions(), leaveOpen: true))
        {
            w.WriteEntry(new CfbEntry { Name = string.Empty, RawName = string.Empty, Kind = ArchiveEntryKind.Directory, ClassId = storage.ClassId });
            foreach (MapiRawStorageEntry e in storage.Entries)
            {
                string name = "/" + e.Path;
                if (e.IsStorage)
                {
                    w.WriteEntry(new CfbEntry { Name = name, RawName = name, Kind = ArchiveEntryKind.Directory });
                }
                else
                {
                    using Stream content = storage.OpenStream(e.Path);
                    w.WriteEntry(new ArchiveEntry { Name = name, Kind = ArchiveEntryKind.File, Size = e.Length }, content);
                }
            }
        }

        return ms.ToArray();
    }
}
