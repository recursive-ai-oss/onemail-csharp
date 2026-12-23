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
        File = file;
        Options = options;
        Ltp = options.Ltp ?? new LtpOptions();
    }

    public NdbFile File { get; }

    public PstReaderOptions Options { get; }

    public LtpOptions Ltp { get; }

    public PstNameMap Names { get; set; } = PstNameMap.Empty;

    /// <summary>Whether a folder table row that names no node may be answered by the folder's unlisted nodes.</summary>
    public bool NodesDecide { get; set; } = true;

    /// <summary>The expanded size of the file's content, at most <paramref name="times"/> its length.</summary>
    public long ContentBytes(int times) => File.ContentBytes(times);

    private Dictionary<uint, List<Nid>>? _childNodes;

    /// <summary>The folder and message nodes whose node tree entry names <paramref name="folder"/> as parent. The index is built on first use, which only a damaged file needs.</summary>
    public IReadOnlyList<Nid> ChildNodes(Nid folder)
    {
        if (_childNodes is null)
        {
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

    public int Dropped { get; private set; }

    public void Report(MapiObject? owner, MapiDefectKind kind, string location, long offset, string detail)
    {
        var d = new MapiDefect(kind, location, offset, detail);
        // One object's list is bounded too, and more tightly once the store's list is full: many objects may share what is wrong.
        if (owner is not null && owner.Defects.Count < (_defects.Count < Options.MaxDefects ? MaxObjectDefects : MaxObjectDefectsOnceFull))
        {
            owner.AddDefect(d);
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

    public override int Count => IsMulti ? Elements().Length : 1;

    public override long GetLength(int index)
    {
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

        if (!node.TryOpenHeap(ctx, out HeapNode? h, out _) || h is null)
        {
            _length = 0;
            return true;
        }

        using (h)
        {
            (long bytes, long blocks, bool cut, bool sized) = Measure(h);
            if (Budget is { } budget)
            {

                // Each block listed costs something too: a tree may list an empty block any number of times.
                if (!budget.TryTake(bytes + (PstMessageBudget.BlockCost * blocks)))
                {
                    ctx.Report(owner, MapiDefectKind.LimitReached, location, 0, $"a value of {bytes} bytes is left empty: one message, with the messages embedded in it, may load at most {budget.ByteLimit} bytes");
                    _refused = true;
                    _length = 0;
                    return false;
                }
            }

            // A tree that could not be opened is asked for again, so that the heap says what is wrong with the value.
            _length = sized ? bytes : Math.Max(0, h.GetValueLength(value));
            if (cut)
            {
                ctx.Report(owner, MapiDefectKind.LimitReached, location, 0, $"a value is cut to {_length} bytes: its data tree lists blocks again beyond what the file holds, or more blocks than the limit");
            }

            return true;
        }
    }

    private (long Bytes, long Blocks, bool Cut, bool Sized) Measure(HeapNode h)
    {
        if (value.Kind == LtpValueKind.Subnode && h.Subnodes is { } subs && subs.TryGet(new Nid(value.Hnid), out SubnodeEntry entry))
        {
            bool sized = ctx.File.TryGetDataSize(entry.Data, out long length, out int leaves, out bool cut);
            return (length, leaves, cut, sized);
        }

        return (Math.Max(0, h.GetValueLength(value)), 0, false, false);
    }

    /// <summary>
    /// The stored size of the value in bytes, a multi-valued one with its offsets, found without reading it. A data tree many values share is
    /// listed once.
    /// </summary>
    public long EncodedLength()
    {
        if (!node.TryOpenHeap(ctx, out HeapNode? h, out _) || h is null)
        {
            return 0;
        }

        using (h)
        {
            return Measure(h).Bytes;
        }
    }

    public override byte[] Read(int index)
    {
        if (IsMulti)
        {
            return Elements()[index];
        }

        if (!Admit())
        {
            return [];
        }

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
        if (IsMulti)
        {
            return new MemoryStream(Elements()[index], writable: false);
        }

        if (!Admit() || !node.TryOpenHeap(ctx, out HeapNode? h, out _) || h is null)
        {
            return new MemoryStream([], writable: false);
        }

        return new PstValueStream(h, value, Math.Max(0, h.GetValueLength(value)));
    }

    private byte[][] Elements()
    {
        if (_elements is null)
        {
            byte[] whole = [];
            if (Admit() && node.TryOpenHeap(ctx, out HeapNode? h, out _) && h is not null)
            {
                using (h)
                {
                    whole = h.ReadValue(value) ?? [];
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
internal sealed class PstValueStream(HeapNode heap, LtpValueRef value, long length) : Stream
{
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
        if (_position >= length || buffer.IsEmpty)
        {
            return 0;
        }

        int n = _heap.ReadValue(value, _position, buffer[..(int)Math.Min(buffer.Length, length - _position)]);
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
