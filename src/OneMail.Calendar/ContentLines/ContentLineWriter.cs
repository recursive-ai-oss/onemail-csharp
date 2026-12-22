using System.Text;

namespace RecursiveAI.OneMail.Calendar.ContentLines;

/// <summary>Options for <see cref="ContentLineWriter"/>.</summary>
public sealed record ContentLineWriterOptions
{
    /// <summary>The defaults: fold at 75 octets, CRLF, caret encoding, UTF-8.</summary>
    public static ContentLineWriterOptions Default { get; } = new();

    /// <summary>
    /// Longest physical line in octets, line end excluded (RFC 5545 §3.1 says 75). Zero writes lines unfolded.
    /// Folds never split a UTF-8 sequence. Default 75.
    /// </summary>
    public int FoldWidth { get; init; } = 75;

    /// <summary>The line end written after each line. Default CRLF.</summary>
    public string NewLine { get; init; } = "\r\n";

    /// <summary>Encode <c>^</c>, line breaks and double quotes in parameter values with RFC 6868 carets; when false a double quote becomes an apostrophe. Default true.</summary>
    public bool CaretEncoding { get; init; } = true;

    /// <summary>The encoding for values; null means UTF-8. vCard 2.1 text with a <c>CHARSET</c> uses that charset.</summary>
    public Encoding? ValueEncoding { get; init; }
}

/// <summary>
/// Streaming writer of content lines. It folds long lines, quotes parameter values that need it and encodes them per
/// RFC 6868. It writes what it is given: it does not escape values (see <see cref="ContentValues.Escape"/>).
/// </summary>
public sealed class ContentLineWriter
{
    private readonly Stream _output;
    private readonly ContentLineWriterOptions _options;
    private readonly byte[] _newLine;
    private byte[] _line = new byte[256];
    private int _len;

    /// <summary>Creates a writer.</summary>
    /// <param name="output">Where the bytes go. Wrap it in a buffered stream for many small lines.</param>
    /// <param name="options">Options, or null for the defaults.</param>
    public ContentLineWriter(Stream output, ContentLineWriterOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(output);
        _output = output;
        _options = options ?? ContentLineWriterOptions.Default;
        _newLine = Encoding.ASCII.GetBytes(_options.NewLine);
    }

    /// <summary>Writes <c>BEGIN:name</c>.</summary>
    /// <param name="component">The component name.</param>
    public void WriteBegin(string component) => WriteLine(null, "BEGIN", null, component);

    /// <summary>Writes <c>END:name</c>.</summary>
    /// <param name="component">The component name.</param>
    public void WriteEnd(string component) => WriteLine(null, "END", null, component);

    /// <summary>Writes one content line, folded.</summary>
    /// <param name="group">The group (<c>item1</c>), or null.</param>
    /// <param name="name">The property name.</param>
    /// <param name="parameters">The parameters, or null.</param>
    /// <param name="value">The value, already escaped; it must not contain a line break.</param>
    /// <param name="valueEncoding">The encoding for the value, or null for the writer's default (UTF-8).</param>
    /// <remarks>
    /// Parameter names are written as given. A malformed name that the reader accepts (one holding a double quote, with <c>;</c> or <c>:</c>
    /// after it) is written as it is when the line still reads back with the same parameters and value; otherwise the <c>"</c>, <c>;</c> and
    /// <c>:</c> of every parameter name on that line are written as <c>-</c>. The reader reports such a name as <see cref="CalendarDefectKind.InvalidNameCharacter"/>.
    /// </remarks>
    /// <exception cref="ArgumentException">The name is empty or has a delimiter, a parameter name has a line break, <c>=</c>, or a <c>;</c>
    /// or <c>:</c> with no double quote before it, or the value has a line break.</exception>
    public void WriteLine(string? group, string name, IReadOnlyList<ContentParameter>? parameters, string value, Encoding? valueEncoding = null)
    {
        ArgumentNullException.ThrowIfNull(name);
        ArgumentNullException.ThrowIfNull(value);
        if (name.Length == 0 || name.AsSpan().IndexOfAny(";:\r\n") >= 0 || (group is not null && group.AsSpan().IndexOfAny(";:\r\n") >= 0))
        {
            throw new ArgumentException("The name or group is empty or contains a delimiter.", nameof(name));
        }

        if (value.AsSpan().IndexOfAny('\r', '\n') >= 0)
        {
            throw new ArgumentException("A value cannot contain a line break; escape it first.", nameof(value));
        }

        // Parameter values are quoted and caret-encoded below; names are written as they are.
        if (parameters is not null)
        {
            foreach (ContentParameter p in parameters)
            {
                if (!CanBeRead(p.Name))
                {
                    throw new ArgumentException("A parameter name contains a delimiter.", nameof(parameters));
                }
            }
        }

        Encoding enc = valueEncoding ?? _options.ValueEncoding ?? Encoding.UTF8;
        string[]? names = null;
        if (parameters is not null && parameters.Any(static p => p.Name.Contains('"', StringComparison.Ordinal)))
        {
            names = WritableNames(group, name, parameters, value, enc);
        }

        Compose(group, name, parameters, names, value, enc);
        FlushLine(enc.CodePage == Encoding.UTF8.CodePage);
    }

