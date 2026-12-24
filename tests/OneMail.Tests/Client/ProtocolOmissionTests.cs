using RecursiveAI.OneMail.Client.Imap;
using RecursiveAI.OneMail.Client.Pop3;
using RecursiveAI.OneMail.Client.Pop3.Protocol;
using RecursiveAI.OneMail.Client.Protocol;

namespace RecursiveAI.OneMail.Tests.Client;

/// <summary>What a reader could not take in is reported: a skipped IMAP literal, an unreadable POP3 listing line.</summary>
public class ProtocolOmissionTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task ASkippedLiteralIsADefectOfTheMessageData()
    {
        ProtocolConnectionOptions options = new() { Limits = new ProtocolLimits { MaxBufferedLiteral = 8 } };
        (ProtocolConnection c, _) = ClientTestSupport.Scripted(
            "* PREAUTH [CAPABILITY IMAP4rev1] ready\r\n* 1 FETCH (BODY[] {20}\r\n01234567890123456789 UID 7)\r\nA0001 OK done\r\n", options);
        await using ImapClient imap = await ImapClient.FromConnectionAsync(c, new ImapClientOptions { StartTls = ImapStartTlsMode.Never }, Ct);
        List<ImapMessage> got = [];
        await foreach (ImapMessage m in imap.FetchAsync(ImapSet.Of(1), new ImapFetchQuery { Source = true }, cancellationToken: Ct))
        {
            got.Add(m);
        }

        ImapMessage only = Assert.Single(got);
        Assert.Contains(only.Data.Defects, d => d.Kind == ProtocolDefectKind.LiteralSkipped);
    }

    private const string Listing = "+OK\r\n1 120 extra words\r\nnonsense\r\n\r\nx 5\r\n2 200\r\n.\r\n";

    [Fact]
    public async Task RawListReportsTheLinesItCouldNotRead()
    {
        (ProtocolConnection c, _) = ClientTestSupport.Scripted(Listing);
        (Pop3Response r, IReadOnlyList<Pop3ListEntry> entries) = await new Pop3RawConnection(c).ListAsync(false, Ct);
        Assert.Equal([1, 2], entries.Select(e => e.Number));
        ProtocolDefect defect = Assert.Single(r.Defects);
        Assert.Equal(ProtocolDefectKind.Malformed, defect.Kind);
        Assert.StartsWith("2 line(s)", defect.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ClientListingThrowsRatherThanComingUpShort(bool uidl)
    {
        (ProtocolConnection c, _) = ClientTestSupport.Scripted("+OK hi\r\n+OK\r\nUIDL\r\n.\r\n" + Listing);
        await using Pop3Client pop = await Pop3Client.ConnectAsync(c, new Pop3ClientOptions { StartTls = Pop3StartTlsMode.Never }, Ct);
        await Assert.ThrowsAsync<MailProtocolViolationException>(async () => _ = uidl ? await pop.UidlAsync(Ct) : await pop.ListAsync(Ct));
    }

    [Fact]
    public async Task TextAfterTheSizeIsNotPartOfIt()
    {
        (ProtocolConnection c, _) = ClientTestSupport.Scripted("+OK hi\r\n+OK\r\nUIDL\r\n.\r\n+OK\r\n1 120 extra words\r\n\r\n.\r\n");
        await using Pop3Client pop = await Pop3Client.ConnectAsync(c, new Pop3ClientOptions { StartTls = Pop3StartTlsMode.Never }, Ct);
        Assert.Equal(120, Assert.Single(await pop.ListAsync(Ct)).Size);
    }
}
