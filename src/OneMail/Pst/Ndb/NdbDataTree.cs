using System;
using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Generic;

namespace RecursiveAI.OneMail.Pst.Ndb;

/// <summary>
/// The stream of bytes behind a node or subnode: one data block, or a tree of XBLOCKs and XXBLOCKs over many data blocks
/// (MS-PST 2.2.2.8.3). Leaves are listed on open; their contents are read, checked and decoded on demand.
/// </summary>
/// <remarks>Not thread-safe. Holds one cached block, so sequential reads cost one block read per block.</remarks>
public sealed class NdbDataTree : IDisposable
{
    private readonly NdbFile _file;
    private readonly DataListing _listing;
    private readonly List<BlockEntry> _leaves;
    private readonly List<long> _starts;
    private byte[]? _cache;
    private int _cachedLeaf = -1;
    private int _cachedLength;

    internal NdbDataTree(NdbFile file, Bid root, DataListing listing)
    {
        _file = file;
        _listing = listing;
        _leaves = listing.Leaves;
        _starts = listing.Starts;
        Root = root;
    }

    /// <summary>The BID the tree was opened from (null for a node without data).</summary>
    public Bid Root { get; }

    /// <summary>The total number of data bytes, after any decompression: the sum of the leaf sizes.</summary>
    public long Length => _listing.Length;

    // True when blocks listed again were left out, or the tree is over the leaf limit.
    internal bool Cut => _listing.Cut;

    internal bool Short => _listing.Short;

    /// <summary>The number of data blocks.</summary>
    public int LeafCount => _leaves.Count;

    /// <summary>The BBT entry of the <paramref name="index"/>th data block, in stream order.</summary>
    /// <param name="index">Zero-based leaf index.</param>
    /// <returns>The entry.</returns>
    public BlockEntry GetLeaf(int index) => _leaves[index];

    /// <summary>The number of data bytes in the <paramref name="index"/>th data block, after any decompression.</summary>
    /// <param name="index">Zero-based leaf index.</param>
    /// <returns>The block's logical size.</returns>
    public int GetLeafSize(int index) => (int)((index + 1 < _starts.Count ? _starts[index + 1] : Length) - _starts[index]);

    /// <summary>Copies bytes from inside one data block, for structures (heap blocks, table row blocks) that are laid out per block.</summary>
    /// <param name="leaf">Zero-based leaf index.</param>
    /// <param name="offset">Position inside the block's data.</param>
    /// <param name="destination">Receives the bytes.</param>
    /// <returns>The bytes copied: fewer than requested only at the end of the block, or zero where the block could not be read (defects say why) or the arguments are out of range.</returns>
    public int ReadLeaf(int leaf, int offset, Span<byte> destination)
    {
        if ((uint)leaf >= (uint)_leaves.Count || offset < 0 || (leaf != _cachedLeaf && !Load(leaf)))
        {
            return 0;
        }

        int n = Math.Min(_cachedLength - offset, destination.Length);
        if (n <= 0)
        {
            return 0;
        }

        _cache.AsSpan(offset, n).CopyTo(destination);
        return n;
    }

    // The XBLOCKs the walk met, in order, with the leaves each names; a data tree rewritten in part keeps the XBLOCKs it did not change.
    internal List<(Bid Bid, int FirstLeaf, int Count, int Entries)> XBlocks => _listing.XBlocks;

    // 0 for a root that is a data block, 1 for an XBLOCK, 2 for an XXBLOCK.
    internal int RootLevel => _listing.RootLevel;

    /// <summary>Copies bytes from the stream starting at <paramref name="offset"/>.</summary>
    /// <param name="offset">Position in the stream.</param>
    /// <param name="destination">Receives the bytes.</param>
    /// <returns>The bytes copied: fewer than requested only at the end, or where a block could not be read (defects say why). Zero at or past the end.</returns>
    public int Read(long offset, Span<byte> destination)
    {
        int copied = 0;
        while (copied < destination.Length && offset < Length)
        {
            int leaf = FindLeaf(offset);
            if (leaf != _cachedLeaf && !Load(leaf))
            {
                break;
            }

            int within = (int)(offset - _starts[leaf]);
            int n = Math.Min(_cachedLength - within, destination.Length - copied);
            if (n <= 0)
            {
                break;
            }

            _cache.AsSpan(within, n).CopyTo(destination[copied..]);
            copied += n;
            offset += n;
        }

        return copied;
    }

