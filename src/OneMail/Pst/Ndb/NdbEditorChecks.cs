using System;
using System.Buffers.Binary;
using System.Collections.Generic;

namespace RecursiveAI.OneMail.Pst.Ndb;

// What has to hold before blocks of an existing file may be written over or freed.
public sealed partial class NdbEditor
{
    private const int MaxBlockTotal = 8192;     // MS-PST 2.2.2.8: a block, trailer and padding included, is at most 8 KiB

    // One bit per 64-byte slot of the file, set as the map pages, B-tree pages and blocks claim their places. Two claims on one slot mean that freeing (and so
    // zeroing) one of them would destroy part of the other.
    private sealed class Claims(long limit)
    {
        private readonly ulong[] _bits = new ulong[(limit / EditorMaps.Slot / 64) + 1];

        public bool TryClaim(long ib, long length)
        {
            bool free = true;
            for (long s = ib / EditorMaps.Slot, end = (ib + length + EditorMaps.Slot - 1) / EditorMaps.Slot; s < end && (s >> 6) < _bits.Length; s++)
            {
                ulong mask = 1UL << (int)(s & 63);
                free &= (_bits[s >> 6] & mask) == 0;
                _bits[s >> 6] |= mask;
            }

            return free;
        }
    }

    // MS-PST 2.2.2.8.3: XBLOCK/XXBLOCK (btype 1) list data or XBLOCK BIDs; 2.2.2.8.3.3: SLBLOCK (btype 2, level 0) lists SLENTRYs and SIBLOCK (level 1) SIENTRYs.
    private static void ForEachChild(ReadOnlySpan<byte> data, Action<ulong> child)
    {
        if (data.Length < 8)
        {
            return;
        }

        int count = BinaryPrimitives.ReadUInt16LittleEndian(data[2..]);
        if (data[0] == 1)
        {
            for (int i = 0; i < count && 8 + (i * 8) + 8 <= data.Length; i++)
            {
                child(BinaryPrimitives.ReadUInt64LittleEndian(data[(8 + (i * 8))..]));
            }
        }
        else if (data[0] == 2 && data[1] == 0)
        {
            for (int i = 0; i < count && 8 + (i * 24) + 24 <= data.Length; i++)
            {
                child(BinaryPrimitives.ReadUInt64LittleEndian(data[(8 + (i * 24) + 8)..]));
                child(BinaryPrimitives.ReadUInt64LittleEndian(data[(8 + (i * 24) + 16)..]));
            }
        }
        else if (data[0] == 2)
        {
            for (int i = 0; i < count && 8 + (i * 16) + 16 <= data.Length; i++)
            {
                child(BinaryPrimitives.ReadUInt64LittleEndian(data[(8 + (i * 16) + 8)..]));
            }
        }
    }

