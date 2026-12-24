using RecursiveAI.OneMail.Client.Imap;
using RecursiveAI.OneMail.Client.Protocol;

namespace RecursiveAI.OneMail.Tests.Client;

/// <summary>A call that needs an extension the server did not announce throws before anything is sent.</summary>
public class ImapCapabilityTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static async Task<(ImapClient Client, ScriptedStream Wire)> Open(string capabilities, string replies = "")
    {
        (ProtocolConnection c, ScriptedStream s) = ClientTestSupport.Scripted("* PREAUTH [CAPABILITY IMAP4rev1 " + capabilities + "] ready\r\n" + replies);
        return (await ImapClient.FromConnectionAsync(c, new ImapClientOptions { StartTls = ImapStartTlsMode.Never }, Ct), s);
    }

    private static async Task Fetch(ImapClient c, ImapFetchQuery q)
    {
        await foreach (ImapMessage _ in c.FetchAsync(ImapSet.Of(1), q, cancellationToken: Ct))
        {
        }
    }

    public static TheoryData<string> Calls => new(Cases.Keys.ToArray());

    private static readonly Dictionary<string, (string Capability, Func<ImapClient, Task> Call)> Cases = new()
    {
        ["store unchangedsince"] = ("CONDSTORE", async c => await c.StoreAsync(ImapSet.Of(1), ImapStoreMode.Add, ["$x"], unchangedSince: 1, cancellationToken: Ct)),
        ["fetch changedsince"] = ("CONDSTORE", c => Fetch(c, new ImapFetchQuery { Flags = true, ChangedSince = 1 })),
        ["fetch modseq"] = ("CONDSTORE", c => Fetch(c, new ImapFetchQuery { ModSeq = true })),
        ["fetch vanished"] = ("QRESYNC", c => Fetch(c, new ImapFetchQuery { ChangedSince = 1, Vanished = true })),
        ["fetch objectids"] = ("OBJECTID", c => Fetch(c, new ImapFetchQuery { ObjectIds = true })),
        ["fetch binary"] = ("BINARY", c => Fetch(c, new ImapFetchQuery { Sections = [new ImapSectionRequest("1", Binary: true)] })),
        ["download binary"] = ("BINARY", async c => await c.DownloadBinaryAsync(1, "1", Stream.Null, Ct)),
        ["search modseq"] = ("CONDSTORE", async c => await c.SearchAsync(ImapSearch.ModSeq(1).Not(), cancellationToken: Ct)),
        ["search modseq or"] = ("CONDSTORE", async c => await c.SearchAsync(ImapSearch.Seen.Or(ImapSearch.Seen.And(ImapSearch.ModSeq(1))), cancellationToken: Ct)),
        ["status highestmodseq"] = ("CONDSTORE", async c => await c.StatusAsync("x", ImapStatusItems.HighestModSeq, Ct)),
        ["status size"] = ("STATUS=SIZE", async c => await c.StatusAsync("x", ImapStatusItems.Size, Ct)),
        ["status appendlimit"] = ("APPENDLIMIT", async c => await c.StatusAsync("x", ImapStatusItems.AppendLimit, Ct)),
        ["status deleted"] = ("IMAP4rev2", async c => await c.StatusAsync("x", ImapStatusItems.Deleted, Ct)),
        ["compress"] = ("COMPRESS=DEFLATE", async c => await c.CompressAsync(Ct)),
        ["id"] = ("ID", async c => await c.IdAsync(cancellationToken: Ct)),
        ["namespace"] = ("NAMESPACE", async c => await c.NamespaceAsync(Ct)),
    };

    [Theory]
    [MemberData(nameof(Calls))]
    public async Task AMissingCapabilityThrowsBeforeAnythingIsSent(string name)
    {
        (string capability, Func<ImapClient, Task> call) = Cases[name];
        (ImapClient client, ScriptedStream wire) = await Open(name == "fetch vanished" ? "CONDSTORE" : "UNSELECT");
        NotSupportedException e = await Assert.ThrowsAsync<NotSupportedException>(() => call(client));
        Assert.Contains(capability, e.Message, StringComparison.Ordinal);
        Assert.Equal("", wire.SentText);
    }

    [Fact]
    public async Task ListAsksForNoStatusItemTheServerLacks()
    {
        (ImapClient client, ScriptedStream wire) = await Open("LIST-EXTENDED LIST-STATUS");
        await Assert.ThrowsAsync<NotSupportedException>(async () => await client.ListAsync(options: new ImapListOptions { Status = ImapStatusItems.Size }, cancellationToken: Ct));
        Assert.Equal("", wire.SentText);
    }

    [Theory]
    [InlineData("QRESYNC", "status highestmodseq")]
    [InlineData("IMAP4rev2", "namespace")]
    [InlineData("IMAP4rev2", "status size")]
    [InlineData("APPENDLIMIT=1000", "status appendlimit")]
    [InlineData("QUOTA=RES-MESSAGE", "status deleted")]
    public async Task ACapabilityThatIncludesTheFeatureIsEnough(string capability, string name)
    {
        (ImapClient client, ScriptedStream wire) = await Open(capability, "A0001 OK done\r\n");
        await Cases[name].Call(client);
        Assert.StartsWith("A0001 ", wire.SentText, StringComparison.Ordinal);
    }
}