    private int FindLeaf(long offset)
    {
        int lo = 0, hi = _starts.Count - 1;
        while (lo < hi)
        {
            int mid = (lo + hi + 1) >>> 1;
            if (_starts[mid] <= offset)
            {
                lo = mid;
            }
            else
            {
                hi = mid - 1;
            }
        }

        return lo;
    }

    /// <summary>Set on the data of a value while recovering: a block that fails any check gives no bytes.</summary>
    internal bool CleanOnly { get; set; }

    private bool Load(int leaf)
    {
        // A tree may list one block many times running; the decoded copy serves them all.
        if (_cachedLeaf >= 0 && _leaves[leaf] == _leaves[_cachedLeaf])
        {
            _cachedLeaf = leaf;
            return true;
        }

        _cache ??= ArrayPool<byte>.Shared.Rent(_file.MaxBlockDataSize);
        _cachedLeaf = -1;
        if (!_file.TryReadBlock(_leaves[leaf], _cache, out int length, out NdbCheck check) || (CleanOnly && !(check.SignatureValid && check.CrcValid && check.BidValid)))
        {
            return false;
        }

        _cachedLength = length;
        _cachedLeaf = leaf;
        return true;
    }

    /// <summary>Returns the cache buffer.</summary>
    public void Dispose()
    {
        if (_cache is not null)
        {
            ArrayPool<byte>.Shared.Return(_cache);
            _cache = null;
        }
    }
}

/// <summary>The data blocks of one data tree, in stream order.</summary>
internal sealed class DataListing
{
    public List<BlockEntry> Leaves { get; } = [];

    public List<long> Starts { get; } = [];

    public long Length { get; private set; }

    public List<(Bid Bid, int FirstLeaf, int Count, int Entries)> XBlocks { get; } = [];

    public int RootLevel { get; set; }

    // The places in the file listed so far, while the tree is being listed.
    public HashSet<ulong>? Seen { get; set; }

    public int Repeats { get; set; }

    public bool OverLimit { get; set; }

    public bool Cut => Repeats > 0 || OverLimit;

    // The tree says it holds more than its blocks do, or lists a block that lies past the end of the file.
    public bool Short { get; set; }

    public void Add(in BlockEntry leaf, int logicalSize)
    {
        Leaves.Add(leaf);
        Starts.Add(Length);
        Length += logicalSize;
    }
}

/// <summary>What one XBLOCK lists.</summary>
internal sealed record XBlockListing(BlockEntry[] Leaves, int[] Sizes, int Entries, uint Total);

/// <summary>The subnodes of one node: a tree of SIBLOCKs and SLBLOCKs flattened into a list (MS-PST 2.2.2.8.3.3).</summary>
public sealed class SubnodeTree
{
    private readonly List<SubnodeEntry> _entries = [];
    private bool _unsorted;
    private Dictionary<uint, SubnodeEntry>? _byNid;

    internal SubnodeTree(Bid root)
    {
        Root = root;
    }

    /// <summary>The BID the tree was opened from.</summary>
    public Bid Root { get; }

    /// <summary>The subnode entries in stored order (sorted by NID in a well-formed file).</summary>
    public IReadOnlyList<SubnodeEntry> Entries => _entries;

    internal void Add(in SubnodeEntry e)
    {
        if (_entries.Count > 0 && _entries[^1].Nid.Value >= e.Nid.Value)
        {
            _unsorted = true;
        }

        _entries.Add(e);
    }

