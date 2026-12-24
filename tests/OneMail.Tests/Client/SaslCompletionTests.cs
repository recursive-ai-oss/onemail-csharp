using System.Buffers;
using System.Net.Security;
using System.Text;
using RecursiveAI.OneMail.Client.Imap;
using RecursiveAI.OneMail.Client.Imap.Protocol;
using RecursiveAI.OneMail.Client.Pop3;
using RecursiveAI.OneMail.Client.Pop3.Protocol;
using RecursiveAI.OneMail.Client.Protocol;
using RecursiveAI.OneMail.Client.Sasl;
using RecursiveAI.OneMail.Client.Smtp;
using RecursiveAI.OneMail.Client.Smtp.Protocol;

namespace RecursiveAI.OneMail.Tests.Client;

/// <summary>A success reply counts only when the mechanism's exchange has ended (RFC 4752 §3.1, RFC 5802 §5), in each order of messages.</summary>
public class SaslCompletionTests
{
    public enum Protocol { Smtp, Imap, Pop3 }

    public static TheoryData<Protocol> Protocols => new(Protocol.Smtp, Protocol.Imap, Protocol.Pop3);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static ProtocolConnectionOptions Insecure => new() { AllowInsecureAuthentication = true };

    // Stands for the platform's Kerberos context: established after `rounds` tokens; wrapping is the identity function.
    private sealed class FakeContext(int rounds) : SaslNegotiate.ISecurityContext
    {
        private int _calls;

        public bool IsAuthenticated => _calls >= rounds;

        public byte[]? GetOutgoingBlob(ReadOnlySpan<byte> incoming, out NegotiateAuthenticationStatusCode status)
        {
            _calls++;
            status = IsAuthenticated ? NegotiateAuthenticationStatusCode.Completed : NegotiateAuthenticationStatusCode.ContinueNeeded;
            return _calls == 1 ? "tok"u8.ToArray() : null;
        }

        public NegotiateAuthenticationStatusCode Unwrap(ReadOnlySpan<byte> input, IBufferWriter<byte> output)
        {
            output.Write(input);
            return NegotiateAuthenticationStatusCode.Completed;
        }

        public NegotiateAuthenticationStatusCode Wrap(ReadOnlySpan<byte> input, IBufferWriter<byte> output) => Unwrap(input, output);

        public void Dispose() { }
    }

    private static SaslNegotiate Gssapi(int rounds, string? authzid = "shared")
    {
        SaslNegotiate m = SaslNegotiate.Gssapi("imap/mail.example.test", authorizationId: authzid);
        m.CreateContext = _ => new FakeContext(rounds);
        return m;
    }

    private static readonly string Layers = Convert.ToBase64String([1, 0, 0, 0]);

    private static string Sent(string text) => Convert.ToBase64String([1, 0, 0, 0, .. Encoding.UTF8.GetBytes(text)]);

    private static string B64(string text) => Convert.ToBase64String(Encoding.UTF8.GetBytes(text));

    // Runs AUTH against a server that sends the given challenges and then one outcome.
    private static async Task<(bool Ok, ScriptedStream Wire, ProtocolConnection Connection)> Run(Protocol protocol, SaslMechanism m, bool success, params string[] challenges)
    {
        string script = protocol switch
        {
            Protocol.Smtp => string.Concat(challenges.Select(c => "334 " + c + "\r\n")) + (success ? "235 2.7.0 ok\r\n" : "535 5.7.8 no\r\n"),
            Protocol.Imap => "* OK [CAPABILITY IMAP4rev1 SASL-IR] hi\r\n" + string.Concat(challenges.Select(c => "+ " + c + "\r\n"))
                + (success ? "A0001 OK done\r\n" : "A0001 NO no\r\n"),
            _ => string.Concat(challenges.Select(c => "+ " + c + "\r\n")) + (success ? "+OK in\r\n" : "-ERR no\r\n"),
        };
        (ProtocolConnection c, ScriptedStream wire) = ClientTestSupport.Scripted(script, Insecure);
        switch (protocol)
        {
            case Protocol.Smtp:
                return ((await new SmtpRawConnection(c).AuthenticateAsync(m, Ct)).Code == 235, wire, c);
            case Protocol.Imap:
                var imap = new ImapRawConnection(c);
                await imap.ReadGreetingAsync(Ct);
                return ((await imap.AuthenticateAsync(m, Ct)).IsOk, wire, c);
            default:
                return ((await new Pop3RawConnection(c).AuthenticateAsync(m, Ct)).IsOk, wire, c);
        }
    }

    private static async Task Rejected(Protocol protocol, SaslMechanism m, params string[] challenges)
    {
        SaslException e = await Assert.ThrowsAsync<SaslException>(() => Run(protocol, m, true, challenges));
        Assert.Contains("reported success before", e.Message, StringComparison.Ordinal);
    }

    [Theory]
    [MemberData(nameof(Protocols))]
    public async Task GssapiSendsTheIdentityBeforeSuccessCounts(Protocol protocol)
    {
        // Two rounds (mutual authentication), then the security-layer message.
        (bool ok, ScriptedStream wire, _) = await Run(protocol, Gssapi(2), true, B64("srv"), Layers);
        Assert.True(ok);
        Assert.EndsWith(Sent("shared") + "\r\n", wire.SentText, StringComparison.Ordinal);

        // The context is established by the first token: the security-layer message comes first.
        (ok, wire, _) = await Run(protocol, Gssapi(1), true, Layers);
        Assert.True(ok);
        Assert.EndsWith(Sent("shared") + "\r\n", wire.SentText, StringComparison.Ordinal);

        // No identity asked for: the exchange is the same.
        (ok, wire, _) = await Run(protocol, Gssapi(2, authzid: null), true, B64("srv"), Layers);
        Assert.True(ok);
        Assert.EndsWith(Sent("") + "\r\n", wire.SentText, StringComparison.Ordinal);
    }

