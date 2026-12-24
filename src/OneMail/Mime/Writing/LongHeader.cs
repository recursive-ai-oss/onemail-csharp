using System.Text;
using RecursiveAI.OneMail.Text;

namespace RecursiveAI.OneMail.Mime.Writing;

// Other spellings of a header value whose folded form has a line over the limit. Each reads back as the same value.
internal static class LongHeader
{
    // A longer word cannot stand on a folded line, which also holds the white space in front of it.
    private const int LongestWord = MimeWriterSupport.MaxLineBytes - 1;

    // The value to fold instead, or null when the field's syntax has no other spelling.
    public static string? Rewrite(string name, string value, HeaderValueForm form, bool freeText)
    {
        // Readers take white space out of both: RFC 2557 §4.4.1 for the URI, and the other is base64.
        if (Is(name, "Content-Location") || Is(name, "Thread-Index"))
        {
            return Split(value);
        }

        if (Is(name, "Content-Type") || Is(name, "Content-Disposition"))
        {
            return Parameters(value);
        }

        if (IsAddressField(name))
        {
            return Phrases(value);
        }

        if (!freeText)
        {
            return null;
        }

        bool encodedByCaller = form is HeaderValueForm.Wire or HeaderValueForm.Utf8Wire
            || (Rfc2047.HoldsEncodedWord(value) && (form == HeaderValueForm.Utf8Text || Ascii.IsValid(value)));
        return Rfc2047.EncodeWhole(encodedByCaller ? Rfc2047.DecodeText(value) : value);
    }

    private static bool Is(string name, string other) => name.Equals(other, StringComparison.OrdinalIgnoreCase);

    private static bool IsAddressField(string name)
    {
        if (name.StartsWith("Resent-", StringComparison.OrdinalIgnoreCase))
        {
            name = name[7..];
        }

        return Is(name, "From") || Is(name, "To") || Is(name, "Cc") || Is(name, "Bcc") || Is(name, "Reply-To") || Is(name, "Sender")
            || Is(name, "Disposition-Notification-To") || Is(name, "Return-Receipt-To") || Is(name, "Errors-To") || Is(name, "Apparently-To")
            || Is(name, "Delivered-To") || Is(name, "Mail-Followup-To") || Is(name, "Original-From") || Is(name, "Author");
    }

    private static string Split(string value)
    {
        var result = new StringBuilder(value.Length + 8);
        int bytes = 0;
        foreach (Rune r in value.EnumerateRunes())
        {
            if (r.Value is ' ' or '\t')
            {
                bytes = 0;
            }
            else if (bytes + r.Utf8SequenceLength > 900)
            {
                result.Append(' ');
                bytes = 0;
            }

            bytes += r.Utf8SequenceLength;
            result.Append(r.ToString());
        }

        return result.ToString();
    }

    // RFC 2231: every parameter is written again, long values as continuations.
    private static string? Parameters(string value)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(value);
        int from = HeaderDecoding.AfterToken(bytes);
        var collector = new ParameterCollector();
        var en = new Reading.StructuredHeader.ParameterEnumerator(bytes, from);
        while (en.MoveNext())
        {
            if (en.Quoted)
            {
                byte[] unquoted = new byte[en.Value.Length];
                int n = Reading.StructuredHeader.Unquote(en.Value, unquoted);
                collector.Add(en.Name, unquoted.AsSpan(0, n), en.NameStart);
            }
            else
            {
                collector.Add(en.Name, en.Value, en.NameStart);
            }
        }

        // Something that does not parse would be lost by writing the parameters again.
        if (en.FirstInvalid >= 0)
        {
            return null;
        }

        var result = new StringBuilder(Encoding.UTF8.GetString(bytes, 0, from).TrimEnd(' ', '\t'));
        foreach (DecodedParameter p in collector.Resolve())
        {
            if (!FieldSyntax.IsToken(p.Name) || p.Name.Contains('*', StringComparison.Ordinal) || p.Value.AsSpan().ContainsAny('\r', '\n', '\0'))
            {
                return null;
            }

            result.Append(MimeHeaderValue.Parameter(p.Name, p.Value));
        }

        return result.ToString();
    }

    // RFC 2047 §5(3): a display name too long to fold is written as encoded words. The rest of the list stays as given.
    private static string Phrases(string value)
    {
        var result = new StringBuilder(value.Length);
        int start = 0;
        int angle = -1;
        int comment = 0;
        bool quoted = false;
        bool literal = false;
        bool inAngle = false;
        for (int i = 0; i < value.Length; i++)
        {
            char c = value[i];
            if (c == '\\' && (quoted || comment > 0 || literal))
            {
                i++;
            }
            else if (quoted)
            {
                quoted = c != '"';
            }
            else if (comment > 0)
            {
                comment += c == '(' ? 1 : c == ')' ? -1 : 0;
            }
            else if (literal)
            {
                literal = c != ']';
            }
            else if (c == '"')
            {
                quoted = true;
            }
            else if (c == '(')
            {
                comment = 1;
            }
            else if (c == '[')
            {
                literal = true;
            }
            else if (c == '<')
            {
                inAngle = true;
                angle = i;
            }
            else if (c == '>')
            {
                inAngle = false;
            }
            else if (!inAngle && c is ',' or ';' or ':')
            {
                // "name:" opens a group (RFC 5322 §3.4), and its name is a phrase too.
                Segment(result, value.AsSpan(start, i - start), angle >= 0 ? angle - start : c == ':' ? i - start : -1);
                result.Append(c);
                start = i + 1;
                angle = -1;
            }
        }

        Segment(result, value.AsSpan(start), angle - start);
        return result.ToString();
    }

    // One mailbox or group name; phraseLength is negative when there is no phrase in it.
    private static void Segment(StringBuilder result, ReadOnlySpan<char> segment, int phraseLength)
    {
        if (phraseLength > 0 && HasLongWord(segment[..phraseLength]))
        {
            string phrase = segment[..phraseLength].Trim().ToString();
            List<MimeMailbox> read = AddressParser.Flatten(AddressParser.Parse(Encoding.UTF8.GetBytes(phrase + " <a@b.invalid>")));
            if (read is [{ Name: { Length: > 0 } name }])
            {
                result.Append(' ').Append(Rfc2047.EncodeWhole(name)).Append(phraseLength < segment.Length ? " " : string.Empty).Append(segment[phraseLength..]);
                return;
            }
        }

        result.Append(segment);
    }

    private static bool HasLongWord(ReadOnlySpan<char> text)
    {
        int bytes = 0;
        bool word = false;
        foreach (Rune r in text.EnumerateRunes())
        {
            bool blank = r.Value is ' ' or '\t';
            if (blank && word)
            {
                bytes = 0;
            }

            word = !blank;
            bytes += r.Utf8SequenceLength;
            if (bytes > LongestWord)
            {
                return true;
            }
        }

        return false;
    }
}