    /// <summary>Finds a subnode by its local NID.</summary>
    /// <param name="nid">The subnode's NID.</param>
    /// <param name="entry">The entry, when found.</param>
    /// <returns>True when the node has such a subnode.</returns>
    public bool TryGet(Nid nid, out SubnodeEntry entry)
    {
        if (!_unsorted)
        {
            int lo = 0, hi = _entries.Count - 1;
            while (lo <= hi)
            {
                int mid = (lo + hi) >>> 1;
                uint v = _entries[mid].Nid.Value;
                if (v == nid.Value)
                {
                    entry = _entries[mid];
                    return true;
                }

                if (v < nid.Value)
                {
                    lo = mid + 1;
                }
                else
                {
                    hi = mid - 1;
                }
            }

            entry = default;
            return false;
        }

        // A node may look up as many subnodes as it has, so the entries are indexed rather than scanned each time.
        if (_byNid is null)
        {
            _byNid = new Dictionary<uint, SubnodeEntry>(_entries.Count);
            foreach (SubnodeEntry e in _entries)
            {
                _byNid.TryAdd(e.Nid.Value, e);
            }
        }

        return _byNid.TryGetValue(nid.Value, out entry);
    }
}

public sealed partial class NdbFile
{
    private readonly NdbListings<DataListing> _dataListings = new();
    private readonly NdbListings<XBlockListing> _xblocks = new();
    private readonly NdbListings<SubnodeTree> _subnodeListings = new();

    // What listing each data tree found, kept for as long as the index is: a few words for a block of the file, so never dropped.
    private readonly Dictionary<ulong, (long Length, int Leaves, bool Cut, bool Short, NdbDefect[] Defects)> _dataSizes = [];
    private long _expandedBytes = -1;

    /// <summary>
    /// The file's length, or, where blocks are compressed, the total size of its data blocks once expanded, each place in the file counted
    /// once. Measured on first use. Blocks that nothing refers to count too, so callers cap it at a multiple of the length.
    /// </summary>
    internal long ExpandedBytes
    {
        get
        {
            if (_expandedBytes < 0)
            {
                long total = 0;
                if (Format == NdbFormat.Unicode4K)
                {
                    var seen = new HashSet<ulong>();
                    foreach (BlockEntry b in Blocks)
                    {
                        if (!b.Bid.IsInternal && seen.Add(b.Block.Ib))
                        {
                            total += LogicalSize(b);
                        }
                    }
                }

                _expandedBytes = Math.Max(Length, total);
            }

            return _expandedBytes;
        }
    }

    /// <summary>The expanded size, at most <paramref name="times"/> the file's length.</summary>
    internal long ContentBytes(int times) => Math.Min(ExpandedBytes, times * Math.Min(Length, long.MaxValue / times));

    /// <summary>
    /// Opens the data stream of a node or subnode from its data BID: a single block, or the XBLOCK/XXBLOCK tree.
    /// </summary>
    /// <param name="data">The data BID from an <see cref="NodeEntry"/> or <see cref="SubnodeEntry"/>. Null gives an empty stream.</param>
    /// <returns>
    /// The tree, or null when the root block is missing from the BBT or unreadable. Problems inside the tree (a missing
    /// child, an inconsistent size) are defects and the readable part is returned. A tree may list a block more than once only
    /// while the stream stays within what the file holds; past that, a block listed again is left out
    /// (<see cref="NdbDefectKind.DataTreeTooLarge"/>).
    /// </returns>
    public NdbDataTree? OpenDataTree(Bid data)
    {
        if (data.IsNull)
        {
            return new NdbDataTree(this, data, new DataListing());
        }

        if (data.IsInternal && _dataListings.TryGet(data, out DataListing known, out NdbDefect[] found))
        {
            Replay(found);
            return new NdbDataTree(this, data, known);
        }

        if (!Blocks.TryGet(data, out BlockEntry root))
        {
            Report(NdbDefectKind.BlockNotFound, 0, $"data block {data} is not in the block B-tree");
            return null;
        }

        var listing = new DataListing();
        if (!data.IsInternal)
        {
            listing.Add(root, LogicalSize(root));
            listing.Short = PastEnd(root);
            return new NdbDataTree(this, data, listing);
        }

        byte[] buf = ArrayPool<byte>.Shared.Rent(Layout.MaxBlockData);
        DefectCapture? outer = _capture;
        var mine = new DefectCapture();
        try
        {
            _capture = mine;
            if (!TryReadBlock(root, buf, out int len, out _))
            {
                return null;
            }

            long declared = WalkDataTree(listing, root, buf.AsSpan(0, len));
            if (listing.Repeats > 0)
            {
                Report(NdbDefectKind.DataTreeTooLarge, (long)root.Block.Ib, $"{listing.Repeats} block(s) that data tree {data} lists again are left out: it would hold more than the file does");
            }

            if (declared >= 0 && declared != listing.Length)
            {
                Report(NdbDefectKind.DataTreeSizeMismatch, (long)root.Block.Ib, $"lcbTotal says {declared} bytes, the data blocks hold {listing.Length}");
            }

            listing.Seen = null;
            listing.Short = declared < 0 || declared > listing.Length || listing.Leaves.Exists(b => PastEnd(b));
            NdbDefect[] wrong = mine.ToArray();
            _dataListings.Add(data, listing, wrong, listing.Leaves.Count + listing.XBlocks.Count);
            _dataSizes[data.Normalized.Value] = (listing.Length, listing.Leaves.Count, listing.Cut, listing.Short, wrong);
            return new NdbDataTree(this, data, listing);
        }
        finally
        {
            _capture = outer;
            ArrayPool<byte>.Shared.Return(buf);
        }
    }

