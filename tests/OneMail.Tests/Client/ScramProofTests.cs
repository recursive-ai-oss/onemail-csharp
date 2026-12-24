using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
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

/// <summary>
/// A SCRAM sign-in counts only when the server proves it knows the password (RFC 5802 §3, §5), whatever it reports afterwards:
/// every protocol, the clients and the raw connections, synchronous and asynchronous.
/// </summary>
public class ScramProofTests
{
    public enum Protocol { Smtp, Imap, Pop3 }

    public enum Fault
    {
        None,
        WrongSignature,
        EmptySignature,
        SignatureNotBase64,
        ErrorText,
        NeitherSignatureNorError,
        ProofInTheSuccessReply,
        ReplayedExchange,
        ReplayedSignature,
        WrongChannelBinding,
        ChannelBindingRefused,
        NonceNotExtended,
        NonceUnchanged,
        ZeroIterations,
        TooManyIterations,
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public static TheoryData<Protocol, bool, bool> Forms
    {
        get
        {
            var data = new TheoryData<Protocol, bool, bool>();
            foreach (Protocol p in Enum.GetValues<Protocol>())
            {
                foreach (bool client in new[] { false, true })
                {
                    foreach (bool sync in new[] { false, true })
                    {
                        data.Add(p, client, sync);
                    }
                }
            }

            return data;
        }
    }

    private static SaslScram Mechanism(Fault fault) => fault is Fault.WrongChannelBinding or Fault.ChannelBindingRefused
        ? new SaslScram(ScramHash.Sha256, "user", "pencil", binding: new SaslChannelBinding("tls-server-end-point", [1, 2, 3]), plus: true)
        : new SaslScram(ScramHash.Sha256, "user", "pencil");

    [Theory]
    [MemberData(nameof(Forms))]
    public async Task TheRightProofSignsIn(Protocol protocol, bool client, bool sync)
    {
        using var server = new ScramServer(protocol);
        Assert.Null(await SignIn(server, Mechanism(Fault.None), client, sync));
    }

    [Theory]
    [MemberData(nameof(Forms))]
    public async Task AnythingElseDoesNotSignInAndEndsTheSession(Protocol protocol, bool client, bool sync)
    {
        foreach (Fault fault in Enum.GetValues<Fault>().Where(f => f != Fault.None))
        {
            SaslScram mechanism = Mechanism(fault);
            ScramServer.Exchange? earlier = null;
            if (fault is Fault.ReplayedExchange or Fault.ReplayedSignature)
            {
                using var honest = new ScramServer(protocol);
                Assert.Null(await SignIn(honest, mechanism, client, sync));
                earlier = honest.Last;
            }

            using var server = new ScramServer(protocol) { Fault = fault, Earlier = earlier };
            string? wrong = await SignIn(server, mechanism, client, sync);
            Assert.True(wrong is null, fault + ": " + wrong);
        }
    }

