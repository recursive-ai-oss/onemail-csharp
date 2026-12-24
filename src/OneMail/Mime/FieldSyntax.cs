using System.Text;

namespace RecursiveAI.OneMail.Mime;

/// <summary>
/// Checks for text that a writer places inside a structured field value, where a delimiter in the text would change what the field says.
/// </summary>
internal static class FieldSyntax
{
    /// <summary>A MIME token (RFC 2045 §5.1): printable ASCII without space or tspecials.</summary>
    public static bool IsToken(ReadOnlySpan<char> s)
    {
        foreach (char c in s)
        {
            if (c is <= ' ' or >= (char)0x7F or '(' or ')' or '<' or '>' or '@' or ',' or ';' or ':' or '\\' or '"' or '/' or '[' or ']' or '?' or '=')
            {
                return false;
            }
        }

        return s.Length > 0;
    }

    /// <summary>A <c>type/subtype</c> pair of tokens, without parameters.</summary>
    public static bool IsMediaType(ReadOnlySpan<char> s)
    {
        int slash = s.IndexOf('/');
        return slash > 0 && IsToken(s[..slash]) && IsToken(s[(slash + 1)..]);
    }

    /// <summary>
    /// The media type to write for an attached file, to which the writer appends the file's <c>name</c>. Callers often pass on what a
    /// received message declared, so anything short of a line break or NUL is repaired rather than refused: what is well formed is kept
    /// as given; comments, empty or malformed parameters and the type's own <c>name</c>/<c>filename</c> are left out; a value that needs
    /// quotes gets them; nothing usable gives <c>application/octet-stream</c>.
    /// </summary>
    /// <exception cref="ArgumentException">The text holds CR, LF or NUL.</exception>
    public static string AttachmentMediaType(string? given)
    {
        const string Default = "application/octet-stream";
        if (given is null)
        {
            return Default;
        }

        if (given.AsSpan().ContainsAny('\r', '\n', '\0'))
        {
            throw new ArgumentException("A media type cannot contain a line break or a NUL character.");
        }

        List<string> pieces = SplitParameters(given);
        string type = pieces[0].Trim(' ', '\t');
        // RFC 6838 §4.2 limits each half to 127 characters; a longer one could not be folded either.
        if (!IsMediaType(type) || type.Length > 255)
        {
            return Default;
        }

        var result = new StringBuilder(type);
        foreach (string piece in pieces.Skip(1))
        {
            int equals = piece.IndexOf('=', StringComparison.Ordinal);
            if (equals < 0)
            {
                continue;
            }

            string name = piece[..equals].Trim(' ', '\t');
            string value = piece[(equals + 1)..].Trim(' ', '\t');
            if (!IsToken(name) || IsFileNameParameter(name) || value.Length == 0 || value.Any(static c => c != '\t' && char.IsControl(c)))
            {
                continue;
            }

            bool quoted = value[0] == '"';
            int end = 1;
            var text = new StringBuilder();
            while (quoted && end < value.Length && value[end] != '"')
            {
                if (value[end] == '\\' && end + 1 < value.Length)
                {
                    end++;
                }

                text.Append(value[end++]);
            }

            if (quoted ? end == value.Length - 1 : IsToken(value))
            {
                result.Append(';').Append(piece.TrimEnd(' ', '\t'));
            }
            else
            {
                string content = (quoted ? text.ToString() : value).Replace("\\", "\\\\", StringComparison.Ordinal).Replace("\"", "\\\"", StringComparison.Ordinal);
                result.Append("; ").Append(name).Append("=\"").Append(content).Append('"');
            }
        }

        return result.ToString();
    }

    // name, filename and their RFC 2231 forms (name*, filename*0* ...).
    private static bool IsFileNameParameter(string name)
    {
        int star = name.IndexOf('*', StringComparison.Ordinal);
        string bare = star < 0 ? name : name[..star];
        return bare.Equals("name", StringComparison.OrdinalIgnoreCase) || bare.Equals("filename", StringComparison.OrdinalIgnoreCase);
    }

