using System.Buffers.Binary;
using RecursiveAI.OneMail.Pst.Ndb;

namespace RecursiveAI.OneMail.Tests.Pst;

/// <summary>Targeted changes to a Unicode PST held in memory that keep every checksum valid (MS-PST 2.2.2), for damaged-store fixtures.</summary>
internal static class PstSurgery
{
    private const int Page = 512;

    public static T Read<T>(byte[] file, Func<NdbFile, T> read)
    {
        using var ms = new MemoryStream(file.ToArray());
        Assert.True(NdbFile.TryOpen(ms, true, out NdbFile? f, out _));
        using NdbFile opened = f!;
        return read(opened);
    }

    public static NodeEntry Node(byte[] file, Nid nid) => Read(file, f =>
    {
        Assert.True(f.Nodes.TryGet(nid, out NodeEntry n));
        return n;
    });

    public static BlockEntry Block(byte[] file, Bid bid) => Read(file, f =>
    {
        Assert.True(f.Blocks.TryGet(bid, out BlockEntry b), $"no block {bid}");
        return b;
    });

    // The data blocks behind a BID, in order, internal blocks included.
    public static List<Bid> Tree(byte[] file, Bid root)
    {
        var all = new List<Bid>();
        var next = new Stack<Bid>([root]);
        while (next.TryPop(out Bid bid))
        {
            if (bid.IsNull)
            {
                continue;
            }

            all.Add(bid);
            if (!bid.IsInternal)
            {
                continue;
            }

            BlockEntry e = Block(file, bid);
            byte[] d = file.AsSpan((int)e.Block.Ib, e.Size).ToArray();
            int count = BinaryPrimitives.ReadUInt16LittleEndian(d.AsSpan(2));
            for (int i = 0; i < count; i++)
            {
                if (d[0] == 1)
                {
                    next.Push(new Bid(BinaryPrimitives.ReadUInt64LittleEndian(d.AsSpan(8 + (i * 8)))));
                }
                else
                {
                    next.Push(new Bid(BinaryPrimitives.ReadUInt64LittleEndian(d.AsSpan(8 + (i * 24) + 8))));
                    next.Push(new Bid(BinaryPrimitives.ReadUInt64LittleEndian(d.AsSpan(8 + (i * 24) + 16))));
                }
            }
        }

        return all;
    }

    // Changes a block's bytes and reseals its trailer.
    public static void PatchBlock(byte[] file, Bid bid, Action<byte[], int> change)
    {
        BlockEntry e = Block(file, bid);
        int ib = (int)e.Block.Ib;
        byte[] data = file.AsSpan(ib, e.Size).ToArray();
        change(data, data.Length);
        data.CopyTo(file, ib);
        int total = (e.Size + 16 + 63) / 64 * 64;
        BinaryPrimitives.WriteUInt32LittleEndian(file.AsSpan(ib + total - 12), NdbChecksums.Crc32(data));
    }

    // Changes a block without resealing it: a failed checksum.
    public static void Damage(byte[] file, Bid bid) => file[(int)Block(file, bid).Block.Ib + (Block(file, bid).Size / 2)] ^= 0x5A;

    public static void Seal(byte[] file, long page) =>
        BinaryPrimitives.WriteUInt32LittleEndian(file.AsSpan((int)page + 500), NdbChecksums.Crc32(file.AsSpan((int)page, 496)));

    // The leaf page and entry offset of a key in one of the trees.
    private static (long Page, int Offset) Find(byte[] file, long page, ulong key, bool nbt)
    {
        int n = file[page + 488], stride = file[page + 490];
        for (int i = 0; i < n; i++)
        {
            int at = (int)page + (i * stride);
            if (file[page + 491] == 0)
            {
                ulong k = BinaryPrimitives.ReadUInt64LittleEndian(file.AsSpan(at));
                if ((nbt ? (uint)k : k & ~1UL) == key)
                {
                    return (page, at);
                }
            }
            else
            {
                (long p, int o) = Find(file, (long)BinaryPrimitives.ReadUInt64LittleEndian(file.AsSpan(at + 16)), key, nbt);
                if (o >= 0)
                {
                    return (p, o);
                }
            }
        }

        return (0, -1);
    }