    // Signs in. For the honest server returns null when signed in; for a faulty one returns null when the caller got a SASL
    // error, is not signed in and cannot send anything more, and otherwise says what was wrong.
    private static async Task<string?> SignIn(ScramServer server, SaslScram mechanism, bool client, bool sync)
    {
        var options = new ProtocolConnectionOptions { ReadTimeout = TimeSpan.FromSeconds(10) };
        bool faulty = server.Fault != Fault.None;
        if (server.Protocol == Protocol.Smtp && client)
        {
            var smtp = new SmtpClientOptions
            {
                Host = "127.0.0.1",
                Port = server.Port,
                Security = SmtpSecurity.None,
                Credentials = new SaslCredentials { UserName = "user", Password = "pencil" },
                MechanismSelector = (_, _) => [mechanism],
            };
            try
            {
                using SmtpClient c = sync ? SmtpClient.Connect(smtp) : await SmtpClient.ConnectAsync(smtp, Ct);
                return faulty || !c.IsAuthenticated ? "signed in: " + c.IsAuthenticated : null;
            }
            catch (Exception e) when (faulty)
            {
                return e is SmtpAuthenticationException { InnerException: SaslException } ? server.AfterFailure() : e.ToString();
            }
        }

        ProtocolConnection connection = await ProtocolConnection.ConnectAsync("127.0.0.1", server.Port, options, Ct);
        Func<bool> signedIn;
        Func<Task> signIn;
        Func<Task> goOn;
        switch (server.Protocol)
        {
            case Protocol.Smtp:
                var smtp1 = new SmtpRawConnection(connection);
                await smtp1.ReadReplyAsync(Ct);
                bool ok = false;
                signedIn = () => ok;
                signIn = async () => ok = (sync ? smtp1.Authenticate(mechanism) : await smtp1.AuthenticateAsync(mechanism, Ct)).Code == 235;
                goOn = async () => await smtp1.CommandAsync("NOOP", null, Ct);
                break;
            case Protocol.Imap when client:
                ImapClient imap = await ImapClient.FromConnectionAsync(connection, new ImapClientOptions { StartTls = ImapStartTlsMode.Never }, Ct);
                signedIn = () => imap.IsAuthenticated;
                signIn = async () =>
                {
                    if (sync) { imap.Authenticate(mechanism); } else { await imap.AuthenticateAsync(mechanism, Ct); }
                };
                goOn = async () => await imap.NoopAsync(Ct);
                break;
            case Protocol.Imap:
                var imap1 = new ImapRawConnection(connection);
                await imap1.ReadGreetingAsync(Ct);
                bool imapOk = false;
                signedIn = () => imapOk;
                signIn = async () => imapOk = (sync ? imap1.Authenticate(mechanism) : await imap1.AuthenticateAsync(mechanism, Ct)).IsOk;
                goOn = async () => await imap1.ExecuteAsync(ImapCommand.Create("NOOP"), cancellationToken: Ct);
                break;
            case Protocol.Pop3 when client:
                Pop3Client pop = await Pop3Client.ConnectAsync(connection, new Pop3ClientOptions { StartTls = Pop3StartTlsMode.Never }, Ct);
                signedIn = () => pop.IsAuthenticated;
                signIn = async () =>
                {
                    if (sync) { pop.Authenticate(mechanism); } else { await pop.AuthenticateAsync(mechanism, Ct); }
                };
                goOn = async () => await pop.NoopAsync(Ct);
                break;
            default:
                var pop1 = new Pop3RawConnection(connection);
                await pop1.ReadGreetingAsync(Ct);
                bool popOk = false;
                signedIn = () => popOk;
                signIn = async () => popOk = (sync ? pop1.Authenticate(mechanism) : await pop1.AuthenticateAsync(mechanism, Ct)).IsOk;
                goOn = async () => await pop1.CommandAsync("NOOP", null, Ct);
                break;
        }

        using (connection)
        {
            try
            {
                await signIn();
            }
            catch (Exception e) when (faulty)
            {
                if (e is not SaslException)
                {
                    return e.ToString();
                }

                if (signedIn())
                {
                    return "counted as signed in";
                }

                try
                {
                    await goOn();
                    return "the session went on after: " + e.Message;
                }
                catch (Exception closed) when (closed is ObjectDisposedException or MailProtocolException or IOException or InvalidOperationException)
                {
                    return server.AfterFailure();
                }
            }

            return faulty || !signedIn() ? "signed in: " + signedIn() : null;
        }
    }

    // One SCRAM-SHA-256 session over loopback. The reply that ends the exchange always says success, and follows the last
    // challenge at once, whether or not that challenge proved anything.
    private sealed class ScramServer : IDisposable
    {
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private readonly Task _session;
        private readonly List<string> _after = [];
        private bool _proofSent;
        private string _tag = "";
        private string _gs2 = "";
        private string _bare = "";
        private string _first = "";

        public ScramServer(Protocol protocol)
        {
            Protocol = protocol;
            _listener.Start();
            _session = Task.Run(Serve);
        }

        public sealed record Exchange(string First, string Final);

        public Protocol Protocol { get; }

        public Fault Fault { get; init; }

        public Exchange? Earlier { get; init; }

        public Exchange? Last { get; private set; }

        public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;

        // Once the client has given up, the connection must end without another command.
        public string? AfterFailure()
        {
            if (!_session.Wait(TimeSpan.FromSeconds(10)))
            {
                return "the connection stayed open";
            }

            return _after.Any(l => l.Contains("NOOP", StringComparison.Ordinal)) ? "a command arrived after the failure" : null;
        }

        private static string B64(string text) => Convert.ToBase64String(Encoding.UTF8.GetBytes(text));

        private static string Text(string b64) => Encoding.UTF8.GetString(Convert.FromBase64String(b64));

        private string Challenge(string text) => (Protocol == Protocol.Smtp ? "334 " : "+ ") + B64(text) + "\r\n";

        private string Success(string extra = "") => Protocol switch
        {
            Protocol.Smtp => "235 2.7.0 ok " + extra + "\r\n",
            Protocol.Imap => _tag + " OK done " + extra + "\r\n",
            _ => "+OK in " + extra + "\r\n",
        };