    [Theory]
    [MemberData(nameof(Protocols))]
    public async Task GssapiRejectsSuccessBeforeTheSecurityLayerMessage(Protocol protocol)
    {
        await Rejected(protocol, Gssapi(2));                  // on the initial response, context not established
        await Rejected(protocol, Gssapi(2), B64("srv"));      // after the context is established
        await Rejected(protocol, Gssapi(1));                  // established at once, no security-layer message
        await Rejected(protocol, Gssapi(2, authzid: null), B64("srv"));
    }

    [Fact]
    public async Task AnEarlySuccessClosesTheConnection()
    {
        (ProtocolConnection c, _) = ClientTestSupport.Scripted("235 2.7.0 ok\r\n250 ok\r\n", Insecure);
        var smtp = new SmtpRawConnection(c);
        await Assert.ThrowsAsync<SaslException>(async () => await smtp.AuthenticateAsync(Gssapi(2), Ct));
        await Assert.ThrowsAsync<MailConnectionClosedException>(async () => await smtp.CommandAsync("NOOP", null, Ct));
    }

    [Theory]
    [MemberData(nameof(Protocols))]
    public async Task GssapiFailureRepliesAreReportedAsUsual(Protocol protocol)
    {
        Assert.False((await Run(protocol, Gssapi(2), false)).Ok);
        Assert.False((await Run(protocol, Gssapi(2), false, B64("srv"))).Ok);
        Assert.False((await Run(protocol, Gssapi(2), false, B64("srv"), Layers)).Ok);
    }

    [Theory]
    [MemberData(nameof(Protocols))]
    public async Task GssapiRefusesAChallengeAfterItsAnswer(Protocol protocol) =>
        await Assert.ThrowsAsync<SaslException>(() => Run(protocol, Gssapi(1), true, Layers, Layers));

    [Theory]
    [MemberData(nameof(Protocols))]
    public async Task AReusedMechanismDoesNotCountAnEarlierExchange(Protocol protocol)
    {
        SaslNegotiate m = Gssapi(1);
        Assert.True((await Run(protocol, m, true, Layers)).Ok);
        await Rejected(protocol, m);
    }

    private static SaslScram Scram() => new(ScramHash.Sha256, "user", "pencil", nonce: "rOprNGfwEbeRWgbNEkqO");

    // RFC 7677 §3.
    private static readonly string ServerFirst = B64("r=rOprNGfwEbeRWgbNEkqO%hvYDpWUa2RaTCAfuxFIlj)hNlF$k0,s=W22ZaJ0SNY7soEsUEjb6gQ==,i=4096");
    private static readonly string ServerFinal = B64("v=6rriTRBi23WpRR/wtup+mMhUZUn/dB5nLTJRsjl95G4=");

    [Theory]
    [MemberData(nameof(Protocols))]
    public async Task ScramSuccessCountsOnlyAfterTheServersSignature(Protocol protocol)
    {
        Assert.True((await Run(protocol, Scram(), true, ServerFirst, ServerFinal)).Ok);
        await Rejected(protocol, Scram());
        await Rejected(protocol, Scram(), ServerFirst);
        Assert.False((await Run(protocol, Scram(), false, ServerFirst)).Ok);
    }

    [Fact]
    public async Task SmtpClientDoesNotSignInOnAnEarlySuccess()
    {
        using var server = new FakeSmtpServer("AUTH SCRAM-SHA-256") { AuthReply = "235 2.7.0 ok" };
        var options = new SmtpClientOptions
        {
            Host = "127.0.0.1",
            Port = server.Port,
            Security = SmtpSecurity.None,
            Credentials = new SaslCredentials { UserName = "user", Password = "pencil", AllowInsecure = true },
        };
        SmtpAuthenticationException e = await Assert.ThrowsAsync<SmtpAuthenticationException>(async () => await SmtpClient.ConnectAsync(options, Ct));
        Assert.IsType<SaslException>(e.InnerException);
    }

    [Fact]
    public async Task ImapAndPop3ClientsDoNotSignInOnAnEarlySuccess()
    {
        (ProtocolConnection c, _) = ClientTestSupport.Scripted("* OK [CAPABILITY IMAP4rev1 SASL-IR AUTH=GSSAPI] hi\r\nA0001 OK done\r\n", Insecure);
        await using (ImapClient imap = await ImapClient.FromConnectionAsync(c, new ImapClientOptions { StartTls = ImapStartTlsMode.Never }, Ct))
        {
            await Assert.ThrowsAsync<SaslException>(async () => await imap.AuthenticateAsync(Gssapi(2), Ct));
            Assert.False(imap.IsAuthenticated);
        }

        (c, _) = ClientTestSupport.Scripted("+OK hi\r\n+OK\r\nSASL GSSAPI\r\n.\r\n+OK in\r\n", Insecure);
        await using Pop3Client pop = await Pop3Client.ConnectAsync(c, new Pop3ClientOptions { StartTls = Pop3StartTlsMode.Never }, Ct);
        await Assert.ThrowsAsync<SaslException>(async () => await pop.AuthenticateAsync(Gssapi(2), Ct));
        Assert.False(pop.IsAuthenticated);
    }
}
