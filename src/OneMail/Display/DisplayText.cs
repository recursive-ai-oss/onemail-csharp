using System.Globalization;
using System.Text;

namespace RecursiveAI.OneMail.Display;

/// <summary>
/// Text from a message as OneMail writes it in its own parts of a view (header, attachment list, calendar card): without the characters
/// that reorder or hide what is around them. It changes what is shown, never what an item holds. The source file is also compiled into
/// the renderer package, so it uses nothing but the base library.
/// </summary>
/// <remarks>
/// Which characters draw nothing is the Default_Ignorable_Code_Point list of the Unicode Character Database 16.0
/// (DerivedCoreProperties.txt); which text is written right to left follows the blocks DerivedBidiClass.txt defaults to R or AL.
/// Isolation is UAX #9 §2.4 and §4.3 (HL3); the limit on stacked marks is after UTS #39 §5.4.
/// </remarks>
internal static class DisplayText
{
    /// <summary>First strong isolate.</summary>
    internal const char Fsi = '\u2068';

    /// <summary>Left-to-right isolate.</summary>
    internal const char Lri = '\u2066';

    /// <summary>Pop directional isolate.</summary>
    internal const char Pdi = '\u2069';

    private const int MaxMarks = 8;
    private const int Zwnj = 0x200C;
    private const int Zwj = 0x200D;

    /// <summary>
    /// <paramref name="s"/> without directional embeddings, overrides and isolates, and without characters that draw nothing except the
    /// joiners, variation selectors, emoji tags and direction marks that text in its place uses. Controls go; those that are white space
    /// become a space, and a run of white space other than plain spaces shows as its first one.
    /// </summary>
    /// <param name="s">The text; null gives an empty string.</param>
    /// <param name="marks">False for an address or a file name, which have no use for direction marks.</param>
    internal static string Clean(string? s, bool marks = true)
    {
        if (string.IsNullOrEmpty(s))
        {
            return string.Empty;
        }

        if (!s.AsSpan().ContainsAnyExceptInRange(' ', '~'))
        {
            return s;
        }

        marks = marks && HasRightToLeftLetter(s);
        StringBuilder sb = new(s.Length);
        int previous = 0; // the last code point written
        int stacked = 0;
        for (int i = 0; i < s.Length;)
        {
            Rune.DecodeFromUtf16(s.AsSpan(i), out Rune rune, out int used); // a lone surrogate comes out as U+FFFD
            int c = rune.Value;
            i += used;
            if (IsSpace(c))
            {
                c = c is '\t' or '\n' or '\v' or '\f' or '\r' or 0x85 or 0x2028 or 0x2029 ? ' ' : c;
                if (IsSpace(previous) && (c != ' ' || previous != ' '))
                {
                    continue;
                }
            }
            else if (c == 0x1F3F4 && FlagTags(s, i) is > 0 and int tags)
            {
                sb.Append("\U0001F3F4").Append(s, i, tags);
                i += tags;
                previous = 0x1F3F4;
                stacked = 0;
                continue;
            }
            else if (IsNeverShown(c))
            {
                continue;
            }
            else if (IsIgnorable(c))
            {
                if (!Keeps(c, previous, s, i, marks))
                {
                    continue;
                }
            }

            if (Rune.GetUnicodeCategory(new Rune(c)) is UnicodeCategory.NonSpacingMark or UnicodeCategory.EnclosingMark && !IsIgnorable(c))
            {
                if (++stacked > MaxMarks)
                {
                    continue;
                }
            }
            else if (!IsIgnorable(c))
            {
                stacked = 0;
            }

            AppendRune(sb, c);
            previous = c;
        }

        return sb.ToString();
    }

    /// <summary>A name or any other field: cleaned, and isolated when it holds right-to-left text so that it cannot reorder its neighbours.</summary>
    internal static string Field(string? s) => Isolate(Clean(s));

    /// <summary>Cleaned text inside a first-strong isolate if it holds right-to-left characters, else as it is.</summary>
    internal static string Isolate(string cleaned) => HasRightToLeft(cleaned) ? Fsi + cleaned + Pdi : cleaned;

    /// <summary>
    /// An address or a file name. With right-to-left characters in it, each part between dots and at signs is isolated inside a
    /// left-to-right whole, so the parts stay in the order they are written and the domain or extension stays at the end.
    /// </summary>
    internal static string Segmented(string cleaned)
    {
        if (!HasRightToLeft(cleaned))
        {
            return cleaned;
        }

        StringBuilder sb = new();
        sb.Append(Lri).Append(Fsi);
        foreach (char c in cleaned)
        {
            if (c is '.' or '@')
            {
                sb.Append(Pdi).Append(c).Append(Fsi);
            }
            else
            {
                sb.Append(c);
            }
        }

        return sb.Append(Pdi).Append(Pdi).ToString();
    }

    private static bool HasRightToLeft(string s)
    {
        foreach (Rune r in s.EnumerateRunes())
        {
            if (IsRightToLeftBlock(r.Value) || r.Value == 0x200F)
            {
                return true;
            }
        }

        return false;
    }

