using RecursiveAI.OneMail.Mime;
using RecursiveAI.OneMail.Mime.Writing;

namespace RecursiveAI.OneMail.Conversion;

// Header fields of converted messages. What cannot be written within the line limit (RFC 5322 §2.1.1) is left out and reported.
internal static class HeaderLines
{
    public static void Insert(MimeEntity entity, ref int at, string name, string value, HeaderValueForm form, LossReport report, string source, string path)
    {
        if (name.Equals("References", StringComparison.OrdinalIgnoreCase) || name.Equals("In-Reply-To", StringComparison.OrdinalIgnoreCase))
        {
            value = MimeWriterSupport.FittingIds(value, out bool leftOut);
            if (leftOut)
            {
                Report(report, source, name, path);
            }

            if (value.Length == 0)
            {
                return;
            }
        }

        if (Create(name, value, form, report, source, path) is { } header)
        {
            entity.Headers.Insert(at++, header);
        }
    }

    public static void Add(MimeEntity entity, string name, string value, LossReport report, string source, string path)
    {
        if (Create(name, value, HeaderValueForm.Text, report, source, path) is { } header)
        {
            entity.Headers.Add(header);
        }
    }

    // The callers have taken line breaks and NUL out of the value and checked the name, so only the length can be refused.
    private static MimeHeader? Create(string name, string value, HeaderValueForm form, LossReport report, string source, string path)
    {
        try
        {
            return new MimeHeader(name, value, "\r\n"u8, form);
        }
        catch (ArgumentException)
        {
            Report(report, source, name, path);
            return null;
        }
    }

    private static void Report(LossReport report, string source, string name, string path) =>
        report.Add(source, name, LossKind.Dropped, "HeaderLineTooLong", "The value, or part of it, cannot be written in header lines of at most 998 bytes and is left out.", path);
}
