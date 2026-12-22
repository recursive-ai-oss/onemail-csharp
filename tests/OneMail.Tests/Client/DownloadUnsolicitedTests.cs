using System.Text;
using RecursiveAI.OneMail.Client.Imap;

namespace RecursiveAI.OneMail.Tests.Client;

public class DownloadUnsolicitedTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    // A server may report something else about the message in a FETCH response of its own (RFC 9051 section 7.5.2); the section has still arrived.
    [Theory]
    [InlineData("* 1 FETCH (UID 7 BODY[] {4}\r\ntiny)\r\n* 1 FETCH (UID 7)\r\n")]
    [InlineData("* 1 FETCH (UID 7)\r\n* 1 FETCH (UID 7 BODY[] {4}\r\ntiny)\r\n")]
    [InlineData("* 1 FETCH (UID 7 BODY[] \"tiny\")\r\n* 1 FETCH (UID 7 X-GM-LABELS (a))\r\n")]
    [InlineData("* 1 FETCH (UID 7 X-GM-LABELS (a))\r\n* 1 FETCH (UID 7 BODY[] \"tiny\")\r\n")]
    public async Task ASectionDeliveredInOneResponseIsNotUndoneByAnother(string responses)
    {
        (var conn, _) = ClientTestSupport.Scripted("* PREAUTH [CAPABILITY IMAP4rev1] ready\r\n" + responses + "A0001 OK done\r\n");
        ImapClient client = await ImapClient.FromConnectionAsync(conn, cancellationToken: Ct);
        var sink = new MemoryStream();
        Assert.Equal(4, await client.DownloadAsync(7, "", sink, cancellationToken: Ct));
        Assert.Equal("tiny", Encoding.ASCII.GetString(sink.ToArray()));
    }

    [Theory]
    [InlineData("* 1 FETCH (UID 7 BODY[] NIL)\r\n* 1 FETCH (UID 7)\r\n")]
    [InlineData("* 1 FETCH (UID 7)\r\n* 1 FETCH (UID 7 BODY[] NIL)\r\n")]
    public async Task ANilAnswerCountsBesideAResponseWithoutTheSection(string responses)
    {
        (var conn, _) = ClientTestSupport.Scripted("* PREAUTH [CAPABILITY IMAP4rev1] ready\r\n" + responses + "A0001 OK done\r\n");
        ImapClient client = await ImapClient.FromConnectionAsync(conn, cancellationToken: Ct);
        Assert.Equal(-1, await client.DownloadAsync(7, "", new MemoryStream(), cancellationToken: Ct));
    }

    [Theory]
    [InlineData("* 1 FETCH (UID 7)\r\n* 1 FETCH (UID 7 BODY[] {10}\r\nSubject: x)\r\n")]
    [InlineData("* 1 FETCH (UID 7 BODY[] \"Subject: x\")\r\n* 1 FETCH (UID 7)\r\n")]
    public async Task GetMessageIgnoresAResponseWithoutTheSection(string responses)
    {
        (var conn, _) = ClientTestSupport.Scripted("* PREAUTH [CAPABILITY IMAP4rev1] ready\r\n" + responses + "A0001 OK done\r\n");
        ImapClient client = await ImapClient.FromConnectionAsync(conn, cancellationToken: Ct);
        var message = await client.GetMessageAsync(7, cancellationToken: Ct);
        Assert.Equal("x", message!.Headers.GetFirst("Subject")!.Value.Trim());
    }
}