    public static void PatchNode(byte[] file, Nid nid, Action<byte[], int> change)
    {
        long root = Read(file, f => (long)f.Header.Root.NodeBTree.Ib);
        (long page, int at) = Find(file, root, nid.Value, nbt: true);
        Assert.True(at >= 0);
        change(file, at);
        Seal(file, page);
    }

    public static void PatchBlockEntry(byte[] file, Bid bid, Action<byte[], int> change)
    {
        long root = Read(file, f => (long)f.Header.Root.BlockBTree.Ib);
        (long page, int at) = Find(file, root, bid.Value & ~1UL, nbt: false);
        Assert.True(at >= 0);
        change(file, at);
        Seal(file, page);
    }

    public static void SetRefs(byte[] file, Bid bid, ushort refs) =>
        PatchBlockEntry(file, bid, (f, at) => BinaryPrimitives.WriteUInt16LittleEndian(f.AsSpan(at + 18), refs));

    public static void SetNode(byte[] file, Nid nid, ulong? data = null, ulong? sub = null, uint? parent = null) => PatchNode(file, nid, (f, at) =>
    {
        if (data is { } d)
        {
            BinaryPrimitives.WriteUInt64LittleEndian(f.AsSpan(at + 8), d);
        }

        if (sub is { } s)
        {
            BinaryPrimitives.WriteUInt64LittleEndian(f.AsSpan(at + 16), s);
        }

        if (parent is { } p)
        {
            BinaryPrimitives.WriteUInt32LittleEndian(f.AsSpan(at + 24), p);
        }
    });

    // MS-PST 2.2.2.6: dwCRCPartial covers bytes 8..478 and dwCRCFull bytes 8..523.
    public static void PatchHeader(byte[] file, Action<byte[]> change)
    {
        change(file);
        BinaryPrimitives.WriteUInt32LittleEndian(file.AsSpan(4), NdbChecksums.Crc32(file.AsSpan(8, 471)));
        BinaryPrimitives.WriteUInt32LittleEndian(file.AsSpan(524), NdbChecksums.Crc32(file.AsSpan(8, 516)));
    }

    // Marks slots of the first allocation map used or free.
    public static void Mark(byte[] file, long ib, int length, bool used)
    {
        long k = (ib - 0x4400) / (3968 * 64);
        long map = 0x4400 + (k * 3968 * 64);
        for (long s = (ib - map) / 64, end = s + (length / 64); s < end; s++)
        {
            byte mask = (byte)(0x80 >> (int)(s & 7));
            file[map + (s >> 3)] = (byte)(used ? file[map + (s >> 3)] | mask : file[map + (s >> 3)] & ~mask);
        }

        Seal(file, map);
    }

    // The offset of a little-endian pair (a row index record, say) inside the blocks of a tree; the blocks must not be encoded.
    public static (Bid Block, int Offset) Locate(byte[] file, Bid tree, byte[] pattern)
    {
        foreach (Bid bid in Tree(file, tree))
        {
            BlockEntry e = Block(file, bid);
            int at = file.AsSpan((int)e.Block.Ib, e.Size).IndexOf(pattern);
            if (at >= 0)
            {
                return (bid, at);
            }
        }

        throw new InvalidOperationException("the pattern is not there");
    }

    public static byte[] Pair(uint a, uint b)
    {
        byte[] p = new byte[8];
        BinaryPrimitives.WriteUInt32LittleEndian(p, a);
        BinaryPrimitives.WriteUInt32LittleEndian(p.AsSpan(4), b);
        return p;
    }

    public static int Total(int cb) => (cb + 16 + 63) / 64 * 64;

    public static Span<byte> At(byte[] file, long offset) => file.AsSpan((int)offset, Page);
}
