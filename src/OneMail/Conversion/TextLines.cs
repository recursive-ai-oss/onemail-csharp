namespace RecursiveAI.OneMail.Conversion;

/// <summary>Line breaks between Outlook text properties and iCalendar or vCard text, which has one kind (<c>\n</c>, RFC 5545 section 3.3.11).</summary>
internal static class TextLines
{
    /// <summary>The form an Outlook body property holds: every line ends CRLF.</summary>
    public static string ToProperty(string text) =>
        text.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n').Replace("\n", "\r\n", StringComparison.Ordinal);

    /// <summary>Reports the line breaks that will not come back as they are: a lone CR or LF comes back as CRLF.</summary>
    public static void Report(LossReport report, string text, string path = "")
    {
        for (int i = 0; i < text.Length; i++)
        {
            if (text[i] == '\r' && i + 1 < text.Length && text[i + 1] == '\n')
            {
                i++;
            }
            else if (text[i] is '\r' or '\n')
            {
                report.Add("mapi", "PidTagBody", LossKind.Approximated, "LineBreaksNormalized", "A lone CR or LF in the body is a line break like any other; it reads back as CRLF.", path);
                return;
            }
        }
    }
}