    // The length and leaf count OpenDataTree would give, with the defects it would report, without listing a tree a second time. Any number of
    // values may name a tree, and only their sizes are needed to count them. False when the tree cannot be opened.
    internal bool TryGetDataSize(Bid data, out long length, out int leaves, out bool cut, out bool incomplete)
    {
        if (data.IsInternal && _dataSizes.TryGetValue(data.Normalized.Value, out (long Length, int Leaves, bool Cut, bool Short, NdbDefect[] Defects) known))
        {
            (length, leaves, cut, incomplete) = (known.Length, known.Leaves, known.Cut, known.Short);
            Replay(known.Defects);
            return true;
        }

        using NdbDataTree? tree = OpenDataTree(data);
        (length, leaves, cut, incomplete) = tree is null ? (0, 0, false, true) : (tree.Length, tree.LeafCount, tree.Cut, tree.Short);
        return tree is not null;
    }

    private bool PastEnd(in BlockEntry block) => (long)block.Block.Ib < 0 || (long)block.Block.Ib > Length - block.Size;

    // On a 4 KiB file a compressed block stores its uncompressed size in the block trailer; elsewhere the size is cb.
    internal int LogicalSize(in BlockEntry entry)
    {
        if (Layout.Format != NdbFormat.Unicode4K || entry.Bid.IsInternal)
        {
            return entry.Size;
        }

        int total = Layout.BlockTotal(entry.Size);
        long ib = (long)entry.Block.Ib;
        if (ib < 0 || ib + total > Length)
        {
            return entry.Size;
        }

        Span<byte> trailer = stackalloc byte[24];
        if (ReadRaw(ib + total - Layout.BlockTrailerSize, trailer) != trailer.Length)
        {
            return entry.Size;
        }

        int ucb = BinaryPrimitives.ReadUInt16LittleEndian(trailer[18..]);
        return ucb != 0 && ucb != entry.Size ? ucb : entry.Size;
    }

