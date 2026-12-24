using System.Text;
using RecursiveAI.OneMail.Client.Imap;
using RecursiveAI.OneMail.Client.Protocol;

namespace RecursiveAI.OneMail.Tests.Client;

/// <summary>Arguments IMAP cannot carry are refused before anything is sent (RFC 9051 §9).</summary>
public class ImapArgumentTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static async Task<(ImapClient Client, ScriptedStream Wire)> Open(string capabilities, string replies = "")
    {
        (ProtocolConnection c, ScriptedStream s) = ClientTestSupport.Scripted("* PREAUTH [CAPABILITY IMAP4rev1 " + capabilities + "] ready\r\n" + replies);
        return (await ImapClient.FromConnectionAsync(c, new ImapClientOptions { StartTls = ImapStartTlsMode.Never }, Ct), s);
    }

    [Theory]
    [InlineData("UIDPLUS", false)]
    [InlineData("UIDPLUS", true)]
    [InlineData("MULTIAPPEND", false)]
    public async Task AppendRefusesNulWithoutBinary(string capability, bool stream)
    {
        (ImapClient client, ScriptedStream wire) = await Open(capability);
        ImapAppendItem bad = stream ? new ImapAppendItem(new MemoryStream("a\0b"u8.ToArray()), 3) : new ImapAppendItem("a\0b"u8.ToArray());
        await Assert.ThrowsAsync<ArgumentException>(async () => await client.AppendAsync("box", [new ImapAppendItem("fine"u8.ToArray()), bad], Ct));
        Assert.Equal("", wire.SentText);
    }

    // The stream is looked through and put back: what is sent is the whole of it, and only the stated length.
    [Fact]
    public async Task AppendSendsAStreamWithoutNulAsBefore()
    {
        (ImapClient client, ScriptedStream wire) = await Open("LITERAL+", "A0001 OK done\r\n");
        var stream = new MemoryStream(Encoding.ASCII.GetBytes("skipabc\0")) { Position = 4 };
        await client.AppendAsync("box", stream, 3, cancellationToken: Ct);
        Assert.EndsWith("{3+}\r\nabc\r\n", wire.SentText, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("a\r\nx9 DELETE INBOX")]
    [InlineData("a\n")]
    [InlineData("two words")]
    [InlineData("\\Seen")]
    [InlineData("")]
    public void AKeywordIsAnAtom(string keyword)
    {
        Assert.Throws<ArgumentException>(() => ImapSearch.Keyword(keyword));
        Assert.Throws<ArgumentException>(() => ImapSearch.Unkeyword(keyword));
    }

    [Fact]
    public async Task AnOrdinaryKeywordIsSearchedAsBefore()
    {
        (ImapClient client, ScriptedStream wire) = await Open("", "A0001 OK done\r\n");
        await client.SearchAsync(ImapSearch.Keyword("$Forwarded").And(ImapSearch.Unkeyword("NonJunk")), cancellationToken: Ct);
        Assert.Equal("A0001 SEARCH KEYWORD $Forwarded UNKEYWORD NonJunk\r\n", wire.SentText);
    }
}
