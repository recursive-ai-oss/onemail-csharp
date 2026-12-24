using System.Buffers;
using System.Buffers.Binary;
using RecursiveAI.OneMail.Pst.Ndb;
using RecursiveAI.OneMail.Recovery;

namespace RecursiveAI.OneMail.Pst.Recovery;

/// <summary>
/// Walks the blocks a node is made of: its data tree (MS-PST 2.2.2.8.3.2, XBLOCK and XXBLOCK) and its subnode tree (2.2.2.8.3.3, SLBLOCK and
/// SIBLOCK), with every data block of both read and checked. Records where each block lies and which ones are not there.
/// </summary>
internal sealed class PstNodeWalker(NdbFile file, int maxBlocks, bool readLeaves = true, PstNodeWalker.Shared? shared = null)
{
    /// <summary>What walking an XBLOCK, XXBLOCK, SIBLOCK or SLBLOCK and all below it found; kept so that a tree many nodes use is walked once.</summary>
    internal sealed record Tree(IReadOnlyList<ByteRange> Ranges, IReadOnlyList<ByteRange> Lost, IReadOnlyList<Bid> Missing, IReadOnlyList<Bid> Damaged, bool Truncated,
        bool HasMissing, bool HasDamaged, bool Unlisted);

    private static readonly Tree NoTree = new([], [], [], [], false, false, false, false);

    /// <summary>
    /// What the walks of one enumeration have in common. Any number of nodes and trees may name one block, so a tree is walked once, a data block
    /// is read once, and the lists copied from walk to walk are limited together: the work follows the size of the file.
    /// </summary>
    internal sealed class Shared(long listed)
    {
        // Data blocks remembered before the cache is emptied.
        private const int LeafCapacity = 1 << 19;

        public Dictionary<(ulong, bool), Tree> Trees { get; } = [];

        private readonly Dictionary<ulong, (bool Ok, ByteRange Range)> _leaves = [];

        /// <summary>How many more entries may be copied into the lists of the walks.</summary>
        public long Listed { get; set; } = listed;

        public bool TryGetLeaf(Bid bid, out (bool Ok, ByteRange Range) leaf) => _leaves.TryGetValue(bid.Normalized.Value, out leaf);

        public void AddLeaf(Bid bid, bool ok, ByteRange range)
        {
            if (_leaves.Count >= LeafCapacity)
            {
                _leaves.Clear();
            }

            _leaves[bid.Normalized.Value] = (ok, range);
        }

        public bool TryTake(long entries)
        {
            if (entries > Listed)
            {
                return false;
            }

            Listed -= entries;
            return true;
        }
    }

    private readonly HashSet<ulong> _seen = [];
    private int _count;

    private const int MergeFrom = 1 << 16;
    private const long MaxAdded = 1 << 22;
    private int _mergeAt = MergeFrom;
    private long _added;

    /// <summary>Where the blocks that were read lie in the file.</summary>
    public List<ByteRange> Ranges { get; } = [];

    /// <summary>BIDs the node needs that are not in the index.</summary>
    public List<Bid> Missing { get; } = [];

    /// <summary>Where the blocks that failed a check lie.</summary>
    public List<ByteRange> Lost { get; } = [];

    /// <summary>BIDs whose block is in the index but failed a check when read.</summary>
    public List<Bid> Damaged { get; } = [];

    /// <summary>Every BID visited, found or not. A shared tree counts by its root and the blocks found wanting.</summary>
    public IReadOnlyCollection<ulong> Visited => _seen;

    /// <summary>True when the block was visited, found or not.</summary>
    public bool HasVisited(Bid bid) => _seen.Contains(bid.Normalized.Value);

    /// <summary>True when the walk stopped at the block limit.</summary>
    public bool Truncated { get; private set; }

    /// <summary>True when a block the node needs is not in the index, whether or not it is listed in <see cref="Missing"/>.</summary>
    public bool HasMissing { get; private set; }

    /// <summary>True when a block the node needs failed a check, whether or not it is listed in <see cref="Damaged"/>.</summary>
    public bool HasDamaged { get; private set; }