    private static bool HasRightToLeftLetter(string s)
    {
        foreach (Rune r in s.EnumerateRunes())
        {
            if (IsRightToLeftBlock(r.Value) && Rune.IsLetter(r))
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsRightToLeftBlock(int c) =>
        c is >= 0x0590 and <= 0x08FF or >= 0xFB1D and <= 0xFDCF or >= 0xFDF0 and <= 0xFDFF or >= 0xFE70 and <= 0xFEFE
            or >= 0x10800 and <= 0x10FFF or >= 0x1E800 and <= 0x1EFFF;

    private static bool IsSpace(int c) => c != 0 && c <= 0xFFFF && char.IsWhiteSpace((char)c);

    // Controls, directional formatting, deprecated format characters, interlinear annotation anchors and non-characters.
    private static bool IsNeverShown(int c) =>
        c is < ' ' or >= 0x7F and <= 0x9F or >= 0x202A and <= 0x202E or >= 0x2066 and <= 0x206F or >= 0xFFF0 and <= 0xFFFB
            or >= 0xFDD0 and <= 0xFDEF
        || (c & 0xFFFE) == 0xFFFE;

    // DerivedCoreProperties.txt, Default_Ignorable_Code_Point.
    private static bool IsIgnorable(int c) =>
        c is 0x00AD or 0x034F or 0x061C or 0x115F or 0x1160 or 0x17B4 or 0x17B5 or >= 0x180B and <= 0x180F or >= 0x200B and <= 0x200F
            or >= 0x202A and <= 0x202E or >= 0x2060 and <= 0x206F or 0x3164 or >= 0xFE00 and <= 0xFE0F or 0xFEFF or 0xFFA0
            or >= 0xFFF0 and <= 0xFFF8 or >= 0x1BCA0 and <= 0x1BCA3 or >= 0x1D173 and <= 0x1D17A or >= 0xE0000 and <= 0xE0FFF;

    // Whether an ignorable character stands where it changes how its neighbours are drawn.
    private static bool Keeps(int c, int previous, string s, int next, bool marks)
    {
        int following = 0;
        if (next < s.Length && Rune.DecodeFromUtf16(s.AsSpan(next), out Rune r, out _) == System.Buffers.OperationStatus.Done)
        {
            following = r.Value;
        }

        return c switch
        {
            Zwj or Zwnj => previous is not (Zwj or Zwnj or 0)
                && (UsesJoiners(previous) || UsesJoiners(following)
                    || (c == Zwj && (IsPictograph(previous) || previous is 0xFE0F or >= 0x1F3FB and <= 0x1F3FF) && IsPictograph(following))),
            0x200E or 0x200F or 0x061C => marks && previous is not (0x200E or 0x200F or 0x061C),
            0x034F => IsMark(previous) && IsMark(following),
            0xFE0E or 0xFE0F => IsPictograph(previous) || (previous is '#' or '*' or >= '0' and <= '9' && following == 0x20E3) || TakesSelector(previous),
            >= 0xFE00 and <= 0xFE0D => TakesSelector(previous),
            >= 0xE0100 and <= 0xE01EF => previous is >= 0x3400 and <= 0x9FFF or >= 0xF900 and <= 0xFAFF or >= 0x20000 and <= 0x3FFFF,
            >= 0x180B and <= 0x180F => previous is >= 0x1820 and <= 0x18AF,
            _ => false,
        };
    }

    // Scripts whose spelling uses ZWJ and ZWNJ: the cursive right-to-left ones, those of India and South-East Asia, Mongolian.
    private static bool UsesJoiners(int c) =>
        c is >= 0x0600 and <= 0x08FF or >= 0x0900 and <= 0x0DFF or >= 0x1000 and <= 0x109F or >= 0x1780 and <= 0x18AF
            or >= 0x1900 and <= 0x1C7F or >= 0xA800 and <= 0xABFF or >= 0xFB50 and <= 0xFDFF or >= 0xFE70 and <= 0xFEFC
            or >= 0x10A00 and <= 0x10FFF or >= 0x11000 and <= 0x11FFF or >= 0x1E900 and <= 0x1E95F;

    // Where emoji live; wider than the Extended_Pictographic property, which costs nothing here.
    private static bool IsPictograph(int c) =>
        c is 0xA9 or 0xAE or 0x203C or 0x2049 or 0x2122 or 0x2139 or >= 0x2194 and <= 0x21AA or >= 0x2300 and <= 0x23FF or 0x24C2
            or >= 0x25A0 and <= 0x27BF or >= 0x2934 and <= 0x2935 or >= 0x2B00 and <= 0x2BFF or 0x3030 or 0x303D or 0x3297 or 0x3299
            or >= 0x1F000 and <= 0x1FAFF;

    // Bases of standardised variation sequences: symbols, ideographs, Myanmar, Phags-pa and the like, never a Latin, Greek or Cyrillic letter.
    private static bool TakesSelector(int c) =>
        (c is >= 0x1000 and <= 0x109F or >= 0x2200 and <= 0x2BFF or >= 0x3000 and <= 0x9FFF or >= 0xA840 and <= 0xA87F or >= 0xF900 and <= 0xFAFF
            or >= 0x10000 and <= 0x3FFFF) && !IsSpace(c);

    private static bool IsMark(int c) => c != 0 && Rune.GetUnicodeCategory(new Rune(c)) == UnicodeCategory.NonSpacingMark;

    // UTS #51, emoji tag sequences: U+1F3F4, two to seven tag letters or digits, U+E007F. Returns the length of what follows the flag.
    private static int FlagTags(string s, int start)
    {
        int count = 0;
        for (int i = start; i + 1 < s.Length && char.IsSurrogatePair(s[i], s[i + 1]); i += 2)
        {
            int c = char.ConvertToUtf32(s[i], s[i + 1]);
            if (c == 0xE007F)
            {
                return count >= 2 ? i + 2 - start : 0;
            }

            if (c is not (>= 0xE0030 and <= 0xE0039 or >= 0xE0061 and <= 0xE007A) || ++count > 7)
            {
                break;
            }
        }

        return 0;
    }

    private static void AppendRune(StringBuilder sb, int c)
    {
        if (c <= 0xFFFF)
        {
            sb.Append((char)c);
        }
        else
        {
            Span<char> pair = stackalloc char[2];
            new Rune(c).EncodeToUtf16(pair);
            sb.Append(pair);
        }
    }
}
