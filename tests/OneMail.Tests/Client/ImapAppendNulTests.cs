using RecursiveAI.OneMail.Client.Imap;
using RecursiveAI.OneMail.Client.Protocol;

namespace RecursiveAI.OneMail.Tests.Client;

/// <summary>APPEND of a message that holds NUL: unchanged as literal8 with BINARY (RFC 3516 §4.4), otherwise not appended.</summary>
public class ImapAppendNulTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private sealed class Unseekable(byte[] data) : MemoryStream(data)
    {
        public override bool CanSeek => false;
    }

    private static async Task<(ImapClient Client, ScriptedStream Wire)> Open(string capabilities, string replies = "")
    {
        (ProtocolConnection c, ScriptedStream s) = ClientTestSupport.Scripted("* PREAUTH [CAPABILITY IMAP4rev1 LITERAL+ " + capabilities + "] ready\r\n" + replies);
        return (await ImapClient.FromConnectionAsync(c, new ImapClientOptions { StartTls = ImapStartTlsMode.Never }, Ct), s);
    }

    private static ImapAppendItem Item(string form, byte[] data) => form switch
    {
        "bytes" => new ImapAppendItem(data),
        "stream" => new ImapAppendItem(new MemoryStream(data), data.Length),
        _ => new ImapAppendItem(new Unseekable(data), data.Length),
    };

    [Theory]
    [InlineData("bytes")]
    [InlineData("stream")]
    [InlineData("unseekable")]
    public async Task WithBinaryItIsSentAsLiteral8(string form)
    {
        (ImapClient client, ScriptedStream wire) = await Open("BINARY", "A0001 OK done\r\n");
        await client.AppendAsync("box", [Item(form, "a\0b"u8.ToArray())], Ct);
        Assert.Equal("A0001 APPEND box ~{3+}\r\na\0b\r\n", wire.SentText);
    }

    [Theory]
    [InlineData("bytes")]
    [InlineData("stream")]
    public async Task WithBinaryAMessageWithoutNulIsSentAsBefore(string form)
    {
        (ImapClient client, ScriptedStream wire) = await Open("BINARY", "A0001 OK done\r\n");
        await client.AppendAsync("box", [Item(form, "abc"u8.ToArray())], Ct);
        Assert.Equal("A0001 APPEND box {3+}\r\nabc\r\n", wire.SentText);
    }

    // The NUL is far enough in that part of the message has already left.
    [Theory]
    [InlineData(1)]
    [InlineData(200_000)]
    public async Task AStreamThatCannotSeekIsNotAppendedWithoutBinary(int before)
    {
        byte[] data = [.. Enumerable.Repeat((byte)'a', before), 0, (byte)'b'];
        (ImapClient client, ScriptedStream wire) = await Open("UIDPLUS", "A0001 OK done\r\n");
        ImapAppendItem item = Item("unseekable", data);
        await Assert.ThrowsAsync<ArgumentException>(async () => await client.AppendAsync("box", [item], Ct));
        byte[] sent = wire.Sent.ToArray();
        Assert.DoesNotContain((byte)0, sent);
        Assert.True(sent.Length < data.Length + 40);
        await Assert.ThrowsAnyAsync<Exception>(async () => await client.NoopAsync(Ct));
    }

    [Fact]
    public async Task AStreamThatCannotSeekWithoutNulIsAppendedAsBefore()
    {
        (ImapClient client, ScriptedStream wire) = await Open("UIDPLUS", "A0001 OK done\r\n");
        await client.AppendAsync("box", [Item("unseekable", "abc"u8.ToArray())], Ct);
        Assert.Equal("A0001 APPEND box {3+}\r\nabc\r\n", wire.SentText);
    }
}