    /// <summary>True when the lists are not all of it, because the walks together had copied as much as they may.</summary>
    public bool Unlisted { get; private set; }

    public void Walk(NodeEntry node)
    {
        byte[] buf = ArrayPool<byte>.Shared.Rent(file.MaxBlockDataSize);
        try
        {
            Child(node.Data, sub: false, buf, 0);
            Child(node.Sub, sub: true, buf, 0);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buf);
        }
    }

    // An internal block is the root of a tree. With a shared table, the tree is walked the first time it is met and its result added after that.
    private void Child(Bid bid, bool sub, byte[] buf, int depth)
    {
        if (shared is null || !bid.IsInternal)
        {
            Descend(this, bid, sub, buf, depth);
            return;
        }

        if (!_seen.Add(bid.Normalized.Value))
        {
            return;
        }

        var key = (bid.Normalized.Value, sub);
        if (!shared.Trees.TryGetValue(key, out Tree? tree))
        {
            shared.Trees[key] = NoTree;   // a tree that contains itself adds nothing the second time round
            var walker = new PstNodeWalker(file, maxBlocks, readLeaves, shared);
            Descend(walker, bid, sub, buf, depth);
            shared.Trees[key] = tree = new Tree(RecoveryProvenance.Merge(walker.Ranges), RecoveryProvenance.Merge(walker.Lost), walker.Missing, walker.Damaged,
                walker.Truncated, walker.HasMissing, walker.HasDamaged, walker.Unlisted);
        }

        Truncated |= tree.Truncated;
        HasMissing |= tree.HasMissing;
        HasDamaged |= tree.HasDamaged;
        Unlisted |= tree.Unlisted;
        if (!shared.TryTake((long)tree.Ranges.Count + tree.Lost.Count + tree.Missing.Count + tree.Damaged.Count))
        {
            Unlisted = true;
            return;
        }

        Add(Ranges, tree.Ranges);
        Add(Lost, tree.Lost);
        foreach (Bid b in tree.Missing)
        {
            // The tree's own root was marked above, before it was known to be wanting.
            if (_seen.Add(b.Normalized.Value) || b.Normalized == bid.Normalized)
            {
                Missing.Add(b);
            }
        }

        foreach (Bid b in tree.Damaged)
        {
            // The tree's own root was marked above, before it was known to be wanting.
            if (_seen.Add(b.Normalized.Value) || b.Normalized == bid.Normalized)
            {
                Damaged.Add(b);
            }
        }
    }

    private static void Descend(PstNodeWalker walker, Bid bid, bool sub, byte[] buf, int depth)
    {
        if (sub)
        {
            walker.Sub(bid, buf, depth);
        }
        else
        {
            walker.Data(bid, buf, depth);
        }
    }

    // Trees built from the same blocks repeat their ranges, so a long list is merged as it grows, and a walk takes only so many.
    private void Add(List<ByteRange> into, IReadOnlyList<ByteRange> more)
    {
        if (_added > MaxAdded)
        {
            Truncated = true;
            return;
        }

        _added += more.Count;
        into.AddRange(more);
        if (into.Count > _mergeAt)
        {
            IReadOnlyList<ByteRange> merged = [.. RecoveryProvenance.Merge(into)];
            into.Clear();
            into.AddRange(merged);
            _mergeAt = Math.Max(MergeFrom, 2 * into.Count);
        }
    }

    // Returns the block's data length, or -1 when it is not usable.
    private int Visit(Bid bid, byte[] buf, out bool found)
    {
        found = false;
        if (bid.IsNull)
        {
            return -1;
        }

        if (!_seen.Add(bid.Normalized.Value))
        {
            return -1;
        }

        if (++_count > maxBlocks)
        {
            Truncated = true;
            return -1;
        }

        // Finding the blocks a node uses, without reading the data blocks themselves, is enough to know which blocks are accounted for.
        if (!readLeaves && !bid.IsInternal)
        {
            found = true;
            return -1;
        }

        if (!bid.IsInternal && shared is not null && shared.TryGetLeaf(bid, out (bool Ok, ByteRange Range) known))
        {
            Record(bid, known.Ok, known.Range);
            return -1;
        }

        if (!file.Blocks.TryGet(bid, out BlockEntry e))
        {
            HasMissing = true;
            Missing.Add(bid);
            return -1;
        }

        bool read = file.TryReadBlock(e, buf, out int len, out NdbCheck check);
        bool ok = read && check.TypeValid && check.SignatureValid && check.CrcValid && check.BidValid;
        var range = new ByteRange((long)e.Block.Ib, file.Layout.BlockTotal(e.Size));
        if (!bid.IsInternal)
        {
            shared?.AddLeaf(bid, ok, range);
        }

        Record(bid, ok, range);
        // A damaged tree block that can be read still names its children, so what is below it is checked and listed too.
        found = ok;
        return read ? len : -1;
    }

    private void Record(Bid bid, bool ok, ByteRange range)
    {
        if (!ok)
        {
            HasDamaged = true;
            Damaged.Add(bid);
            Lost.Add(range);
        }
        else if (shared is null || shared.TryTake(1))
        {
            Ranges.Add(range);
        }
        else
        {
            Unlisted = true;
        }
    }

    private void Data(Bid bid, byte[] buf, int depth)
    {
        int len = Visit(bid, buf, out _);
        if (len < 0 || !bid.IsInternal || depth > 2 || len < 8 || buf[0] != 0x01)
        {
            return;
        }

        int cEnt = BinaryPrimitives.ReadUInt16LittleEndian(buf.AsSpan(2));
        int idSize = file.Layout.IdSize;
        if (8L + ((long)cEnt * idSize) > len)
        {
            return;
        }

        // The children are read after this block's entries are copied out, since the walk reuses the buffer.
        var children = new Bid[cEnt];
        for (int i = 0; i < cEnt; i++)
        {
            children[i] = new Bid(idSize == 8 ? BinaryPrimitives.ReadUInt64LittleEndian(buf.AsSpan(8 + (i * 8))) : BinaryPrimitives.ReadUInt32LittleEndian(buf.AsSpan(8 + (i * 4))));
        }

        foreach (Bid c in children)
        {
            Child(c, sub: false, buf, depth + 1);
        }
    }

    private void Sub(Bid bid, byte[] buf, int depth)
    {
        int len = Visit(bid, buf, out _);
        bool wide = file.Layout.IdSize == 8;
        int header = wide ? 8 : 4;
        if (len < header || buf[0] != 0x02 || buf[1] > 1 || depth > 8)
        {
            return;
        }

        int level = buf[1];
        int cEnt = BinaryPrimitives.ReadUInt16LittleEndian(buf.AsSpan(2));
        int entrySize = level == 0 ? (wide ? 24 : 12) : (wide ? 16 : 8);
        if (header + ((long)cEnt * entrySize) > len)
        {
            return;
        }

        var data = new List<Bid>(cEnt);
        var sub = new List<Bid>(cEnt);
        for (int i = 0; i < cEnt; i++)
        {
            ReadOnlySpan<byte> e = buf.AsSpan(header + (i * entrySize), entrySize);
            if (level == 0)
            {
                data.Add(new Bid(wide ? BinaryPrimitives.ReadUInt64LittleEndian(e[8..]) : BinaryPrimitives.ReadUInt32LittleEndian(e[4..])));
                sub.Add(new Bid(wide ? BinaryPrimitives.ReadUInt64LittleEndian(e[16..]) : BinaryPrimitives.ReadUInt32LittleEndian(e[8..])));
            }
            else
            {
                sub.Add(new Bid(wide ? BinaryPrimitives.ReadUInt64LittleEndian(e[8..]) : BinaryPrimitives.ReadUInt32LittleEndian(e[4..])));
            }
        }

        foreach (Bid d in data)
        {
            Child(d, sub: false, buf, 0);
        }

        foreach (Bid s in sub)
        {
            Child(s, sub: true, buf, depth + 1);
        }
    }
}
