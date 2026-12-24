using System.Buffers;
using System.Net.Security;
using System.Text;
using RecursiveAI.OneMail.Client.Imap;
using RecursiveAI.OneMail.Client.Imap.Protocol;
using RecursiveAI.OneMail.Client.Pop3.Protocol;
using RecursiveAI.OneMail.Client.Protocol;
using RecursiveAI.OneMail.Client.Sasl;
using RecursiveAI.OneMail.Client.Smtp.Protocol;

namespace RecursiveAI.OneMail.Tests.Client;

/// <summary>
/// GSS-SPNEGO success counts once the context is complete (RFC 4178 §5), or after NTLM's last message; every mechanism's success
/// counts only after the client has sent what identifies it (RFC 4422 §3).
/// </summary>
public class SaslEarlySuccessTests
{
    public enum Protocol { Smtp, Imap, Pop3 }

    public static TheoryData<Protocol> Protocols => new(Protocol.Smtp, Protocol.Imap, Protocol.Pop3);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static ProtocolConnectionOptions Insecure => new() { AllowInsecureAuthentication = true };

    private static byte[] Ntlm(byte type) => [0x60, 0x30, .. "NTLMSSP\0"u8, type, 0, 0, 0, 1, 2];

    // Stands for the platform's SPNEGO context: it emits the given tokens one per call and is complete after `rounds` calls.
    private sealed class FakeContext(int rounds, byte[][] tokens) : SaslNegotiate.ISecurityContext
    {
        private int _calls;

        public bool IsAuthenticated => _calls >= rounds;

        public byte[]? GetOutgoingBlob(ReadOnlySpan<byte> incoming, out NegotiateAuthenticationStatusCode status)
        {
            byte[]? token = _calls < tokens.Length ? tokens[_calls] : null;
            _calls++;
            status = IsAuthenticated ? NegotiateAuthenticationStatusCode.Completed : NegotiateAuthenticationStatusCode.ContinueNeeded;
            return token;
        }

        public NegotiateAuthenticationStatusCode Unwrap(ReadOnlySpan<byte> input, IBufferWriter<byte> output) => throw new InvalidOperationException();

        public NegotiateAuthenticationStatusCode Wrap(ReadOnlySpan<byte> input, IBufferWriter<byte> output) => throw new InvalidOperationException();

        public void Dispose() { }
    }

    private static SaslNegotiate Spnego(int rounds, params byte[][] tokens)
    {
        SaslNegotiate m = SaslNegotiate.Spnego("imap/mail.example.test");
        m.CreateContext = _ => new FakeContext(rounds, tokens);
        return m;
    }

    private static SaslNegotiate Kerberos() => Spnego(2, "init"u8.ToArray());

    private static SaslNegotiate NtlmFallback() => Spnego(3, Ntlm(1), Ntlm(3));

    private static readonly string Server = Convert.ToBase64String("srv"u8);

    // Runs AUTH against a server that sends the given challenges and then success. saslIr false: IMAP sends no initial response.
    private static async Task<bool> Run(Protocol protocol, SaslMechanism m, string[] challenges, bool saslIr = true)
    {
        string script = protocol switch
        {
            Protocol.Smtp => string.Concat(challenges.Select(c => "334 " + c + "\r\n")) + "235 2.7.0 ok\r\n",
            Protocol.Imap => "* OK [CAPABILITY IMAP4rev1" + (saslIr ? " SASL-IR" : "") + "] hi\r\n" + string.Concat(challenges.Select(c => "+ " + c + "\r\n")) + "A0001 OK done\r\n",
            _ => string.Concat(challenges.Select(c => "+ " + c + "\r\n")) + "+OK in\r\n",
        };
        (ProtocolConnection c, _) = ClientTestSupport.Scripted(script, Insecure);
        switch (protocol)
        {
            case Protocol.Smtp:
                return (await new SmtpRawConnection(c).AuthenticateAsync(m, Ct)).Code == 235;
            case Protocol.Imap:
                var imap = new ImapRawConnection(c);
                await imap.ReadGreetingAsync(Ct);
                return (await imap.AuthenticateAsync(m, Ct)).IsOk;
            default:
                return (await new Pop3RawConnection(c).AuthenticateAsync(m, Ct)).IsOk;
        }
    }

    private static async Task Refused(Protocol protocol, SaslMechanism m, string[] challenges, bool saslIr = true)
    {
        SaslException e = await Assert.ThrowsAsync<SaslException>(() => Run(protocol, m, challenges, saslIr));
        Assert.Contains("reported success before", e.Message, StringComparison.Ordinal);
    }

