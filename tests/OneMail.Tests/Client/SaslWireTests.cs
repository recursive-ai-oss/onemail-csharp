using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using RecursiveAI.OneMail.Client.Pop3.Protocol;
using RecursiveAI.OneMail.Client.Protocol;
using RecursiveAI.OneMail.Client.Sasl;
using RecursiveAI.OneMail.Client.Smtp.Protocol;

namespace RecursiveAI.OneMail.Tests.Client;

/// <summary>AUTH line limits (RFC 4954 §4, RFC 5034 §4), UTF-8 POP3 credentials (RFC 6856 §2) and tls-server-end-point (RFC 5929 §4.1).</summary>
public class SaslWireTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static ProtocolConnectionOptions Insecure => new() { AllowInsecureAuthentication = true };

    // "AUTH PLAIN <base64>\r\n" for this password: 11 + base64 + 2 octets.
    private static SaslPlain Plain(int password) => new("u", new string('p', password));

    private static string Response(int password) => Convert.ToBase64String(Encoding.ASCII.GetBytes("\0u\0" + new string('p', password)));

    [Theory]
    [InlineData(372, true)]   // 11 + 500 + 2 = 513
    [InlineData(369, false)]  // 11 + 496 + 2 = 509
    public async Task SmtpKeepsTheAuthLineWithin512Octets(int password, bool held)
    {
        (ProtocolConnection c, ScriptedStream wire) = ClientTestSupport.Scripted((held ? "334 \r\n" : "") + "235 ok\r\n", Insecure);
        Assert.Equal(235, (await new SmtpRawConnection(c).AuthenticateAsync(Plain(password), Ct)).Code);
        Assert.Equal(held ? "AUTH PLAIN\r\n" + Response(password) + "\r\n" : "AUTH PLAIN " + Response(password) + "\r\n", wire.SentText);
    }

    [Theory]
    [InlineData(180, true)]   // 11 + 244 + 2 = 257
    [InlineData(177, false)]  // 11 + 240 + 2 = 253
    public async Task Pop3KeepsTheAuthLineWithin255Octets(int password, bool held)
    {
        (ProtocolConnection c, ScriptedStream wire) = ClientTestSupport.Scripted((held ? "+ \r\n" : "") + "+OK in\r\n", Insecure);
        Assert.True((await new Pop3RawConnection(c).AuthenticateAsync(Plain(password), Ct)).IsOk);
        Assert.Equal(held ? "AUTH PLAIN\r\n" + Response(password) + "\r\n" : "AUTH PLAIN " + Response(password) + "\r\n", wire.SentText);
    }

    // A held SCRAM first message is the one the proof is later computed over: it is produced once.
    [Fact]
    public async Task AHeldScramMessageIsSentOnce()
    {
        var scram = new SaslScram(ScramHash.Sha256, new string('u', 600), "pw", nonce: "abc");
        (ProtocolConnection c, ScriptedStream wire) = ClientTestSupport.Scripted("334 \r\n535 no\r\n", Insecure);
        Assert.Equal(535, (await new SmtpRawConnection(c).AuthenticateAsync(scram, Ct)).Code);
        Assert.Equal("AUTH SCRAM-SHA-256\r\n" + Convert.ToBase64String(Encoding.ASCII.GetBytes("n,,n=" + new string('u', 600) + ",r=abc")) + "\r\n", wire.SentText);
    }

    [Fact]
    public async Task Pop3RawCommandsSendUtf8()
    {
        (ProtocolConnection c, ScriptedStream wire) = ClientTestSupport.Scripted("+OK\r\n+OK\r\n+OK\r\n", Insecure);
        var pop = new Pop3RawConnection(c);
        await pop.CommandAsync("UTF8", cancellationToken: Ct);
        await pop.CommandAsync("USER", "Zoë", Ct);
        await pop.CommandAsync("PASS", "päss word", Ct);
        Assert.Equal("UTF8\r\nUSER Zoë\r\nPASS päss word\r\n", wire.SentText);
    }

    public static TheoryData<string, bool> Signatures => new()
    {
        { "SHA256", false }, { "SHA384", false }, { "SHA512", false },
        { "SHA256", true }, { "SHA384", true }, { "SHA512", true },
    };

    [Theory]
    [MemberData(nameof(Signatures))]
    public void EndPointBindingUsesTheSignatureHash(string hash, bool pss)
    {
        var name = new HashAlgorithmName(hash);
        using RSA key = RSA.Create(2048);
        var request = new CertificateRequest("CN=mail.example.test", key, name, pss ? RSASignaturePadding.Pss : RSASignaturePadding.Pkcs1);
        using X509Certificate2 certificate = request.CreateSelfSigned(DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch.AddDays(1));
        HashAlgorithmName expected = name;
        Assert.Equal(certificate.GetCertHash(expected), SaslChannelBinding.ServerEndPoint(certificate).Data);
    }
}