    // MS-PST 2.2.2.8.3.2: XBLOCK (level 1) lists data blocks; XXBLOCK (level 2) lists XBLOCKs. Returns lcbTotal of this block, or -1 when the header is bad.
    private long WalkDataTree(DataListing listing, in BlockEntry block, ReadOnlySpan<byte> data)
    {
        long ib = (long)block.Block.Ib;
        if (!TryReadTreeHeader(block, data, expectedLevel: -1, out int level, out int cEnt, out uint lcbTotal))
        {
            return -1;
        }

        listing.RootLevel = level;
        if (level == 1)
        {
            Append(listing, block, ListXBlock(block, data, cEnt, lcbTotal));
            return lcbTotal;
        }

        int idSize = Layout.IdSize;
        byte[] child = ArrayPool<byte>.Shared.Rent(Layout.MaxBlockData);
        try
        {
            var listed = new HashSet<ulong>();

            // Children that add nothing to the stream. Listing one again would only say the same again.
            var empty = new HashSet<ulong>();
            for (int i = 0; i < cEnt; i++)
            {
                ulong raw = idSize == 8 ? BinaryPrimitives.ReadUInt64LittleEndian(data[(8 + (i * 8))..]) : BinaryPrimitives.ReadUInt32LittleEndian(data[(8 + (i * 4))..]);
                var bid = new Bid(raw);
                if (empty.Contains(raw))
                {
                    continue;
                }

                if (!Blocks.TryGet(bid, out BlockEntry entry))
                {
                    Report(NdbDefectKind.DataTreeChildMissing, ib, $"data tree child {bid} is not in the block B-tree");
                    empty.Add(raw);
                    continue;
                }

                if (!bid.IsInternal)
                {
                    Report(NdbDefectKind.DataTreeBadHeader, ib, $"XXBLOCK child {bid} is a data block, not an XBLOCK");
                    empty.Add(raw);
                    continue;
                }

                // An XBLOCK listed again, once the stream is as large as the file, holds only blocks to be left out.
                if (!listed.Add(entry.Block.Ib) && IsFull(listing, 0))
                {
                    listing.Repeats++;
                    continue;
                }

                XBlockListing? x = null;
                if (_xblocks.TryGet(bid, out XBlockListing known, out NdbDefect[] found))
                {
                    Replay(found);
                    x = ReferenceEquals(known, UnlistedXBlock) ? null : known;
                }
                else
                {
                    DefectCapture? outer = _capture;
                    var mine = new DefectCapture();
                    _capture = mine;
                    try
                    {
                        if (TryReadBlock(entry, child, out int len, out _)
                            && TryReadTreeHeader(entry, child.AsSpan(0, len), expectedLevel: 1, out _, out int n, out uint total))
                        {
                            x = ListXBlock(entry, child.AsSpan(0, len), n, total);
                        }

                        // A block that cannot be listed is remembered too, so that it is not read again for every tree that names it.
                        _xblocks.Add(bid, x ?? UnlistedXBlock, mine.ToArray(), x?.Leaves.Length ?? 0);
                    }
                    finally
                    {
                        _capture = outer;
                        outer?.Add(mine);
                    }
                }

                if (x is null || x.Leaves.Length == 0)
                {
                    empty.Add(raw);
                }

                if (x is not null && !Append(listing, entry, x))
                {
                    break;
                }
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(child);
        }

        return lcbTotal;
    }

    private static readonly XBlockListing UnlistedXBlock = new([], [], 0, 0);

    private bool TryReadTreeHeader(in BlockEntry block, ReadOnlySpan<byte> data, int expectedLevel, out int level, out int cEnt, out uint lcbTotal)
    {
        long ib = (long)block.Block.Ib;
        level = cEnt = 0;
        lcbTotal = 0;
        if (data.Length < 8 || data[0] != 0x01)
        {
            Report(NdbDefectKind.DataTreeBadHeader, ib, $"block {block.Bid} is internal but its btype is not 1 (XBLOCK/XXBLOCK)");
            return false;
        }

        level = data[1];
        cEnt = BinaryPrimitives.ReadUInt16LittleEndian(data[2..]);
        lcbTotal = BinaryPrimitives.ReadUInt32LittleEndian(data[4..]);
        if (level is not (1 or 2) || (expectedLevel >= 0 && level != expectedLevel))
        {
            Report(level > 2 || (expectedLevel >= 0 && level >= expectedLevel) ? NdbDefectKind.DataTreeTooDeep : NdbDefectKind.DataTreeBadHeader, ib, $"data tree block {block.Bid} has cLevel {level}");
            return false;
        }

        if (8L + ((long)cEnt * Layout.IdSize) > data.Length)
        {
            Report(NdbDefectKind.DataTreeBadHeader, ib, $"cEnt {cEnt} entries do not fit in the {data.Length}-byte block");
            return false;
        }

        return true;
    }

    private XBlockListing ListXBlock(in BlockEntry block, ReadOnlySpan<byte> data, int cEnt, uint lcbTotal)
    {
        long ib = (long)block.Block.Ib;
        int idSize = Layout.IdSize;
        var leaves = new List<BlockEntry>(cEnt);
        var sizes = new List<int>(cEnt);
        for (int i = 0; i < cEnt; i++)
        {
            ulong raw = idSize == 8 ? BinaryPrimitives.ReadUInt64LittleEndian(data[(8 + (i * 8))..]) : BinaryPrimitives.ReadUInt32LittleEndian(data[(8 + (i * 4))..]);
            var bid = new Bid(raw);
            if (!Blocks.TryGet(bid, out BlockEntry entry))
            {
                Report(NdbDefectKind.DataTreeChildMissing, ib, $"data tree child {bid} is not in the block B-tree");
            }
            else if (bid.IsInternal)
            {
                Report(NdbDefectKind.DataTreeTooDeep, ib, $"XBLOCK child {bid} is itself an internal block");
            }
            else
            {
                leaves.Add(entry);
                sizes.Add(LogicalSize(entry));
            }
        }

        return new XBlockListing([.. leaves], [.. sizes], cEnt, lcbTotal);
    }

    // Whether the stream is as large as a stream of this file can be without listing a block twice. A block takes at least 64 bytes of the file.
    private bool IsFull(DataListing listing, int size) =>
        listing.Leaves.Count >= (Length / 64) + 1
        || (listing.Length + size > Length && (Format != NdbFormat.Unicode4K || listing.Length + size > Math.Max(64L << 20, ContentBytes(32))));

    // Returns false when the tree is over the leaf limit.
    private bool Append(DataListing listing, in BlockEntry block, XBlockListing x)
    {
        int first = listing.Leaves.Count;
        HashSet<ulong> seen = listing.Seen ??= [];
        bool more = true;
        for (int i = 0; i < x.Leaves.Length; i++)
        {
            BlockEntry leaf = x.Leaves[i];
            if (!seen.Add(leaf.Block.Ib) && IsFull(listing, x.Sizes[i]))
            {
                listing.Repeats++;
                continue;
            }

            if (listing.Leaves.Count >= Options.MaxDataTreeLeaves)
            {
                Report(NdbDefectKind.DataTreeTooLarge, (long)block.Block.Ib, $"more than {Options.MaxDataTreeLeaves} data blocks; the rest is ignored");
                listing.OverLimit = true;
                more = false;
                break;
            }

            listing.Add(leaf, x.Sizes[i]);
        }

        listing.XBlocks.Add((block.Bid, first, listing.Leaves.Count - first, x.Entries));
        return more;
    }

    /// <summary>Opens a node's subnode tree from its subnode BID (SLBLOCK, or SIBLOCK over SLBLOCKs).</summary>
    /// <param name="sub">The BID from <see cref="NodeEntry.Sub"/> or <see cref="SubnodeEntry.Sub"/>. Null gives an empty tree.</param>
    /// <returns>The tree, or null when the root block is missing from the BBT or unreadable.</returns>
    public SubnodeTree? OpenSubnodes(Bid sub)
    {
        if (sub.IsNull)
        {
            return new SubnodeTree(sub);
        }

        if (_subnodeListings.TryGet(sub, out SubnodeTree known, out NdbDefect[] found))
        {
            Replay(found);
            return known;
        }

        var tree = new SubnodeTree(sub);
        if (!Blocks.TryGet(sub, out BlockEntry root))
        {
            Report(NdbDefectKind.BlockNotFound, 0, $"subnode block {sub} is not in the block B-tree");
            return null;
        }

        byte[] buf = ArrayPool<byte>.Shared.Rent(Layout.MaxBlockData);
        DefectCapture? outer = _capture;
        var mine = new DefectCapture();
        try
        {
            _capture = mine;
            if (!TryReadBlock(root, buf, out int len, out _))
            {
                return null;
            }

            WalkSubnodes(tree, root, buf.AsSpan(0, len), siblockAllowed: true);
            _subnodeListings.Add(sub, tree, mine.ToArray(), tree.Entries.Count);
            return tree;
        }
        finally
        {
            _capture = outer;
            ArrayPool<byte>.Shared.Return(buf);
        }
    }

    // MS-PST 2.2.2.8.3.3: SLBLOCK (btype 2, level 0) holds SLENTRYs; SIBLOCK (level 1) holds (nid, bid) pairs pointing at SLBLOCKs.
    private void WalkSubnodes(SubnodeTree tree, in BlockEntry block, ReadOnlySpan<byte> data, bool siblockAllowed)
    {
        long ib = (long)block.Block.Ib;
        bool wide = Layout.IdSize == 8;
        int header = wide ? 8 : 4;
        if (data.Length < header || data[0] != 0x02 || data[1] > 1 || (data[1] == 1 && !siblockAllowed))
        {
            Report(NdbDefectKind.SubnodeBadHeader, ib, $"block {block.Bid}: btype/cLevel {(data.Length >= 2 ? data[0] : -1)}/{(data.Length >= 2 ? data[1] : -1)} is not a subnode block here");
            return;
        }

        int level = data[1];
        int cEnt = BinaryPrimitives.ReadUInt16LittleEndian(data[2..]);
        int entrySize = level == 0 ? (wide ? 24 : 12) : (wide ? 16 : 8);
        if (header + ((long)cEnt * entrySize) > data.Length)
        {
            Report(NdbDefectKind.SubnodeBadHeader, ib, $"cEnt {cEnt} entries do not fit in the {data.Length}-byte block");
            return;
        }

        byte[]? child = null;
        HashSet<ulong>? listed = level == 0 ? null : [];
        try
        {
            for (int i = 0; i < cEnt; i++)
            {
                ReadOnlySpan<byte> e = data.Slice(header + (i * entrySize), entrySize);
                if (level == 0)
                {
                    if (tree.Entries.Count >= Options.MaxSubnodeEntries)
                    {
                        Report(NdbDefectKind.SubnodeTooLarge, ib, $"more than {Options.MaxSubnodeEntries} subnodes; the rest is ignored");
                        return;
                    }

                    tree.Add(wide
                        ? new SubnodeEntry(new Nid((uint)BinaryPrimitives.ReadUInt64LittleEndian(e)), new Bid(BinaryPrimitives.ReadUInt64LittleEndian(e[8..])), new Bid(BinaryPrimitives.ReadUInt64LittleEndian(e[16..])))
                        : new SubnodeEntry(new Nid(BinaryPrimitives.ReadUInt32LittleEndian(e)), new Bid(BinaryPrimitives.ReadUInt32LittleEndian(e[4..])), new Bid(BinaryPrimitives.ReadUInt32LittleEndian(e[8..]))));
                }
                else
                {
                    var bid = new Bid(wide ? BinaryPrimitives.ReadUInt64LittleEndian(e[8..]) : BinaryPrimitives.ReadUInt32LittleEndian(e[4..]));
                    if (!Blocks.TryGet(bid, out BlockEntry entry))
                    {
                        Report(NdbDefectKind.SubnodeChildMissing, ib, $"SIBLOCK child {bid} is not in the block B-tree");
                        continue;
                    }

                    // An SLBLOCK listed again adds no subnode, only the same entries once more.
                    if (!listed!.Add(entry.Block.Ib))
                    {
                        Report(NdbDefectKind.SubnodeTooLarge, ib, $"SIBLOCK child {bid} is listed again; it is read once");
                        continue;
                    }

                    child ??= ArrayPool<byte>.Shared.Rent(Layout.MaxBlockData);
                    if (TryReadBlock(entry, child, out int len, out _))
                    {
                        WalkSubnodes(tree, entry, child.AsSpan(0, len), siblockAllowed: false);
                    }
                }
            }
        }
        finally
        {
            if (child is not null)
            {
                ArrayPool<byte>.Shared.Return(child);
            }
        }
    }
}
