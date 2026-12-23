using System.Net;
using System.Text;
using RecursiveAI.OneMail.Client.Imap;
using RecursiveAI.OneMail.Client.Pop3;
using RecursiveAI.OneMail.Client.Protocol;
using RecursiveAI.OneMail.Client.Sasl;
using RecursiveAI.OneMail.Client.Smtp;

namespace RecursiveAI.OneMail.Tests.Client;

/// <summary>What happens to <see cref="SaslCredentials.AuthorizationId"/>: selection, then each protocol's client.</summary>
public class SaslAuthorizationIdTests
{
    private static readonly string[] Everything =
        ["SCRAM-SHA-256", "SCRAM-SHA-1", "OAUTHBEARER", "XOAUTH2", "GSSAPI", "GSS-SPNEGO", "NTLM", "CRAM-MD5", "PLAIN", "LOGIN"];

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static ProtocolConnectionOptions Insecure => new() { AllowInsecureAuthentication = true };

    private static SaslCredentials Creds(string? authzid, bool platform = false, NetworkCredential? platformCredential = null) => new()
    {
        UserName = "alice",
        Password = "pw",
        AccessToken = "tok",
        AuthorizationId = authzid,
        UsePlatformCredentials = platform,
        PlatformCredential = platformCredential,
        AllowInsecure = true,
    };

    private static IReadOnlyList<SaslMechanism> Select(IEnumerable<string> offered, SaslCredentials credentials)
    {
        (ProtocolConnection c, _) = ClientTestSupport.Scripted("");
        return SaslMechanisms.Select(offered, credentials, c, "smtp", "mail.example.test", 587);
    }

    private static string[] Names(SaslCredentials credentials) => Select(Everything, credentials).Select(m => m.Name).ToArray();