    // Splits at semicolons outside quoted strings and comments, and takes the comments out (RFC 5322 §3.2.2).
    private static List<string> SplitParameters(string s)
    {
        var pieces = new List<string>();
        var piece = new StringBuilder();
        bool quoted = false;
        int comment = 0;
        for (int i = 0; i < s.Length; i++)
        {
            char c = s[i];
            if (c == '\\' && (quoted || comment > 0) && i + 1 < s.Length)
            {
                if (comment == 0)
                {
                    piece.Append(c).Append(s[i + 1]);
                }

                i++;
            }
            else if (!quoted && c == '(')
            {
                comment++;
            }
            else if (comment > 0)
            {
                comment -= c == ')' ? 1 : 0;
            }
            else if (c == ';' && !quoted)
            {
                pieces.Add(piece.ToString());
                piece.Clear();
            }
            else
            {
                quoted ^= c == '"';
                piece.Append(c);
            }
        }

        pieces.Add(piece.ToString());
        return pieces;
    }

    /// <summary>A multipart boundary that can stand inside a quoted parameter value and on a delimiter line.</summary>
    public static bool IsBoundary(string s)
    {
        foreach (char c in s)
        {
            if (c is < ' ' or >= (char)0x7F or '"' or '\\')
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>A generated message ID, without its angle brackets, that stays inside them and reads as one word.</summary>
    public static bool IsMessageId(string s)
    {
        foreach (char c in s)
        {
            if (char.IsControl(c) || char.IsWhiteSpace(c) || c is '<' or '>')
            {
                return false;
            }
        }

        return s.Length > 0;
    }

    /// <summary>
    /// An identifier a caller supplies (a message ID or <c>Content-ID</c>) as it goes between angle brackets: white space around it and
    /// one pair of brackets are taken off.
    /// </summary>
    /// <exception cref="ArgumentException">What is left holds a control character or an angle bracket.</exception>
    public static string BareId(string id, string parameter)
    {
        string bare = id.Trim();
        if (bare is ['<', .., '>'])
        {
            bare = bare[1..^1].Trim();
        }

        if (bare.Any(static c => char.IsControl(c) || c is '<' or '>'))
        {
            throw new ArgumentException("An identifier cannot contain controls or angle brackets.", parameter);
        }

        return bare;
    }

    /// <summary>
    /// An address that stays one mailbox when written into an address list, also for a reader that is lenient about what separates two:
    /// no white space, controls or list, group, angle or comment delimiters; a quoted string only as a whole word of the local part; a
    /// domain literal only as the whole domain.
    /// </summary>
    public static bool IsSingleAddress(string s)
    {
        bool domain = false;
        for (int i = 0; i < s.Length; i++)
        {
            char c = s[i];
            if (c == '"')
            {
                if (domain || (i > 0 && s[i - 1] != '.'))
                {
                    return false;
                }

                for (i++; i < s.Length && s[i] != '"'; i++)
                {
                    if (s[i] == '\\')
                    {
                        i++;
                    }

                    if (i >= s.Length || char.IsControl(s[i]))
                    {
                        return false;
                    }
                }

                if (i >= s.Length || (i + 1 < s.Length && s[i + 1] is not ('.' or '@')))
                {
                    return false;
                }
            }
            else if (c == '[')
            {
                return i > 0 && s[i - 1] == '@' && s[^1] == ']'
                    && !s.Skip(i + 1).SkipLast(1).Any(static d => char.IsControl(d) || char.IsWhiteSpace(d) || d is '[' or ']' or '\\' or '"' or '<' or '>' or ',' or ';');
            }
            else if (char.IsControl(c) || char.IsWhiteSpace(c) || c is '<' or '>' or ',' or ';' or ':' or '(' or ')' or ']' or '\\')
            {
                return false;
            }

            domain |= c == '@';
        }

        return true;
    }
}
