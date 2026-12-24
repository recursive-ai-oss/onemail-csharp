using System.Text;
using RecursiveAI.OneMail.Mime.Reading;

namespace RecursiveAI.OneMail.Client.Smtp;

/// <summary>
/// Finds the bytes of a written message that are sent as they are: the bodies of entities declared <c>Content-Transfer-Encoding: binary</c>
/// (RFC 3030 §3), while the header fields and the other bodies around them still need CRLF line ends. The body of an entity that cannot be
/// split into its parts (nested past <see cref="MaxDepth"/>, or with an over-long boundary) is sent as it is too, since binary content may
/// be anywhere in it.
/// </summary>
internal static class BinaryContent
{
    /// <summary>
    /// The deepest multipart or attached message that is split. Every line is compared with the boundaries around it, so the cost of the
    /// scan is the message size times this at worst; whoever wrote an attached or forwarded message chose its nesting.
    /// </summary>
    public const int MaxDepth = 128;

    /// <summary>The ranges, in order and not overlapping. A multipart is never one: its delimiter lines are not content.</summary>
    public static List<(int Start, int End)> Find(ReadOnlyMemory<byte> message)
    {
        using var reader = new MimeReader(message, Options());
        return Find(reader);
    }

    /// <summary>
    /// The same for a seekable stream, read from where it stands to its end or for <paramref name="length"/> bytes and put back there,
    /// without holding it. <c>WouldChange</c> says whether a range has a bare CR or LF, which normalising line ends would rewrite.
    /// The caller keeps the length within 2 GiB, the range of the offsets.
    /// </summary>
    public static (List<(int Start, int End)> Ranges, bool WouldChange) Find(Stream stream, long? length)
    {
        long origin = stream.Position;
        List<(int Start, int End)> ranges;
        using (var reader = new MimeReader(new Slice(stream, length ?? long.MaxValue), Options()))
        {
            ranges = Find(reader);
        }

        bool wouldChange = false;
        byte[] buffer = new byte[64 * 1024];
        foreach ((int start, int end) in ranges)
        {
            stream.Position = origin + start;
            byte previous = 0;
            for (int left = end - start; left > 0 && !wouldChange;)
            {
                int n = stream.Read(buffer, 0, Math.Min(left, buffer.Length));
                if (n == 0)
                {
                    break;
                }

                for (int i = 0; i < n; i++)
                {
                    wouldChange |= (buffer[i] == '\n') != (previous == '\r');
                    previous = buffer[i];
                }

                left -= n;
            }

            wouldChange |= previous == '\r';
        }

        stream.Position = origin;
        return (ranges, wouldChange);
    }

    private static MimeReaderOptions Options()
    {
        // The other limits cost no more than the size of the message, and content past one of them could not be told apart.
        var limits = new MimeLimits
        {
            MaxDepth = MaxDepth,
            MaxEntityCount = int.MaxValue,
            MaxHeaderBlockBytes = int.MaxValue / 2,
            MaxHeaderFieldBytes = int.MaxValue / 2,
            MaxHeadersPerEntity = int.MaxValue,
        };
        return new MimeReaderOptions { Limits = limits };
    }

    private static List<(int Start, int End)> Find(MimeReader reader)
    {
        var ranges = new List<(int Start, int End)>();
        var open = new Stack<(bool? Binary, int Body, bool Unsplit)>();
        while (reader.Read())
        {
            switch (reader.Kind)
            {
                case MimeEventKind.EntityStart:
                    open.Push((null, -1, false));
                    break;
                case MimeEventKind.Header:
                    // The first such field counts, as for MimeEntity.TransferEncoding.
                    if (open.Peek().Binary is null && Ascii.EqualsIgnoreCase(reader.HeaderName, "Content-Transfer-Encoding"u8))
                    {
                        open.Push(open.Pop() with { Binary = IsBinary(reader.HeaderValue) });
                    }

                    break;
                case MimeEventKind.HeadersEnd:
                    open.Push(open.Pop() with { Body = (int)(reader.Offset + reader.Length) });
                    break;
                case MimeEventKind.Defect:
                    if ((reader.Defect.IsLimit || reader.Defect.Kind == MimeDefectKind.BoundaryTooLong) && open.Count > 0)
                    {
                        open.Push(open.Pop() with { Unsplit = true });
                    }

                    break;
                case MimeEventKind.EntityEnd:
                    (bool? binary, int body, bool unsplit) = open.Pop();
                    int end = (int)reader.Offset;
                    if ((unsplit || (binary == true && reader.EntityType != MimeEntityType.Multipart)) && body >= 0 && end > body)
                    {
                        // An attached message declared binary takes in whatever was found inside it.
                        while (ranges.Count > 0 && ranges[^1].Start >= body)
                        {
                            ranges.RemoveAt(ranges.Count - 1);
                        }

                        ranges.Add((body, end));
                    }

                    break;
                default:
                    break;
            }
        }

        return ranges;
    }

    // Ends the stream after a given number of bytes; reading forward is all it is asked for.
    private sealed class Slice(Stream inner, long length) : Stream
    {
        private long _left = length;

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

        public override int Read(Span<byte> buffer)
        {
            int n = inner.Read(buffer[..(int)Math.Min(buffer.Length, _left)]);
            _left -= n;
            return n;
        }
    }

    // RFC 2045 §6.1: a token, which may have comments and white space around it.
    private static bool IsBinary(ReadOnlySpan<byte> value)
    {
        int i = 0;
        for (int comment = 0; i < value.Length; i++)
        {
            byte c = value[i];
            if (c == '(')
            {
                comment++;
            }
            else if (comment > 0)
            {
                if (c == ')') { comment--; }
                else if (c == '\\') { i++; }
            }
            else if (c is not ((byte)' ' or (byte)'\t' or (byte)'\r' or (byte)'\n'))
            {
                break;
            }
        }

        ReadOnlySpan<byte> rest = value[Math.Min(i, value.Length)..];
        int n = 0;
        while (n < rest.Length && char.IsAsciiLetterOrDigit((char)rest[n]))
        {
            n++;
        }

        return Ascii.EqualsIgnoreCase(rest[..n], "binary"u8);
    }
}