    // Puts the unfolded line into the buffer and returns where the value starts. 'names' replaces the parameters' own names.
    private int Compose(string? group, string name, IReadOnlyList<ContentParameter>? parameters, string[]? names, string value, Encoding enc)
    {
        _len = 0;
        if (!string.IsNullOrEmpty(group))
        {
            Append(group);
            Append(".");
        }

        Append(name);
        if (parameters is not null)
        {
            for (int n = 0; n < parameters.Count; n++)
            {
                ContentParameter p = parameters[n];
                Append(";");
                Append(names?[n] ?? p.Name);
                if (!p.IsBare)
                {
                    Append("=");
                    for (int i = 0; i < p.Values.Count; i++)
                    {
                        if (i > 0)
                        {
                            Append(",");
                        }

                        Append(EncodeParameterValue(p.Values[i]));
                    }
                }
            }
        }

        Append(":");
        int valueStart = _len;
        Grow(_len + enc.GetMaxByteCount(value.Length));
        _len += enc.GetBytes(value, 0, value.Length, _line, _len);
        return valueStart;
    }

    // Whether a stray quote in a name pairs with another depends on the rest of the line, so the composed line is read back. It is
    // read once, whatever the number of names: if it does not read right, every doubtful name is written without its delimiters.
    private string[]? WritableNames(string? group, string name, IReadOnlyList<ContentParameter> parameters, string value, Encoding enc)
    {
        string[] given = parameters.Select(static p => p.Name).ToArray();
        return ReadsBack(Compose(group, name, parameters, given, value, enc), parameters, given)
            ? null
            : Array.ConvertAll(given, static n => n.Replace('"', '-').Replace(';', '-').Replace(':', '-'));
    }

    private bool ReadsBack(int valueStart, IReadOnlyList<ContentParameter> parameters, string[] names)
    {
        if (!ContentLineReader.TryFindParameters(_line.AsSpan(0, _len), out ReadOnlySpan<byte> text, out int start, out _) || start != valueStart)
        {
            return false;
        }

        int n = 0;
        foreach (ContentParameterSpan read in new ContentParameterEnumerator(text))
        {
            if (n == names.Length || read.HasValue == parameters[n].IsBare || !read.Name.SequenceEqual(Encoding.UTF8.GetBytes(names[n].Trim(' ', '\t'))))
            {
                return false;
            }

            n++;
        }

        return n == names.Length;
    }

    /// <summary>Writes bytes as they are (a stored line, a byte order mark).</summary>
    /// <param name="raw">The bytes.</param>
    public void WriteRaw(ReadOnlySpan<byte> raw) => _output.Write(raw);

    /// <summary>Writes the configured line end.</summary>
    public void WriteLineEnd() => _output.Write(_newLine);

    // What a name read from a file can never hold: a line break or "=" (both end it), or ";" and ":" with no quote before them (only
    // a quoted stretch keeps those in a name). Such a name was made by the program and is refused.
    private static bool CanBeRead(string name)
    {
        int quote = name.IndexOf('"', StringComparison.Ordinal);
        return name.AsSpan().IndexOfAny("\r\n=") < 0 && name.AsSpan(0, quote < 0 ? name.Length : quote).IndexOfAny(';', ':') < 0;
    }

    // The stricter rule for names taken from jCal and xCal: ";" and ":" only inside a pair of quotes.
    internal static bool IsParameterName(string name)
    {
        for (int i = 0; i < name.Length; i++)
        {
            switch (name[i])
            {
                case '\r' or '\n' or '=' or ';' or ':':
                    return false;
                case '"' when name.IndexOf('"', i + 1) is var close and > 0 && name.AsSpan(i, close - i).IndexOfAny("\r\n=") < 0:
                    i = close;
                    break;
            }
        }

        return true;
    }

    private string EncodeParameterValue(string v)
    {
        string t = _options.CaretEncoding ? ContentValues.EncodeCaret(v) : v.Replace('"', '\'').Replace("\r\n", " ", StringComparison.Ordinal).Replace('\n', ' ').Replace('\r', ' ');
        bool quote = false;
        if (t.Length > 0 && (t.AsSpan().IndexOfAny(",;:") >= 0 || t[0] == ' ' || t[^1] == ' '))
        {
            quote = true;
        }

        return quote ? "\"" + t + "\"" : t;
    }

    private void Append(string s)
    {
        Grow(_len + (s.Length * 3) + 4);
        _len += Encoding.UTF8.GetBytes(s, 0, s.Length, _line, _len);
    }

    private void Grow(int size)
    {
        if (_line.Length < size)
        {
            Array.Resize(ref _line, Math.Max(size, _line.Length * 2));
        }
    }

    // RFC 5545 §3.1: lines are folded by inserting CRLF and one whitespace octet; a fold must not split a multi-byte
    // UTF-8 sequence.
    private void FlushLine(bool utf8)
    {
        ReadOnlySpan<byte> l = _line.AsSpan(0, _len);
        int width = _options.FoldWidth;
        int pos = 0;
        int limit = width;
        while (true)
        {
            int take = width <= 0 ? l.Length - pos : Math.Min(limit, l.Length - pos);
            if (pos + take < l.Length && utf8)
            {
                int t = take;
                while (t > 0 && (l[pos + t] & 0xC0) == 0x80)
                {
                    t--;
                }

                if (t > 0)
                {
                    take = t;
                }
            }

            if (pos + take < l.Length && take > 1 && l[pos + take - 1] == (byte)'=')
            {
                // A physical line ending in '=' is a quoted-printable soft break to a vCard 2.1 reader, so the fold moves one octet earlier.
                take--;
            }

            _output.Write(l.Slice(pos, take));
            pos += take;
            if (pos >= l.Length)
            {
                break;
            }

            _output.Write(_newLine);
            _output.WriteByte((byte)' ');
            limit = width - 1;
        }

        _output.Write(_newLine);
    }
}
