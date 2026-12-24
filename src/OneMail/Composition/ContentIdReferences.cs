using System;
using System.Collections.Generic;

namespace RecursiveAI.OneMail.Composition;

// Which of a message's content identifiers its HTML body refers to ("cid:" followed by the identifier, in any case).
// The body is read once for all identifiers together: searching it once for each of thousands of attachments costs the product
// of the two sizes.
internal static class ContentIdReferences
{
    public static HashSet<string> Find(string html, IEnumerable<string> ids) => Find(html, ids, out _);

    // steps counts the identifiers looked at, over all references.
    internal static HashSet<string> Find(string html, IEnumerable<string> ids, out long steps)
    {
        steps = 0;
        var found = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var sorted = new List<string>(new HashSet<string>(ids, StringComparer.OrdinalIgnoreCase));
        if (sorted.Count == 0)
        {
            return found;
        }

        sorted.Sort(StringComparer.OrdinalIgnoreCase);

        // shorter[i] is the longest other identifier that sorted[i] begins with. All identifiers beginning with one follow it directly.
        var shorter = new int[sorted.Count];
        int longest = 0;
        for (int i = 0; i < sorted.Count; i++)
        {
            int j = i - 1;
            while (j >= 0 && !sorted[i].StartsWith(sorted[j], StringComparison.OrdinalIgnoreCase))
            {
                j = shorter[j];
            }

            shorter[i] = j;
            longest = Math.Max(longest, sorted[i].Length);
        }

        for (int at = html.IndexOf("cid:", StringComparison.OrdinalIgnoreCase); at >= 0; at = html.IndexOf("cid:", at + 4, StringComparison.OrdinalIgnoreCase))
        {
            ReadOnlySpan<char> text = html.AsSpan(at + 4, Math.Min(longest, html.Length - at - 4));

            // The last identifier that sorts at or before the text. Every identifier the text begins with is that one or one it begins with.
            int lo = 0, hi = sorted.Count - 1, last = -1;
            while (lo <= hi)
            {
                int mid = (lo + hi) >>> 1;
                steps++;
                if (sorted[mid].AsSpan().CompareTo(text, StringComparison.OrdinalIgnoreCase) <= 0)
                {
                    last = mid;
                    lo = mid + 1;
                }
                else
                {
                    hi = mid - 1;
                }
            }

            while (last >= 0 && !text.StartsWith(sorted[last], StringComparison.OrdinalIgnoreCase))
            {
                steps++;
                last = shorter[last];
            }

            // Once one is known, so is every shorter one.
            while (last >= 0 && found.Add(sorted[last]))
            {
                steps++;
                last = shorter[last];
            }
        }

        return found;
    }
}
