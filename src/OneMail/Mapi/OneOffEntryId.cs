using System.Buffers.Binary;
using System.Text;

namespace RecursiveAI.OneMail.Mapi;

/// <summary>
/// One-off EntryIDs and entry lists (MS-OXCDATA 2.2.5.1 and 2.3.2/2.3.3): how an address that is in no address book is held,
/// in distribution list members, PidTagReplyRecipientEntries and the sender entry IDs made from TNEF.
/// </summary>
internal static class OneOffEntryId
{
    // MS-OXCDATA 2.2.5.1 draws the two bytes after the version with the most significant bit first, so its masks apply to the
    // pair read big-endian: UTF-16 strings that are sent as MIME are the bytes 01 80, as the example in MS-OXOCNTC section 4 prints them.
    public const ushort UnicodeStrings = 0x0080; // U
    public const ushort SendAsMime = 0x0100; // M
    public const ushort NoAddressLookup = 0x0010; // L: the server cannot look the address up

    // OneMail up to 1.0.1 wrote M, U and L with the two bytes exchanged (90 01). Both 0x8000 and 0x0001 of that value are
    // reserved bits that must be zero, so no writer that follows the specification produces it.
    private const ushort SwappedFlags = 0x9001;

    private const int HeaderLength = 24;

    private static ReadOnlySpan<byte> ProviderUid => [0x81, 0x2B, 0x1F, 0xA4, 0xBE, 0xA3, 0x10, 0x19, 0x9D, 0x6E, 0x00, 0xDD, 0x01, 0x0F, 0x54, 0x02];

    /// <summary>True when the bytes start like a one-off EntryID (its flags and provider UID).</summary>
    public static bool IsOneOff(ReadOnlySpan<byte> id) => id.Length >= HeaderLength && id.Slice(4, 16).SequenceEqual(ProviderUid);

    /// <summary>Builds a one-off EntryID with UTF-16 strings. <paramref name="flags"/> are the MS-OXCDATA option flags besides U.</summary>
    public static byte[] Build(string displayName, string addressType, string address, ushort flags = SendAsMime | NoAddressLookup)
    {
        using var ms = new MemoryStream();
        ms.Write(new byte[4]);
        ms.Write(ProviderUid);
        ms.Write(new byte[2]); // version 0
        ms.WriteByte((byte)((flags | UnicodeStrings) >> 8));
        ms.WriteByte((byte)(flags | UnicodeStrings));
        foreach (string s in new[] { displayName, addressType, address })
        {
            ms.Write(Encoding.Unicode.GetBytes(s));
            ms.WriteByte(0);
            ms.WriteByte(0);
        }

        return ms.ToArray();
    }

    /// <summary>Reads a one-off EntryID. Returns false for any other kind of EntryID or a damaged one.</summary>
    public static bool TryParse(ReadOnlySpan<byte> id, out string displayName, out string addressType, out string address) =>
        TryParse(id, out displayName, out addressType, out address, out _);

    /// <summary>
    /// Reads a one-off EntryID. <paramref name="swappedFlags"/> is true when the flag bytes are in the reverse order OneMail up to
    /// 1.0.1 wrote and the strings were read as UTF-16 because of it.
    /// </summary>
    public static bool TryParse(ReadOnlySpan<byte> id, out string displayName, out string addressType, out string address, out bool swappedFlags)
    {
        displayName = addressType = address = string.Empty;
        swappedFlags = false;
        if (!IsOneOff(id))
        {
            return false;
        }

        ushort flags = BinaryPrimitives.ReadUInt16BigEndian(id[22..]);
        ReadOnlySpan<byte> strings = id[HeaderLength..];

        // The legacy form is taken only when three UTF-16 strings fill the EntryID exactly, as that writer laid them out;
        // anything else is read the way the specification reads its flags.
        if (flags == SwappedFlags && TryReadStrings(strings, true, out displayName, out addressType, out address, out int left) && left == 0)
        {
            swappedFlags = true;
            return true;
        }

        return TryReadStrings(strings, (flags & UnicodeStrings) != 0, out displayName, out addressType, out address, out _);
    }

    /// <summary>A copy of a one-off EntryID in the reverse flag order with the flags put right; null when it needs no change.</summary>
    public static byte[]? RepairSwappedFlags(ReadOnlySpan<byte> id)
    {
        if (!TryParse(id, out _, out _, out _, out bool swapped) || !swapped)
        {
            return null;
        }

        byte[] copy = id.ToArray();
        (copy[22], copy[23]) = (copy[23], copy[22]);
        return copy;
    }

    private static bool TryReadStrings(ReadOnlySpan<byte> rest, bool unicode, out string displayName, out string addressType, out string address, out int left)
    {
        displayName = addressType = address = string.Empty;
        left = 0;
        string?[] parts = new string?[3];
        for (int i = 0; i < 3; i++)
        {
            int len = -1;
            if (unicode)
            {
                for (int j = 0; j + 1 < rest.Length; j += 2)
                {
                    if (rest[j] == 0 && rest[j + 1] == 0)
                    {
                        len = j;
                        break;
                    }
                }
            }
            else
            {
                len = rest.IndexOf((byte)0);
            }

            if (len < 0)
            {
                return false;
            }

            parts[i] = unicode ? Encoding.Unicode.GetString(rest[..len]) : Encoding.Latin1.GetString(rest[..len]);
            rest = rest[(len + (unicode ? 2 : 1))..];
        }

        displayName = parts[0]!;
        addressType = parts[1]!;
        address = parts[2]!;
        left = rest.Length;
        return true;
    }

    /// <summary>Builds a FlatEntryList: a count, the byte size of the entries, then each entry as its size, its bytes and padding to 4 bytes.</summary>
    public static byte[] BuildList(IReadOnlyList<byte[]> entries)
    {
        using var body = new MemoryStream();
        Span<byte> w = stackalloc byte[4];
        foreach (byte[] e in entries)
        {
            BinaryPrimitives.WriteInt32LittleEndian(w, e.Length);
            body.Write(w);
            body.Write(e);
            for (int pad = (4 - (e.Length & 3)) & 3; pad > 0; pad--)
            {
                body.WriteByte(0);
            }
        }

        using var ms = new MemoryStream();
        BinaryPrimitives.WriteInt32LittleEndian(w, entries.Count);
        ms.Write(w);
        BinaryPrimitives.WriteInt32LittleEndian(w, (int)body.Length);
        ms.Write(w);
        body.WriteTo(ms);
        return ms.ToArray();
    }

    /// <summary>Reads a FlatEntryList leniently: stops at the first entry that does not fit.</summary>
    public static List<byte[]> ParseList(ReadOnlySpan<byte> list)
    {
        var result = new List<byte[]>();
        if (list.Length < 8)
        {
            return result;
        }

        uint count = BinaryPrimitives.ReadUInt32LittleEndian(list);
        int pos = 8;
        for (uint i = 0; i < count && pos + 4 <= list.Length; i++)
        {
            int size = BinaryPrimitives.ReadInt32LittleEndian(list[pos..]);
            pos += 4;
            if (size < 0 || size > list.Length - pos)
            {
                break;
            }

            result.Add(list.Slice(pos, size).ToArray());
            pos += (size + 3) & ~3;
        }

        return result;
    }
}
