using System.Buffers;
using System.Buffers.Binary;
using RecursiveAI.OneMail.Pst.Ndb;
using RecursiveAI.OneMail.Recovery;

namespace RecursiveAI.OneMail.Pst.Recovery;

/// <summary>
/// Walks the blocks a node is made of: its data tree (MS-PST 2.2.2.8.3.2, XBLOCK and XXBLOCK) and its subnode tree (2.2.2.8.3.3, SLBLOCK and
/// SIBLOCK), with every data block of both read and checked. Records where each block lies and which ones are not there.
/// </summary>
internal sealed class PstNodeWalker(NdbFile file, int maxBlocks, bool readLeaves = true, Dictionary<(ulong, bool), PstNodeWalker.Tree>? shared = null)
{
    /// <summary>What walking an XBLOCK, XXBLOCK, SIBLOCK or SLBLOCK and all below it found; kept so that a tree many nodes use is walked once.</summary>
    internal sealed record Tree(IReadOnlyList<ByteRange> Ranges, IReadOnlyList<ByteRange> Lost, IReadOnlyList<Bid> Missing, IReadOnlyList<Bid> Damaged, bool Truncated);

    private static readonly Tree NoTree = new([], [], [], [], false);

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
        if (!shared.TryGetValue(key, out Tree? tree))
        {
            shared[key] = NoTree;   // a tree that contains itself adds nothing the second time round
            var walker = new PstNodeWalker(file, maxBlocks, readLeaves, shared);
            Descend(walker, bid, sub, buf, depth);
            shared[key] = tree = new Tree(RecoveryProvenance.Merge(walker.Ranges), RecoveryProvenance.Merge(walker.Lost), walker.Missing, walker.Damaged, walker.Truncated);
        }

        Truncated |= tree.Truncated;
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

        if (!file.Blocks.TryGet(bid, out BlockEntry e))
        {
            Missing.Add(bid);
            return -1;
        }

        if (!file.TryReadBlock(e, buf, out int len, out NdbCheck check) || !(check.SignatureValid && check.CrcValid))
        {
            Damaged.Add(bid);
            Lost.Add(new ByteRange((long)e.Block.Ib, file.Layout.BlockTotal(e.Size)));
            return -1;
        }

        found = true;
        Ranges.Add(new ByteRange((long)e.Block.Ib, file.Layout.BlockTotal(e.Size)));
        return len;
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