    [Theory]
    [MemberData(nameof(Protocols))]
    public async Task SpnegoTakesSuccessOnceTheContextIsComplete(Protocol protocol)
    {
        // Kerberos: the server's last token comes as a challenge, answered with an empty line.
        Assert.True(await Run(protocol, Kerberos(), [Server]));

        // NTLM: the server's accept-completed comes as a challenge after the client's last message.
        Assert.True(await Run(protocol, NtlmFallback(), [Server, Server]));

        // A context that is complete with the client's last token.
        Assert.True(await Run(protocol, Spnego(2, Ntlm(1), Ntlm(3)), [Server]));
    }

    [Theory]
    [MemberData(nameof(Protocols))]
    public async Task SpnegoTakesSuccessStraightAfterNtlmAuthenticate(Protocol protocol) =>
        Assert.True(await Run(protocol, NtlmFallback(), [Server]));

    [Theory]
    [MemberData(nameof(Protocols))]
    public async Task SpnegoRefusesEveryOtherEarlySuccess(Protocol protocol)
    {
        await Refused(protocol, Kerberos(), []);                                  // on the first token: no server token seen
        await Refused(protocol, NtlmFallback(), []);                              // on NTLM's first message
        await Refused(protocol, Spnego(3, "init"u8.ToArray(), "more"u8.ToArray()), [Server]); // a leg short, not NTLM
        await Refused(protocol, Spnego(4, Ntlm(1), Ntlm(3), "mic"u8.ToArray()), [Server, Server]); // the client spoke again after NTLM
    }

    [Theory]
    [MemberData(nameof(Protocols))]
    public async Task AReusedSpnegoMechanismDoesNotCountAnEarlierExchange(Protocol protocol)
    {
        SaslNegotiate m = NtlmFallback();
        Assert.True(await Run(protocol, m, [Server]));
        await Refused(protocol, m, []);
    }

    private static readonly string NtlmChallenge = Convert.ToBase64String(
        [.. "NTLMSSP\0"u8, 2, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 1, 0, 0, 0, 1, 2, 3, 4, 5, 6, 7, 8]);

    [Theory]
    [MemberData(nameof(Protocols))]
    public async Task NtlmAndLoginCountOnlyAfterTheirLastMessage(Protocol protocol)
    {
        var ntlm = new SaslNtlm("user", "pw");
        Assert.True(await Run(protocol, ntlm, [NtlmChallenge]));
        await Refused(protocol, ntlm, []);

        var login = new SaslLogin("user", "pw");
        Assert.True(await Run(protocol, login, [Server, Server]));
        await Refused(protocol, login, []);
        await Refused(protocol, login, [Server]);

        // Used again, it starts with the user name.
        Assert.True(await Run(protocol, login, [Server, Server]));
    }

    public static TheoryData<string> OneResponse => new("PLAIN", "XOAUTH2", "OAUTHBEARER", "CRAM-MD5");

    private static SaslMechanism One(string name, string user = "u") => name switch
    {
        "PLAIN" => new SaslPlain(user, "pw"),
        "XOAUTH2" => new SaslXOAuth2(user, "tok"),
        "OAUTHBEARER" => new SaslOAuthBearer(user, "tok"),
        _ => new SaslCramMd5(user, "pw"),
    };

    [Theory]
    [MemberData(nameof(OneResponse))]
    public async Task SuccessBeforeAnyResponseWasSentIsRefused(string name)
    {
        SaslMechanism m = One(name);
        if (m.ClientFirst)
        {
            Assert.True(await Run(Protocol.Imap, m, []));
            Assert.True(await Run(Protocol.Imap, m, [""], saslIr: false));
        }
        else
        {
            Assert.True(await Run(Protocol.Smtp, m, [Server]));
            await Refused(Protocol.Smtp, m, []);
            await Refused(Protocol.Pop3, m, []);
        }

        // Without SASL-IR nothing is on the command line.
        await Refused(Protocol.Imap, m, [], saslIr: false);

        // Nor when the initial response is too long for the AUTH line and is held for the server's empty challenge.
        if (m.ClientFirst)
        {
            SaslMechanism longOne = One(name, new string('u', 600));
            Assert.True(await Run(Protocol.Smtp, longOne, [""]));
            await Refused(Protocol.Smtp, longOne, []);
            Assert.True(await Run(Protocol.Pop3, longOne, [""]));
            await Refused(Protocol.Pop3, longOne, []);
        }
    }
}
