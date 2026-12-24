using System.Globalization;
using System.Text;

namespace RecursiveAI.OneMail.Display;

/// <summary>Date and text helpers for the card. Dates use the invariant culture and a fixed English layout, so output never depends on the machine.</summary>
internal static class CalendarCardFormat
{
    internal static string Date(DateTime d) =>
        d.Day.ToString(CultureInfo.InvariantCulture) + " " + CalendarCardStrings.ShortMonths[d.Month] + " " + d.Year.ToString("0000", CultureInfo.InvariantCulture);

    internal static string LongDate(DateTime d) => CalendarCardStrings.ShortDays[(int)d.DayOfWeek] + ", " + Date(d);

    internal static string Time(DateTime d) => d.Hour.ToString("00", CultureInfo.InvariantCulture) + ":" + d.Minute.ToString("00", CultureInfo.InvariantCulture);

    internal static string Offset(TimeSpan o)
    {
        bool neg = o < TimeSpan.Zero;
        TimeSpan a = o.Duration();
        return "UTC" + (neg ? "-" : "+") + a.Hours.ToString("00", CultureInfo.InvariantCulture) + ":" + a.Minutes.ToString("00", CultureInfo.InvariantCulture);
    }

    // A domain name is at most 253 characters (RFC 1035 §2.3.4); a longer "domain" shows its end.
    private const int MaxDomain = 255;
    private const int MaxExtension = 32;

    /// <summary>
    /// Makes text safe to show (<see cref="DisplayText.Clean"/>), runs of white space collapsed to one space, and the result cut at
    /// <paramref name="max"/> characters without splitting a surrogate pair.
    /// </summary>
    internal static string Clean(string? s, int max, out bool truncated)
    {
        string text = OneLine(DisplayText.Clean(s));
        truncated = text.Length > max;
        return truncated ? text[..Boundary(text, max)].TrimEnd() + CalendarCardStrings.Ellipsis : text;
    }

    /// <summary>An address: over <paramref name="max"/> characters the local part is cut and the whole domain stays.</summary>
    internal static string CleanAddress(string? s, int max, out bool truncated)
    {
        string text = OneLine(DisplayText.Clean(s, marks: false));
        truncated = text.Length > max;
        if (!truncated)
        {
            return text;
        }

        int at = text.LastIndexOf('@');
        if (at < 0)
        {
            return Middle(text, max);
        }

        int domain = text.Length - at;
        return domain > MaxDomain
            ? CalendarCardStrings.Ellipsis + text[^(MaxDomain - (char.IsLowSurrogate(text[^MaxDomain]) ? 1 : 0))..]
            : text[..Boundary(text, Math.Min(at, Math.Max(16, max - domain)))] + CalendarCardStrings.Ellipsis + text[at..];
    }

    /// <summary>A file name or URL: over <paramref name="max"/> characters the middle is cut, so the start and the extension stay.</summary>
    internal static string CleanFileName(string? s, int max, out bool truncated)
    {
        string text = OneLine(DisplayText.Clean(s, marks: false));
        truncated = text.Length > max;
        return truncated ? Middle(text, max) : text;
    }

    private static string Middle(string text, int max)
    {
        int tail = Math.Min(MaxExtension, Math.Max(8, max / 2));
        tail = Math.Min(tail, text.Length);
        if (char.IsLowSurrogate(text[^tail]))
        {
            tail--;
        }

        int head = Boundary(text, Math.Clamp(max - tail, 0, text.Length - tail));
        return text[..head] + CalendarCardStrings.Ellipsis + text[^tail..];
    }

    private static int Boundary(string s, int length)
    {
        length = Math.Clamp(length, 0, s.Length);
        return length > 0 && char.IsHighSurrogate(s[length - 1]) ? length - 1 : length;
    }

    private static string OneLine(string s)
    {
        StringBuilder sb = new(s.Length);
        bool space = false;
        foreach (char c in s)
        {
            if (c == ' ')
            {
                space = sb.Length > 0;
                continue;
            }

            if (space)
            {
                sb.Append(' ');
                space = false;
            }

            sb.Append(c);
        }

        return sb.ToString();
    }

    /// <summary>Like <see cref="Clean"/> but keeps line breaks, for the description: at most <paramref name="maxLines"/> lines, <paramref name="max"/> characters in all.</summary>
    internal static string CleanMultiline(string? s, int max, int maxLines, out bool truncated)
    {
        truncated = false;
        if (string.IsNullOrEmpty(s))
        {
            return string.Empty;
        }

        StringBuilder sb = new();
        int lines = 0;
        int budget = max;
        foreach (string raw in s.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n').Split('\n'))
        {
            if (budget <= 0 || lines >= maxLines)
            {
                if (raw.Trim().Length > 0)
                {
                    truncated = true;
                    break;
                }

                continue;
            }

            string line = Clean(raw, budget, out bool cut);
            if (line.Length == 0 && sb.Length == 0)
            {
                continue;
            }

            if (sb.Length > 0)
            {
                sb.Append('\n');
            }

            sb.Append(line);
            lines++;
            budget -= line.Length + 1;
            if (cut)
            {
                truncated = true;
                break;
            }
        }

        string result = sb.ToString().TrimEnd('\n');
        return truncated && !result.EndsWith(CalendarCardStrings.Ellipsis, StringComparison.Ordinal) ? result + CalendarCardStrings.Ellipsis : result;
    }
}