    private static string B64(string text) => Convert.ToBase64String(Encoding.UTF8.GetBytes(text));

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("alice")]
    public void NoOtherIdentityLeavesEveryMechanismIn(string? authzid) => Assert.Equal(
        ["OAUTHBEARER", "XOAUTH2", "SCRAM-SHA-256", "SCRAM-SHA-1", "GSSAPI", "GSS-SPNEGO", "NTLM", "CRAM-MD5", "PLAIN", "LOGIN"],
        Names(Creds(authzid, platform: true)));

    [Theory]
    [InlineData("shared")]
    [InlineData("Alice")]
    public void AnotherIdentityKeepsOnlyMechanismsThatSendIt(string authzid)
    {
        Assert.Equal(["OAUTHBEARER", "SCRAM-SHA-256", "SCRAM-SHA-1", "GSSAPI", "PLAIN"], Names(Creds(authzid, platform: true)));
        IReadOnlyList<SaslMechanism> found = Select(Everything, Creds(authzid));
        string First(string name) => Encoding.UTF8.GetString(found.Single(m => m.Name == name).GetInitialResponse()!);
        Assert.StartsWith("n,a=" + authzid + ",\u0001host=", First("OAUTHBEARER"), StringComparison.Ordinal);
        Assert.StartsWith("n,a=" + authzid + ",n=alice,", First("SCRAM-SHA-256"), StringComparison.Ordinal);
        Assert.Equal(authzid + "\0alice\0pw", First("PLAIN"));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    public void WithoutAnIdentityTheMessagesNameTheUserOnly(string? authzid)
    {
        IReadOnlyList<SaslMechanism> found = Select(Everything, Creds(authzid));
        string First(string name) => Encoding.UTF8.GetString(found.Single(m => m.Name == name).GetInitialResponse()!);
        Assert.StartsWith("n,a=alice,", First("OAUTHBEARER"), StringComparison.Ordinal);
        Assert.StartsWith("n,,n=alice,", First("SCRAM-SHA-256"), StringComparison.Ordinal);
        Assert.Equal("\0alice\0pw", First("PLAIN"));
    }

    [Fact]
    public void SpnegoComparesWithThePlatformUser()
    {
        var own = new NetworkCredential("service", "pw");
        Assert.Contains("GSS-SPNEGO", Names(Creds("service", platform: true, platformCredential: own)));
        Assert.DoesNotContain("GSS-SPNEGO", Names(Creds("alice", platform: true, platformCredential: own)));
    }

    private static SmtpClientOptions Smtp(FakeSmtpServer server, string authzid) =>
        new() { Host = "127.0.0.1", Port = server.Port, Security = SmtpSecurity.None, Credentials = Creds(authzid) };

    [Theory]
    [InlineData("AUTH LOGIN CRAM-MD5 NTLM")]
    [InlineData("AUTH XOAUTH2")]
    public async Task SmtpFailsWithoutSigningInWhenNothingCanSendIt(string offer)
    {
        using var server = new FakeSmtpServer(offer) { AuthReply = "235 2.7.0 ok" };
        SmtpAuthenticationException e = await Assert.ThrowsAsync<SmtpAuthenticationException>(async () => await SmtpClient.ConnectAsync(Smtp(server, "shared"), Ct));
        Assert.Contains("SaslCredentials.AuthorizationId", e.Message, StringComparison.Ordinal);
        lock (server.Commands) { Assert.DoesNotContain(server.Commands, c => c.StartsWith("AUTH", StringComparison.Ordinal)); }
    }

    [Fact]
    public async Task SmtpDoesNotFallBackAfterARefusedMechanism()
    {
        using var server = new FakeSmtpServer("AUTH SCRAM-SHA-256 NTLM CRAM-MD5 PLAIN LOGIN") { AuthReply = "504 5.5.4 not this one" };
        SmtpAuthenticationException e = await Assert.ThrowsAsync<SmtpAuthenticationException>(async () => await SmtpClient.ConnectAsync(Smtp(server, "shared"), Ct));
        Assert.Contains("SaslCredentials.AuthorizationId", e.Message, StringComparison.Ordinal);
        lock (server.Commands)
        {
            Assert.Equal(["SCRAM-SHA-256", "PLAIN"], server.Commands.Where(c => c.StartsWith("AUTH", StringComparison.Ordinal)).Select(c => c.Split(' ')[1]));
        }
    }

    private static async Task<(ImapClient Client, ScriptedStream Wire)> Imap(string script)
    {
        (ProtocolConnection c, ScriptedStream s) = ClientTestSupport.Scripted(script, Insecure);
        return (await ImapClient.FromConnectionAsync(c, new ImapClientOptions { StartTls = ImapStartTlsMode.Never }, Ct), s);
    }

    [Fact]
    public async Task ImapSendsTheIdentityOrNothing()
    {
        (ImapClient none, ScriptedStream quiet) = await Imap("* OK [CAPABILITY IMAP4rev1 SASL-IR AUTH=LOGIN AUTH=CRAM-MD5 AUTH=XOAUTH2] hi\r\n");
        NotSupportedException e = await Assert.ThrowsAsync<NotSupportedException>(async () =>
            await none.AuthenticateAsync(Select(["LOGIN", "CRAM-MD5", "XOAUTH2"], Creds("shared")), Ct));
        Assert.Contains("SaslCredentials.AuthorizationId", e.Message, StringComparison.Ordinal);
        Assert.Equal("", quiet.SentText);

        (ImapClient plain, ScriptedStream wire) = await Imap(
            "* OK [CAPABILITY IMAP4rev1 SASL-IR AUTH=CRAM-MD5 AUTH=PLAIN] hi\r\nA0001 OK [CAPABILITY IMAP4rev1] done\r\n");
        Assert.Equal("PLAIN", await plain.AuthenticateAsync(Select(["CRAM-MD5", "PLAIN"], Creds("shared")), Ct));
        Assert.Equal("A0001 AUTHENTICATE PLAIN " + B64("shared\0alice\0pw") + "\r\n", wire.SentText);
    }

    [Fact]
    public async Task Pop3SendsTheIdentityWithTheSelectedMechanism()
    {
        (ProtocolConnection c, ScriptedStream wire) = ClientTestSupport.Scripted(
            "+OK hi <1.2@h>\r\n+OK\r\nSASL LOGIN CRAM-MD5 PLAIN\r\nUSER\r\n.\r\n+OK in\r\n+OK\r\nUSER\r\n.\r\n", Insecure);
        await using Pop3Client pop = await Pop3Client.ConnectAsync(c, new Pop3ClientOptions { StartTls = Pop3StartTlsMode.Never }, Ct);
        SaslMechanism only = Assert.Single(Select(pop.Capabilities!.SaslMechanisms, Creds("shared")));
        await pop.AuthenticateAsync(only, Ct);
        Assert.Contains("AUTH PLAIN " + B64("shared\0alice\0pw") + "\r\n", wire.SentText, StringComparison.Ordinal);
        Assert.DoesNotContain("USER ", wire.SentText, StringComparison.Ordinal);
        Assert.DoesNotContain("APOP ", wire.SentText, StringComparison.Ordinal);
        Assert.Empty(Select(["LOGIN", "CRAM-MD5"], Creds("shared")));
    }
}