        private void Serve()
        {
            try
            {
                using TcpClient tcp = _listener.AcceptTcpClient();
                NetworkStream s = tcp.GetStream();
                using var reader = new StreamReader(s, Encoding.UTF8);
                void Say(string text) => s.Write(Encoding.UTF8.GetBytes(text));
                Say(Protocol switch
                {
                    Protocol.Smtp => "220 mail.example.test\r\n",
                    Protocol.Imap => "* OK [CAPABILITY IMAP4rev1 SASL-IR AUTH=SCRAM-SHA-256 AUTH=SCRAM-SHA-256-PLUS] hi\r\n",
                    _ => "+OK hi\r\n",
                });
                int state = 0;
                while (reader.ReadLine() is { } line)
                {
                    string[] words = line.Split(' ');
                    if (state == 0 && (words[0] == "AUTH" || (words.Length > 1 && words[1] == "AUTHENTICATE")))
                    {
                        _tag = words[0];
                        Say(ServerFirst(Text(words[^1])));
                        state = 1;
                    }
                    else if (state == 1)
                    {
                        state = 2;
                        if (!_proofSent)
                        {
                            _after.Add(line);
                            continue;
                        }

                        Say(ServerFinal(Text(line)));
                    }
                    else if (state == 2)
                    {
                        if (line.Length > 0)
                        {
                            _after.Add(line);
                            Say(Reply(words));
                        }
                    }
                    else
                    {
                        Say(Reply(words));
                    }
                }
            }
            catch (Exception e) when (e is IOException or SocketException or ObjectDisposedException or FormatException)
            {
            }
        }

        private string Reply(string[] words) => Protocol switch
        {
            Protocol.Smtp => words[0] == "EHLO" ? "250-mail.example.test\r\n250 AUTH SCRAM-SHA-256 SCRAM-SHA-256-PLUS\r\n" : "250 ok\r\n",
            Protocol.Imap => words[0] + " OK done\r\n",
            _ => words[0] == "CAPA" ? "+OK\r\nSASL SCRAM-SHA-256\r\n.\r\n" : "+OK\r\n",
        };

        private string ServerFirst(string clientFirst)
        {
            int second = clientFirst.IndexOf(',', clientFirst.IndexOf(',', StringComparison.Ordinal) + 1);
            _gs2 = clientFirst[..(second + 1)];
            _bare = clientFirst[(second + 1)..];
            string nonce = _bare[(_bare.IndexOf("r=", StringComparison.Ordinal) + 2)..];
            string full = Fault switch
            {
                Fault.NonceNotExtended => "x" + nonce + "server",
                Fault.NonceUnchanged => nonce,
                _ => nonce + Convert.ToBase64String(RandomNumberGenerator.GetBytes(12)),
            };
            string iterations = Fault switch
            {
                Fault.ZeroIterations => "0",
                Fault.TooManyIterations => (SaslScram.MaxIterations + 1).ToString(System.Globalization.CultureInfo.InvariantCulture),
                _ => "4096",
            };
            _first = Fault == Fault.ReplayedExchange ? Earlier!.First : "r=" + full + ",s=W22ZaJ0SNY7soEsUEjb6gQ==,i=" + iterations;
            _proofSent = Fault is not (Fault.NonceNotExtended or Fault.NonceUnchanged or Fault.ZeroIterations or Fault.TooManyIterations);

            // A first message the client must refuse is followed by success straight away.
            return Challenge(_first) + (_proofSent ? "" : Success());
        }

        private string ServerFinal(string clientFinal)
        {
            string withoutProof = clientFinal[..clientFinal.LastIndexOf(",p=", StringComparison.Ordinal)];
            if (Fault == Fault.WrongChannelBinding)
            {
                // The server computes over the certificate it really has.
                string c = Convert.ToBase64String([.. Encoding.UTF8.GetBytes(_gs2), 9, 9, 9]);
                withoutProof = "c=" + c + withoutProof[withoutProof.IndexOf(",r=", StringComparison.Ordinal)..];
            }

            byte[] salted = Rfc2898DeriveBytes.Pbkdf2("pencil"u8, Convert.FromBase64String("W22ZaJ0SNY7soEsUEjb6gQ=="), 4096, HashAlgorithmName.SHA256, 32);
            byte[] key = HMACSHA256.HashData(salted, "Server Key"u8);
            byte[] signature = HMACSHA256.HashData(key, Encoding.UTF8.GetBytes(_bare + "," + _first + "," + withoutProof));
            string v = "v=" + Convert.ToBase64String(signature);
            Last = new Exchange(_first, v);
            byte[] bad = (byte[])signature.Clone();
            bad[0] ^= 1;
            return Fault switch
            {
                Fault.WrongSignature => Challenge("v=" + Convert.ToBase64String(bad)) + Success(),
                Fault.EmptySignature => Challenge("v=") + Success(),
                Fault.SignatureNotBase64 => Challenge("v=!!!") + Success(),
                Fault.ErrorText => Challenge("e=other-error") + Success(),
                Fault.NeitherSignatureNorError => Challenge("x=1") + Success(),
                Fault.ChannelBindingRefused => Challenge("e=channel-bindings-dont-match") + Success(),
                Fault.ProofInTheSuccessReply => Success(B64(v) + " " + v),
                Fault.ReplayedExchange or Fault.ReplayedSignature => Challenge(Earlier!.Final) + Success(),
                _ => Challenge(v) + Success(),
            };
        }

        public void Dispose()
        {
            _listener.Stop();
            _session.Wait(TimeSpan.FromSeconds(10));
        }
    }
}