    // Counts who names each block: the node tree and every XBLOCK, XXBLOCK, SLBLOCK and SIBLOCK. A cRef below that count would free a block while something
    // still uses it. Returns a description when a count is too low (fatal when no count the entry can hold would do).
    private string? CheckReferences(out ulong maxReferenced, out bool fatal)
    {
        var entries = new List<(ulong Key, ulong Ib, ushort Size, ushort Refs)>();
        _bbt.ForEach((key, e) => entries.Add((key, BinaryPrimitives.ReadUInt64LittleEndian(e[8..]), BinaryPrimitives.ReadUInt16LittleEndian(e[16..]),
            BinaryPrimitives.ReadUInt16LittleEndian(e[18..]))));
        entries.Sort(static (a, b) => a.Key.CompareTo(b.Key));
        ulong[] keys = new ulong[entries.Count];
        for (int i = 0; i < keys.Length; i++)
        {
            keys[i] = entries[i].Key;
        }

        int[] found = new int[keys.Length];
        ulong max = 0;
        void Count(ulong bid)
        {
            if (bid == 0 || bid > 1UL << 60)
            {
                return;   // no new block can ever be given a BID that large
            }

            // A name that no block answers to must not be handed to a new block either: what still names it would then free that block.
            max = Math.Max(max, bid);
            int at = Array.BinarySearch(keys, bid & ~1UL);
            if (at >= 0)
            {
                found[at]++;
            }
        }

        _nbt.ForEach((_, e) =>
        {
            Count(BinaryPrimitives.ReadUInt64LittleEndian(e[8..]));
            Count(BinaryPrimitives.ReadUInt64LittleEndian(e[16..]));
        });
        byte[] data = new byte[MaxBlockTotal];
        foreach ((ulong key, ulong ib, ushort size, _) in entries)
        {
            if ((key & 2) != 0 && size <= data.Length && _io.Read((long)ib, data.AsSpan(0, size)) == size)
            {
                ForEachChild(data.AsSpan(0, size), Count);
            }
        }

        maxReferenced = max;
        fatal = false;
        string? low = null;
        _corrections.Clear();
        for (int i = 0; i < keys.Length; i++)
        {
            if (found[i] < entries[i].Refs)
            {
                continue;
            }

            low ??= $"block 0x{keys[i]:x} is named {found[i]} times and its reference count allows {Math.Max(0, entries[i].Refs - 1)}";
            if (found[i] >= ushort.MaxValue)
            {
                fatal = true;
            }
            else
            {
                _corrections.Add((keys[i], (ushort)(found[i] + 1)));
            }
        }

        return low;
    }

    // Raises the reference counts that were too low. The new pages wait, like any change, for a commit; a session that changes nothing writes nothing.
    private void CorrectReferences()
    {
        if (_corrections.Count == 0)
        {
            return;
        }

        bool changed = _changed;
        Span<byte> e = stackalloc byte[24];
        foreach ((ulong key, ushort refs) in _corrections)
        {
            if (_bbt.TryGet(key, e))
            {
                BinaryPrimitives.WriteUInt16LittleEndian(e[18..], refs);
                _bbt.Upsert(key, e);
            }
        }

        _changed = changed;
    }

    /// <summary>
    /// Reads every block under a node, subnodes included, as committed or written since, and checks it against its trailer (MS-PST 2.2.2.8.1). Returns what is
    /// wrong with the first block that is missing or damaged, or null.
    /// </summary>
    internal string? CheckNodeBlocks(Bid data, Bid sub)
    {
        var seen = new HashSet<ulong>();
        var next = new Stack<ulong>();
        next.Push(data.Value);
        next.Push(sub.Value);
        byte[] buf = new byte[MaxBlockTotal];
        while (next.TryPop(out ulong bid))
        {
            if (bid == 0 || !seen.Add(bid & ~1UL))
            {
                continue;
            }

            if (!TryGetBlock(new Bid(bid), out BlockEntry entry))
            {
                return $"block 0x{bid:x} is not in the block B-tree";
            }

            int total = EditorMaps.BlockTotal(entry.Size);
            if (total > buf.Length || _io.Read((long)entry.Block.Ib, buf.AsSpan(0, total)) != total || !IsIntact(buf.AsSpan(0, total), entry.Size, bid))
            {
                return $"block 0x{bid:x} at 0x{entry.Block.Ib:x} is damaged";
            }

            if ((bid & 2) != 0)
            {
                ForEachChild(buf.AsSpan(0, entry.Size), next.Push);
            }
        }

        return null;
    }

    // cb, wSig, dwCRC, bid at the end of the block; the CRC covers the cb bytes as stored.
    private static bool IsIntact(ReadOnlySpan<byte> block, int size, ulong bid)
    {
        ReadOnlySpan<byte> t = block[^16..];
        return BinaryPrimitives.ReadUInt16LittleEndian(t) == size && (BinaryPrimitives.ReadUInt64LittleEndian(t[8..]) & ~1UL) == (bid & ~1UL)
            && BinaryPrimitives.ReadUInt32LittleEndian(t[4..]) == NdbChecksums.Crc32(block[..size]);
    }
}
