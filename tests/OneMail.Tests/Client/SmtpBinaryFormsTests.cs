using System.Text;
using RecursiveAI.OneMail.Client.Smtp;
using RecursiveAI.OneMail.Mime;

namespace RecursiveAI.OneMail.Tests.Client;

/// <summary>Binary content of a message given as bytes or as a stream is not rewritten (RFC 3030 §3).</summary>
public class SmtpBinaryFormsTests
{
    private const string Head = "From: a@example.com\nTo: b@example.com\nContent-Type: multipart/mixed; boundary=b\n\n--b\n\none\ntwo\n--b\nContent-Transfer-Encoding: binary\n\n";

    private const string Tail = "\n--b--\nafter\n";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    // Bare CR and LF, long enough to cross BDAT chunks and the 64 KiB copy buffer.
    private static readonly string Binary = "\0\n\r" + new string('x', 70_000) + "\r.\n\n\rz";

    private static string Crlf(string text) => text.Replace("\n", "\r\n", StringComparison.Ordinal);

    private static byte[] Message(string binary) => Encoding.ASCII.GetBytes(Head + binary + Tail);

    // What arrives: line ends normalised everywhere but in the binary part.
    private static string Expected => Crlf(Head) + Binary + "\r\n" + Crlf(Tail[1..]);

    private sealed class Unseekable(byte[] data) : MemoryStream(data)
    {
        public override bool CanSeek => false;
    }

    public enum Form { Bytes, Stream }

    private static SmtpMessage Give(Form form, byte[] data)
    {
        if (form == Form.Bytes)
        {
            return SmtpMessage.FromBytes(data);
        }

        // The message starts past the beginning of the stream and ends before its end.
        var stream = new MemoryStream([.. "skip"u8, .. data, .. "\rnot part of it"u8]) { Position = 4 };
        SmtpMessage m = SmtpMessage.FromStream(stream, data.Length);
        m.Sender = "a@example.com";
        m.Recipients = ["b@example.com"];
        return m;
    }

    private static async Task<SmtpClient> Connect(FakeSmtpServer server) =>
        await SmtpClient.ConnectAsync(new SmtpClientOptions { Host = "127.0.0.1", Port = server.Port, Security = SmtpSecurity.None, ChunkSize = 1024 }, Ct);

    [Theory]
    [InlineData(Form.Bytes)]
    [InlineData(Form.Stream)]
    public async Task WithBinaryMimeTheBinaryPartGoesAsItIs(Form form)
    {
        using var server = new FakeSmtpServer("CHUNKING", "BINARYMIME", "8BITMIME");
        await using SmtpClient client = await Connect(server);
        await client.SendAsync(Give(form, Message(Binary)), Ct);
        Assert.Contains("BODY=BINARYMIME", server.MailFromLines[0], StringComparison.Ordinal);
        Assert.Equal(Expected, Encoding.ASCII.GetString(Assert.Single(server.Messages)));
    }

    [Theory]
    [InlineData("CHUNKING")]
    [InlineData("8BITMIME")]
    public async Task WithoutBinaryMimeBytesAreReencoded(string extension)
    {
        using var server = new FakeSmtpServer(extension);
        await using SmtpClient client = await Connect(server);
        SmtpSendResult result = await client.SendAsync(Give(Form.Bytes, Message(Binary)), Ct);
        Assert.True(result.Downgraded);
        var arrived = MimeEntity.Parse(Assert.Single(server.Messages));
        var part = (MimePart)((MimeMultipart)arrived).Children[1];
        Assert.Equal(Binary, Encoding.ASCII.GetString(part.GetDecodedContent()));
    }

    [Fact]
    public async Task WithoutBinaryMimeAStreamThatWouldBeRewrittenIsRefusedBeforeSending()
    {
        using var server = new FakeSmtpServer("CHUNKING");
        await using SmtpClient client = await Connect(server);
        await Assert.ThrowsAsync<SmtpDowngradeRefusedException>(async () => await client.SendAsync(Give(Form.Stream, Message(Binary)), Ct));
        lock (server.Commands) { Assert.DoesNotContain(server.Commands, c => c.StartsWith("MAIL", StringComparison.Ordinal)); }

        // Nothing to rewrite: it is sent as before, and the session is still good.
        await client.SendAsync(Give(Form.Stream, Message("one\r\ntwo")), Ct);
        Assert.Contains(Crlf(Head) + "one\r\ntwo\r\n--b--", Encoding.ASCII.GetString(Assert.Single(server.Messages)), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("CHUNKING", "\n")]
    [InlineData("CHUNKING", "\r")]
    [InlineData("8BITMIME", "a\nb")]
    public async Task AStreamThatCannotSeekIsRefusedDuringTheData(string extension, string binary)
    {
        using var server = new FakeSmtpServer(extension);
        await using SmtpClient client = await Connect(server);
        SmtpMessage m = SmtpMessage.FromStream(new Unseekable(Encoding.ASCII.GetBytes(Crlf(Head) + binary + Crlf(Tail))));
        m.Sender = "a@example.com";
        m.Recipients = ["b@example.com"];
        await Assert.ThrowsAsync<SmtpDowngradeRefusedException>(async () => await client.SendAsync(m, Ct));
        lock (server.Messages) { Assert.Empty(server.Messages); }
        Assert.False(client.IsUsable);
    }

    [Theory]
    [InlineData("Content-Transfer-Encoding: binary\r\n\r\nclean\r\n")]
    [InlineData("Content-Transfer-Encoding: base64\n\nbinary\n")]
    [InlineData("Subject: Content-Transfer-Encoding: binary\n\nx\n")]
    public async Task AStreamThatCannotSeekIsOtherwiseSent(string message)
    {
        using var server = new FakeSmtpServer("CHUNKING");
        await using SmtpClient client = await Connect(server);
        SmtpMessage m = SmtpMessage.FromStream(new Unseekable(Encoding.ASCII.GetBytes(message)));
        m.Sender = "a@example.com";
        m.Recipients = ["b@example.com"];
        await client.SendAsync(m, Ct);
        Assert.Equal(Crlf(message.Replace("\r\n", "\n", StringComparison.Ordinal)), Encoding.ASCII.GetString(Assert.Single(server.Messages)));
    }
}
