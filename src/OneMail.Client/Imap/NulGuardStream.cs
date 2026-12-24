namespace RecursiveAI.OneMail.Client.Imap;

// A stream that can be read only once, on its way into a literal that may not hold NUL: the read that meets one fails, before
// those bytes are written.
internal sealed class NulGuardStream(Stream source) : Stream
{
    public bool Found { get; private set; }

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
        int n = source.Read(buffer);
        Check(buffer[..n]);
        return n;
    }

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        int n = await source.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
        Check(buffer.Span[..n]);
        return n;
    }

    private void Check(ReadOnlySpan<byte> read)
    {
        if (read.Contains((byte)0))
        {
            Found = true;
            throw new ArgumentException("A message holds NUL, which an IMAP literal cannot carry, and the server does not offer BINARY. "
                + "The connection has been closed, so the message was not appended.");
        }
    }
}
