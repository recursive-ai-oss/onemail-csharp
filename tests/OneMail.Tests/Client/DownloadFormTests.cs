using System.Text;
using RecursiveAI.OneMail.Client.Imap;
using RecursiveAI.OneMail.Client.Imap.Protocol;
using RecursiveAI.OneMail.Client.Pop3;
using RecursiveAI.OneMail.Client.Protocol;
using RecursiveAI.OneMail.Mime;

namespace RecursiveAI.OneMail.Tests.Client;

// Every form a server may answer a download with: the bytes arrive, or the call fails. It never succeeds with nothing.
public class DownloadFormTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static readonly ProtocolConnectionOptions Insecure = new() { AllowInsecureAuthentication = true };

    private static async Task<ImapClient> OpenAsync(string rest)
    {
        (ProtocolConnection conn, _) = ClientTestSupport.Scripted(
            "* PREAUTH [CAPABILITY IMAP4rev1 BINARY] ready\r\n" + rest, Insecure);
        return await ImapClient.FromConnectionAsync(conn, cancellationToken: Ct);
    }

    private static string Fetch(string items) => "* 1 FETCH (" + items + ")\r\nA0001 OK done\r\n";

    [Theory]
    [InlineData("UID 7 BODY[] \"tiny\"", "tiny")]
    [InlineData("BODY[] \"tiny\" UID 7", "tiny")]
    [InlineData("UID 7 BODY[] \"a \\\"b\\\" \\\\c\"", "a \"b\" \\c")]
    [InlineData("UID 7 BODY[] \"\"", "")]
    [InlineData("UID 7 BODY[] {4}\r\ntiny", "tiny")]
    [InlineData("UID 7 BODY[] {4+}\r\ntiny", "tiny")]
    [InlineData("UID 7 BODY[]  {4}\r\ntiny", "tiny")]
    [InlineData("UID 7 body[] {4}\r\ntiny", "tiny")]
    public async Task DownloadDeliversEveryStringForm(string items, string expected)
    {
        ImapClient c = await OpenAsync(Fetch(items));
        var sink = new MemoryStream();
        Assert.Equal(expected.Length, await c.DownloadAsync(7, "", sink, cancellationToken: Ct));
        Assert.Equal(expected, Encoding.ASCII.GetString(sink.ToArray()));
    }

    [Theory]
    [InlineData("1", "UID 7 BODY[1]<0> \"tiny\"")]
    [InlineData("1", "UID 7 BODY[1]<0> {4}\r\ntiny")]
    [InlineData("HEADER.FIELDS (FROM)", "UID 7 BODY[HEADER.FIELDS (\"From\")] \"tiny\"")]
    public async Task DownloadMatchesPartialAndFieldSections(string section, string items)
    {
        ImapClient c = await OpenAsync(Fetch(items));
        var sink = new MemoryStream();
        Assert.Equal(4, await c.DownloadAsync(7, section, sink, offset: 0, count: 4, cancellationToken: Ct));
        Assert.Equal("tiny", Encoding.ASCII.GetString(sink.ToArray()));
    }

    [Theory]
    [InlineData("BINARY[1] \"tiny\"")]
    [InlineData("BINARY[1] {4}\r\ntiny")]
    [InlineData("BINARY[1] ~{4}\r\ntiny")]
    public async Task DownloadBinaryDeliversEveryStringForm(string item)
    {
        ImapClient c = await OpenAsync(Fetch("UID 7 " + item));
        var sink = new MemoryStream();
        Assert.Equal(4, await c.DownloadBinaryAsync(7, "1", sink, Ct));
        Assert.Equal("tiny", Encoding.ASCII.GetString(sink.ToArray()));
    }

    [Theory]
    [InlineData("A0001 OK nothing\r\n")]
    [InlineData("* 1 FETCH (UID 7 BODY[] NIL)\r\nA0001 OK done\r\n")]
    [InlineData("* 2 FETCH (FLAGS (\\Seen))\r\nA0001 OK done\r\n")]
    public async Task NoMessageOrNilIsMinusOne(string script)
    {
        ImapClient c = await OpenAsync(script);
        var sink = new MemoryStream();
        Assert.Equal(-1, await c.DownloadAsync(7, "", sink, cancellationToken: Ct));
        Assert.Equal(0, sink.Length);
    }

    public static TheoryData<string> Unreadable => new()
    {
        "UID 7 BODY[] tiny",
        "UID 7 BODY[] (\"tiny\")",
        "UID 7 BODY[] \"tiny",
        "UID 7 BODY[] {4} \r\ntiny",
        "UID 7 BODY[] {-4}",
        "UID 7 BODY[]",
        "UID 7",
        "UID 7 BODY[TEXT] \"tiny\"",
        "UID 7 BODY[TEXT] {4}\r\ntiny",
        "UID 7 RFC822 \"tiny\"",
        "UID 7 BODY[] \"one\" BODY[] \"two\"",
        "UID 7 BODY[] {3}\r\none BODY[] {3}\r\ntwo",
    };

    [Theory]
    [MemberData(nameof(Unreadable))]
    public async Task DownloadFailsOnWhatItCannotRead(string items)
    {
        ImapClient c = await OpenAsync(Fetch(items) + "A0002 OK noop\r\n");
        await Assert.ThrowsAsync<MailProtocolViolationException>(async () => await c.DownloadAsync(7, "", new MemoryStream(), cancellationToken: Ct));
        // The response was read to its end: the session is still usable.
        await c.NoopAsync(Ct);
    }

    [Fact]
    public async Task DownloadFailsOnAFetchWithoutAList()
    {
        ImapClient c = await OpenAsync("* 1 FETCH BODY[] \"tiny\"\r\nA0001 OK done\r\n");
        await Assert.ThrowsAsync<MailProtocolViolationException>(async () => await c.DownloadAsync(7, "", new MemoryStream(), cancellationToken: Ct));
    }

    [Theory]
    [InlineData("UID 7 BODY[] {40}\r\ntiny")]
    [InlineData("UID 7 BODY[] {4}\r\ntiny")]
    public async Task ACutOffResponseFails(string cut)
    {
        ImapClient c = await OpenAsync("* 1 FETCH (" + cut);
        await Assert.ThrowsAsync<MailConnectionClosedException>(async () => await c.DownloadAsync(7, "", new MemoryStream(), cancellationToken: Ct));
    }

    [Theory]
    [InlineData("BODY[] \"Subject: x\"")]
    [InlineData("BODY[] {10}\r\nSubject: x")]
    public async Task GetMessageReadsEveryStringForm(string item)
    {
        ImapClient c = await OpenAsync(Fetch("UID 7 " + item));
        MimeEntity? m = await c.GetMessageAsync(7, cancellationToken: Ct);
        Assert.Equal("x", m!.Headers.GetFirst("Subject")!.Value.Trim());
    }

    [Fact]
    public async Task GetMessageIsNullForNilAndFailsOnAnUnreadableForm()
    {
        ImapClient c = await OpenAsync(Fetch("UID 7 BODY[] NIL"));
        Assert.Null(await c.GetMessageAsync(7, cancellationToken: Ct));
        ImapClient d = await OpenAsync(Fetch("UID 7 BODY[] tiny"));
        await Assert.ThrowsAsync<MailProtocolViolationException>(async () => await d.GetMessageAsync(7, cancellationToken: Ct));
    }

    [Theory]
    [InlineData("BODY[] \"tiny\"", "tiny")]
    [InlineData("BODY[] {4}\r\ntiny", "tiny")]
    [InlineData("BODY[] NIL", "")]
    public async Task FetchReadsEveryStringForm(string item, string expected)
    {
        ImapClient c = await OpenAsync(Fetch("UID 7 " + item));
        ImapMessage m = Assert.Single(c.Fetch(ImapSet.Of(7), new ImapFetchQuery { Source = true }, uid: true));
        Assert.Equal(expected, Encoding.ASCII.GetString(m.Source.Span));
    }

    [Theory]
    [InlineData("* 1 FETCH (UID 7 BODY[] tiny)")]
    [InlineData("* 1 FETCH (UID 7 BODY[] (\"tiny\"))")]
    [InlineData("* 1 FETCH (UID 7 BODY[] \"tiny)")]
    [InlineData("* 1 FETCH BODY[] \"tiny\"")]
    public async Task FetchFailsOnWhatItCannotRead(string response)
    {
        ImapClient c = await OpenAsync(response + "\r\nA0001 OK done\r\nA0002 OK noop\r\n");
        Assert.Throws<MailProtocolViolationException>(() => c.Fetch(ImapSet.Of(7), new ImapFetchQuery { Source = true }, uid: true));
        await c.NoopAsync(Ct);
    }

    // POP3 RETR and TOP: a multi-line body ends with a lone period, so a cut or refused one cannot pass for a message.
    [Theory]
    [InlineData("-ERR no\r\n")]
    [InlineData("+ \r\n")]
    [InlineData("tiny\r\n")]
    [InlineData("+OKtiny\r\n")]
    [InlineData("")]
    [InlineData("+OK\r\n")]
    [InlineData("+OK\r\ntiny\r\n")]
    [InlineData("+OK\r\ntiny")]
    public async Task Pop3RetrieveAndTopFailWithoutACompleteBody(string reply)
    {
        foreach (bool top in new[] { false, true })
        {
            (ProtocolConnection conn, _) = ClientTestSupport.Scripted("+OK hi\r\n+OK\r\n.\r\n" + reply, Insecure);
            await using Pop3Client c = await Pop3Client.ConnectAsync(conn, new Pop3ClientOptions { StartTls = Pop3StartTlsMode.Never }, Ct);
            Exception? e = await Record.ExceptionAsync(async () =>
            {
                if (top)
                {
                    await c.GetTopAsync(1, cancellationToken: Ct);
                }
                else
                {
                    await c.RetrieveAsync(1, new MemoryStream(), Ct);
                }
            });
            Assert.IsAssignableFrom<MailProtocolException>(e);
        }
    }
}
