using System.Text;

namespace RecursiveAI.OneMail.Rtf;

/// <summary>
/// Which HYPERLINK field targets become links. The target comes from whoever wrote the document, and the HTML may be shown without a
/// sanitiser, so only a list of schemes that cannot run script is kept, and no reference that names a host without a scheme. The namespace stands alone, so this is its own copy of the
/// clean-up the display sanitiser does; the tests keep the two in agreement.
/// </summary>
internal static class RtfLinkRule
{
    /// <summary>
    /// The target as it is to be written, or null when it must not be a link. It is read as a browser's URL parser reads it (WHATWG URL):
    /// C0 controls and spaces are stripped from both ends and tab, LF and CR removed everywhere. The result is what gets written, so
    /// what was checked is what a browser sees.
    /// </summary>
    public static string? Accept(string target)
    {
        int start = 0;
        int end = target.Length;
        while (start < end && target[start] <= ' ')
        {
            start++;
        }

        while (end > start && target[end - 1] <= ' ')
        {
            end--;
        }

        var sb = new StringBuilder(end - start);
        for (int i = start; i < end; i++)
        {
            char c = target[i];
            if (c is '\t' or '\n' or '\r')
            {
                continue;
            }

            // Other controls have no place in an address, and the HTML writer would leave some out, changing what was checked.
            if (c < 0x20 || c is '\u007F' or '\u0085' or '\u2028' or '\u2029' or '\uFFFE' or '\uFFFF')
            {
                return null;
            }

            sb.Append(c);
        }

        if (sb.Length == 0)
        {
            return null;
        }

        string url = sb.ToString();

        // Two slashes of either kind first name another host: a browser reads them that way, and from a local page Windows opens a share.
        if (url.Length >= 2 && url[0] is '/' or '\\' && url[1] is '/' or '\\')
        {
            return null;
        }

        int delimiter = url.AsSpan().IndexOfAny(":/\\?#");

        // No colon before the first delimiter: a relative or fragment reference, which has no scheme of its own.
        if (delimiter < 0 || url[delimiter] != ':')
        {
            return url;
        }

        // Ascii.EqualsIgnoreCase is false for any non-ASCII letter, so look-alike spellings are not on the list.
        ReadOnlySpan<char> scheme = url.AsSpan(0, delimiter);
        return Ascii.EqualsIgnoreCase(scheme, "http") || Ascii.EqualsIgnoreCase(scheme, "https") || Ascii.EqualsIgnoreCase(scheme, "mailto")
            || Ascii.EqualsIgnoreCase(scheme, "tel") || Ascii.EqualsIgnoreCase(scheme, "ftp")
            ? url
            : null;
    }
}
