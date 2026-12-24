namespace RecursiveAI.OneMail.Client.Smtp;

/// <summary>
/// Stands in front of the line-end normalisation for a stream that can be read only once, so binary content cannot be looked for
/// before sending: after a <c>Content-Transfer-Encoding: binary</c> line, a bare CR or LF would be rewritten inside what may be binary
/// content, and the send is refused instead.
/// </summary>
internal sealed class BinaryGuardStream(Stream sink) : Stream
{
    private const string Field = "content-transfer-encoding:";

    private int _matched; // characters of Field, then of "binary", seen since the start of the line
    private bool _declared;
    private byte _previous = (byte)'\n';

    public override bool CanRead => false;
    public override bool CanSeek => false;
    public override bool CanWrite => true;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
    public override void Flush() => sink.Flush();
    public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();

    public override void Write(byte[] buffer, int offset, int count) => Write(buffer.AsSpan(offset, count));

    public override void Write(ReadOnlySpan<byte> buffer)
    {
        Check(buffer);
        sink.Write(buffer);
    }

    public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
    {
        Check(buffer.Span);
        return sink.WriteAsync(buffer, cancellationToken);
    }

    // A CR that ends the message is bare too.
    public void Finish()
    {
        if (_declared && _previous == (byte)'\r')
        {
            Refuse();
        }
    }

    private void Check(ReadOnlySpan<byte> bytes)
    {
        const string Value = "binary";
        foreach (byte b in bytes)
        {
            if (_declared)
            {
                if ((b == (byte)'\n') != (_previous == (byte)'\r'))
                {
                    Refuse();
                }
            }
            else if (_matched == Field.Length && b is (byte)' ' or (byte)'\t' or (byte)'\r' or (byte)'\n')
            {
                // White space, folding included, before the value.
            }
            else
            {
                if (_previous == (byte)'\n' && _matched < Field.Length)
                {
                    _matched = 0;
                }

                char expected = _matched < Field.Length ? Field[_matched] : Value[_matched - Field.Length];
                bool atStart = _matched > 0 || _previous == (byte)'\n';
                _matched = atStart && char.ToLowerInvariant((char)b) == expected ? _matched + 1 : 0;
                if (_matched == Field.Length + Value.Length)
                {
                    _declared = true;
                }
            }

            _previous = b;
        }
    }

    private static void Refuse() => throw new SmtpDowngradeRefusedException(
        "The message declares binary content and has a bare CR or LF, which normalising the line ends could change. Give the message as a "
        + "seekable stream or as bytes, or set NormalizeLineEndings to false.");
}
