using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using RecursiveAI.OneMail.Client.Imap;
using RecursiveAI.OneMail.Client.Imap.Protocol;
using RecursiveAI.OneMail.Client.Pop3;
using RecursiveAI.OneMail.Client.Protocol;
using RecursiveAI.OneMail.Client.Sasl;
using RecursiveAI.OneMail.Client.Smtp;

namespace RecursiveAI.OneMail.Tests.Client;

// What each TLS setting does against a server that cooperates, or does not: an in-process server on the loopback that records every
// byte the client writes outside TLS.
public partial class TlsPolicyTests
{
    private const string Password = "s3cret-pass";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static readonly X509Certificate2 Certificate = SelfSigned();

    private static X509Certificate2 SelfSigned()
    {
        using var rsa = RSA.Create(2048);
        var req = new CertificateRequest("CN=localhost", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        req.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, false));
        using X509Certificate2 cert = req.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
        return X509CertificateLoader.LoadPkcs12(cert.Export(X509ContentType.Pfx), null);
    }

    private enum Then { Continue, Tls, Garbage }

    private sealed class Server : IDisposable
    {
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private readonly string _greeting;
        private readonly Func<string, bool, (string, Then)> _answer;
        private readonly bool _implicitTls;
        private readonly bool _clearTextOnly;

        // Command lines received outside TLS, and inside it.
        public List<string> Clear { get; } = [];

        public List<string> Protected { get; } = [];

        // Bytes received after the server agreed to TLS but could not or would not complete it.
        public MemoryStream AfterAgreement { get; } = new();

        public Task Done { get; }

        public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;

        public Server(string greeting, Func<string, bool, (string, Then)> answer, bool implicitTls = false, bool clearTextOnly = false)
        {
            _greeting = greeting;
            _answer = answer;
            _implicitTls = implicitTls;
            _clearTextOnly = clearTextOnly;
            _listener.Start();
            Done = RunAsync();
        }

        private async Task RunAsync()
        {
            using TcpClient client = await _listener.AcceptTcpClientAsync(Ct);
            Stream stream = client.GetStream();
            bool secure = false;
            try
            {
                if (_implicitTls)
                {
                    stream = await UpgradeAsync(stream);
                    secure = true;
                }

                await SendAsync(stream, _greeting);
                if (_clearTextOnly)
                {
                    // A server that does not speak TLS where the client expects it.
                    await JunkHandshakeAsync(client, stream);
                    return;
                }

                while (await LineAsync(stream) is { } line)
                {
                    (secure ? Protected : Clear).Add(line);
                    (string reply, Then then) = _answer(line, secure);
                    await SendAsync(stream, reply);
                    if (then == Then.Tls)
                    {
                        stream = await UpgradeAsync(stream);
                        secure = true;
                    }
                    else if (then == Then.Garbage)
                    {
                        await JunkHandshakeAsync(client, stream);
                        return;
                    }
                }
            }
            catch (Exception e) when (e is IOException or AuthenticationException or SocketException)
            {
                // The client refused the handshake or closed the connection.
            }
        }

        // Takes what the client writes as its handshake, answers with something that is not TLS, and records what follows.
        private async Task JunkHandshakeAsync(TcpClient client, Stream stream)
        {
            var buffer = new byte[4096];
            int n = await stream.ReadAsync(buffer, Ct);
            AfterAgreement.Write(buffer, 0, n);
            await SendAsync(stream, "this is not a TLS record\r\n");
            client.Client.Shutdown(SocketShutdown.Send);
            while ((n = await stream.ReadAsync(buffer, Ct)) > 0)
            {
                AfterAgreement.Write(buffer, 0, n);
            }
        }

        private static async Task<Stream> UpgradeAsync(Stream stream)
        {
            var tls = new SslStream(stream);
            await tls.AuthenticateAsServerAsync(new SslServerAuthenticationOptions { ServerCertificate = Certificate }, Ct);
            return tls;
        }

        private static async Task SendAsync(Stream s, string text)
        {
            await s.WriteAsync(Encoding.ASCII.GetBytes(text), Ct);
            await s.FlushAsync(Ct);
        }

        // One CRLF line, read byte by byte so that nothing of a following TLS handshake is consumed.
        private static async Task<string?> LineAsync(Stream s)
        {
            var bytes = new List<byte>();
            var one = new byte[1];
            while (await s.ReadAsync(one, Ct) == 1)
            {
                if (one[0] == (byte)'\n')
                {
                    return Encoding.Latin1.GetString([.. bytes]).TrimEnd('\r');
                }

                bytes.Add(one[0]);
            }

            return bytes.Count == 0 ? null : Encoding.Latin1.GetString([.. bytes]);
        }

        public void Dispose() => _listener.Stop();
    }

    private static ProtocolConnectionOptions Transport(string condition, bool implicitTls = false) => new()
    {
        ImplicitTls = implicitTls,
        ReadTimeout = TimeSpan.FromSeconds(20),
        ServerCertificateValidationCallback = condition == "bad-cert" ? null : (_, c, _, _) => c is not null,
    };

    private static Type? TypeOf(string error) => error switch
    {
        "" => null,
        "protocol" => typeof(MailProtocolException),
        "violation" => typeof(MailProtocolViolationException),
        "imap" => typeof(ImapCommandException),
        "pop3" => typeof(Pop3CommandException),
        "greeting" => typeof(SmtpGreetingException),
        "feature" => typeof(SmtpFeatureRequiredException),
        "auth" => typeof(SmtpAuthenticationException),
        "certificate" => typeof(AuthenticationException),
        _ => throw new ArgumentOutOfRangeException(nameof(error)),
    };

    private static void Check(string expected, Exception? actual)
    {
        if (expected == "handshake")
        {
            Assert.True(actual is AuthenticationException or IOException, "got " + actual);
        }
        else if (TypeOf(expected) is { } type)
        {
            Assert.NotNull(actual);
            Assert.Equal(type, actual.GetType());
        }
        else
        {
            Assert.Null(actual);
        }
    }

    // Common to every row: the password never leaves in clear text, and after agreeing to TLS only a handshake is written.
    private static void CheckWire(Server server, string condition)
    {
        Assert.DoesNotContain(server.Clear, l => l.Contains(Password, StringComparison.Ordinal) || l.StartsWith("AUTH ", StringComparison.Ordinal)
            || l.Contains("AUTHENTICATE", StringComparison.Ordinal) || l.Contains(" LOGIN ", StringComparison.Ordinal) || l.StartsWith("USER ", StringComparison.Ordinal));
        if (condition == "bad-handshake" && server.AfterAgreement.Length > 0)
        {
            byte[] after = server.AfterAgreement.ToArray();
            Assert.Equal(0x16, after[0]); // a TLS handshake record
            Assert.DoesNotContain("A000", Encoding.Latin1.GetString(after), StringComparison.Ordinal);
            Assert.DoesNotContain("LOGOUT", Encoding.Latin1.GetString(after), StringComparison.Ordinal);
            Assert.DoesNotContain("QUIT", Encoding.Latin1.GetString(after), StringComparison.Ordinal);
        }

        if (condition == "bad-cert")
        {
            Assert.Empty(server.Protected);
        }
    }

    // ---- IMAP ----

    private static Server ImapServer(string condition, bool implicitTls = false)
    {
        string greeting = condition switch
        {
            "preauth" => "* PREAUTH [CAPABILITY IMAP4rev1] ready\r\n",
            "preauth-no-capabilities" => "* PREAUTH ready\r\n",
            "preauth-offering-starttls" => "* preauth [CAPABILITY IMAP4rev1 STARTTLS] ready\r\n",
            _ => "* OK ready\r\n",
        };
        return new Server(greeting, (line, secure) =>
        {
            string[] w = line.Split(' ');
            string tag = w[0];
            string done = tag + " OK done\r\n";
            switch (w[1])
            {
                case "CAPABILITY":
                    string starttls = secure || condition is "not-offered" || condition.StartsWith("preauth", StringComparison.Ordinal) ? "" : " STARTTLS";
                    string extra = secure ? " AFTER-TLS" : " BEFORE-TLS";
                    return ("* CAPABILITY IMAP4rev1 SASL-IR AUTH=PLAIN" + starttls + extra + "\r\n" + (secure ? "" : "* ENABLED UTF8=ACCEPT\r\n") + done, Then.Continue);
                case "STARTTLS":
                    return condition switch
                    {
                        "refused-no" => (tag + " NO not now\r\n", Then.Continue),
                        "refused-bad" => (tag + " BAD what\r\n", Then.Continue),
                        "injected" => (tag + " OK go\r\n* CAPABILITY IMAP4rev1 INJECTED\r\n", Then.Continue),
                        "bad-handshake" => (tag + " OK go\r\n", Then.Garbage),
                        _ => (tag + " OK go\r\n", Then.Tls),
                    };
                default:
                    return (done, Then.Continue);
            }
        }, implicitTls, condition == "plaintext-server");
    }

    [Theory]
    // condition, mode, error, commands written in clear text
    [InlineData("offered", ImapStartTlsMode.Required, "", "CAPABILITY,STARTTLS")]
    [InlineData("offered", ImapStartTlsMode.Auto, "", "CAPABILITY,STARTTLS")]
    [InlineData("offered", ImapStartTlsMode.Never, "", "CAPABILITY")]
    [InlineData("not-offered", ImapStartTlsMode.Required, "protocol", "CAPABILITY")]
    [InlineData("not-offered", ImapStartTlsMode.Auto, "", "CAPABILITY")]
    [InlineData("not-offered", ImapStartTlsMode.Never, "", "CAPABILITY")]
    [InlineData("refused-no", ImapStartTlsMode.Required, "imap", "CAPABILITY,STARTTLS")]
    [InlineData("refused-no", ImapStartTlsMode.Auto, "imap", "CAPABILITY,STARTTLS")]
    [InlineData("refused-bad", ImapStartTlsMode.Required, "imap", "CAPABILITY,STARTTLS")]
    [InlineData("preauth", ImapStartTlsMode.Required, "protocol", "")]
    [InlineData("preauth", ImapStartTlsMode.Auto, "", "")]
    [InlineData("preauth", ImapStartTlsMode.Never, "", "")]
    [InlineData("preauth-no-capabilities", ImapStartTlsMode.Required, "protocol", "")]
    [InlineData("preauth-offering-starttls", ImapStartTlsMode.Required, "protocol", "")]
    [InlineData("injected", ImapStartTlsMode.Required, "violation", "CAPABILITY,STARTTLS")]
    [InlineData("injected", ImapStartTlsMode.Auto, "violation", "CAPABILITY,STARTTLS")]
    [InlineData("bad-handshake", ImapStartTlsMode.Required, "handshake", "CAPABILITY,STARTTLS")]
    [InlineData("bad-handshake", ImapStartTlsMode.Auto, "handshake", "CAPABILITY,STARTTLS")]
    [InlineData("bad-cert", ImapStartTlsMode.Required, "certificate", "CAPABILITY,STARTTLS")]
    [InlineData("bad-cert", ImapStartTlsMode.Auto, "certificate", "CAPABILITY,STARTTLS")]
    public async Task Imap(string condition, ImapStartTlsMode mode, string error, string clear)
    {
        using Server server = ImapServer(condition);
        ImapClient? client = null;
        Exception? failure = await Record.ExceptionAsync(async () =>
            client = await ImapClient.ConnectAsync("127.0.0.1", server.Port, new ImapClientOptions { StartTls = mode, Connection = Transport(condition) }, Ct));
        Check(error, failure);
        if (client is not null)
        {
            bool upgraded = condition == "offered" && mode != ImapStartTlsMode.Never;
            Assert.Equal(upgraded, client.IsEncrypted);
            Assert.False(upgraded && client.HasCapability("BEFORE-TLS"));
            Assert.False(upgraded && client.Raw.Utf8Enabled);
            if (!condition.StartsWith("preauth", StringComparison.Ordinal))
            {
                // Without TLS the password is refused before anything is written.
                Exception? login = await Record.ExceptionAsync(async () => await client.LoginAsync("user", Password, Ct));
                Assert.Equal(upgraded ? null : typeof(InvalidOperationException), login?.GetType());
            }

            await client.DisposeAsync();
        }

        await server.Done;
        Assert.Equal(clear, string.Join(',', server.Clear.Select(l => l.Split(' ')[1])));
        CheckWire(server, condition);
    }

    [Theory]
    [InlineData("plaintext-server", ImapStartTlsMode.Required)]
    [InlineData("plaintext-server", ImapStartTlsMode.Auto)]
    [InlineData("plaintext-server", ImapStartTlsMode.Never)]
    [InlineData("bad-cert", ImapStartTlsMode.Required)]
    [InlineData("bad-cert", ImapStartTlsMode.Never)]
    public async Task ImapImplicitTlsNeverFallsBack(string condition, ImapStartTlsMode mode)
    {
        using Server server = ImapServer(condition, implicitTls: condition == "bad-cert");
        Exception? failure = await Record.ExceptionAsync(async () =>
            await ImapClient.ConnectAsync("127.0.0.1", server.Port, new ImapClientOptions { StartTls = mode, Connection = Transport(condition, implicitTls: true) }, Ct));
        Check(condition == "bad-cert" ? "certificate" : "handshake", failure);
        await server.Done;
        CheckImplicit(server);
    }

    // With implicit TLS no command is written in clear text: a server without TLS sees a handshake record and nothing else.
    private static void CheckImplicit(Server server)
    {
        Assert.Empty(server.Clear);
        Assert.Empty(server.Protected);
        if (server.AfterAgreement.Length > 0)
        {
            string sent = Encoding.Latin1.GetString(server.AfterAgreement.ToArray());
            Assert.StartsWith("\u0016\u0003", sent, StringComparison.Ordinal);
            foreach (string command in new[] { "A000", "CAPA", "STLS", "STARTTLS", "EHLO", "LOGOUT", "QUIT", Password })
            {
                Assert.DoesNotContain(command, sent, StringComparison.Ordinal);
            }
        }
    }

    [Fact]
    public async Task APreAuthSessionOnAnImplicitTlsConnectionSatisfiesRequired()
    {
        using Server server = ImapServer("preauth", implicitTls: true);
        await using (ImapClient client = await ImapClient.ConnectAsync("127.0.0.1", server.Port,
            new ImapClientOptions { StartTls = ImapStartTlsMode.Required, Connection = Transport("preauth", implicitTls: true) }, Ct))
        {
            Assert.True(client.IsEncrypted && client.IsAuthenticated);
        }

        await server.Done;
        Assert.Empty(server.Clear);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ARawConnectionIsClosedByAFailedHandshake(bool synchronous)
    {
        using Server server = ImapServer("bad-handshake");
        await using ImapRawConnection raw = await ImapRawConnection.ConnectAsync("127.0.0.1", server.Port, Transport("bad-handshake"), Ct);
        await raw.ReadGreetingAsync(Ct);
        Exception? failure = await Record.ExceptionAsync(async () =>
        {
            if (synchronous)
            {
                await Task.Run(() => raw.StartTls(), Ct);
            }
            else
            {
                await raw.StartTlsAsync(Ct);
            }
        });
        Check("handshake", failure);
        Assert.NotNull(await Record.ExceptionAsync(async () => await raw.ExecuteAsync(ImapCommand.Create("NOOP"), null, null, Ct)));
        await server.Done;
        Assert.Single(server.Clear);
        CheckWire(server, "bad-handshake");
    }

    // ---- POP3 ----

    private static Server Pop3Server(string condition, bool implicitTls = false) => new("+OK hello\r\n", (line, secure) =>
    {
        switch (line.Split(' ')[0])
        {
            case "CAPA":
                if (condition == "capa-refused" && !secure)
                {
                    return ("-ERR no CAPA\r\n", Then.Continue);
                }

                string stls = secure || condition == "not-offered" ? "" : "STLS\r\n";
                return ("+OK\r\nUSER\r\nSASL PLAIN\r\n" + stls + (secure ? "AFTER-TLS\r\n" : "BEFORE-TLS\r\n") + ".\r\n", Then.Continue);
            case "STLS":
                return condition switch
                {
                    "refused" => ("-ERR not now\r\n", Then.Continue),
                    "injected" => ("+OK go\r\n+OK injected\r\n", Then.Continue),
                    "bad-handshake" => ("+OK go\r\n", Then.Garbage),
                    _ => ("+OK go\r\n", Then.Tls),
                };
            default:
                return ("+OK\r\n", Then.Continue);
        }
    }, implicitTls, condition == "plaintext-server");

    [Theory]
    [InlineData("offered", Pop3StartTlsMode.Required, "", "CAPA,STLS")]
    [InlineData("offered", Pop3StartTlsMode.Auto, "", "CAPA,STLS")]
    [InlineData("offered", Pop3StartTlsMode.Never, "", "CAPA")]
    [InlineData("not-offered", Pop3StartTlsMode.Required, "protocol", "CAPA")]
    [InlineData("not-offered", Pop3StartTlsMode.Auto, "", "CAPA")]
    [InlineData("not-offered", Pop3StartTlsMode.Never, "", "CAPA")]
    [InlineData("capa-refused", Pop3StartTlsMode.Required, "protocol", "CAPA")]
    [InlineData("capa-refused", Pop3StartTlsMode.Auto, "", "CAPA")]
    [InlineData("refused", Pop3StartTlsMode.Required, "pop3", "CAPA,STLS")]
    [InlineData("refused", Pop3StartTlsMode.Auto, "pop3", "CAPA,STLS")]
    [InlineData("injected", Pop3StartTlsMode.Required, "violation", "CAPA,STLS")]
    [InlineData("injected", Pop3StartTlsMode.Auto, "violation", "CAPA,STLS")]
    [InlineData("bad-handshake", Pop3StartTlsMode.Required, "handshake", "CAPA,STLS")]
    [InlineData("bad-handshake", Pop3StartTlsMode.Auto, "handshake", "CAPA,STLS")]
    [InlineData("bad-cert", Pop3StartTlsMode.Required, "certificate", "CAPA,STLS")]
    [InlineData("bad-cert", Pop3StartTlsMode.Auto, "certificate", "CAPA,STLS")]
    public async Task Pop3(string condition, Pop3StartTlsMode mode, string error, string clear)
    {
        using Server server = Pop3Server(condition);
        Pop3Client? client = null;
        Exception? failure = await Record.ExceptionAsync(async () =>
            client = await Pop3Client.ConnectAsync("127.0.0.1", server.Port, new Pop3ClientOptions { StartTls = mode, Connection = Transport(condition) }, Ct));
        Check(error, failure);
        if (client is not null)
        {
            bool upgraded = condition == "offered" && mode != Pop3StartTlsMode.Never;
            Assert.Equal(upgraded, client.IsEncrypted);
            Assert.False(upgraded && client.Capabilities!.Has("BEFORE-TLS"));
            Exception? login = await Record.ExceptionAsync(async () => await client.LoginAsync("user", Password, Ct));
            Assert.Equal(upgraded ? null : typeof(InvalidOperationException), login?.GetType());
            await client.DisposeAsync();
        }

        await server.Done;
        Assert.Equal(clear, string.Join(',', server.Clear.Select(l => l.Split(' ')[0])));
        CheckWire(server, condition);
    }

    [Theory]
    [InlineData("plaintext-server", Pop3StartTlsMode.Required)]
    [InlineData("plaintext-server", Pop3StartTlsMode.Auto)]
    [InlineData("plaintext-server", Pop3StartTlsMode.Never)]
    [InlineData("bad-cert", Pop3StartTlsMode.Required)]
    [InlineData("bad-cert", Pop3StartTlsMode.Never)]
    public async Task Pop3ImplicitTlsNeverFallsBack(string condition, Pop3StartTlsMode mode)
    {
        using Server server = Pop3Server(condition, implicitTls: condition == "bad-cert");
        Exception? failure = await Record.ExceptionAsync(async () =>
            await Pop3Client.ConnectAsync("127.0.0.1", server.Port, new Pop3ClientOptions { StartTls = mode, Connection = Transport(condition, implicitTls: true) }, Ct));
        Check(condition == "bad-cert" ? "certificate" : "handshake", failure);
        await server.Done;
        CheckImplicit(server);
    }

    // ---- SMTP ----

    private static Server SmtpServer(string condition, bool implicitTls = false) => new("220 hello\r\n", (line, secure) =>
    {
        switch (line.Split(' ')[0])
        {
            case "EHLO":
                if (condition == "helo-only" && !secure)
                {
                    return ("502 no EHLO\r\n", Then.Continue);
                }

                string starttls = secure || condition == "not-offered" ? "" : "250-STARTTLS\r\n";
                return ("250-mail\r\n" + starttls + (secure ? "250-AFTER-TLS\r\n" : "250-BEFORE-TLS\r\n") + "250 AUTH PLAIN LOGIN\r\n", Then.Continue);
            case "STARTTLS":
                return condition switch
                {
                    "refused-454" => ("454 not now\r\n", Then.Continue),
                    "refused-502" => ("502 no\r\n", Then.Continue),
                    "injected" => ("220 go\r\n250 injected\r\n", Then.Continue),
                    "bad-handshake" => ("220 go\r\n", Then.Garbage),
                    _ => ("220 go\r\n", Then.Tls),
                };
            case "AUTH":
                return ("235 ok\r\n", Then.Continue);
            default:
                return ("250 ok\r\n", Then.Continue);
        }
    }, implicitTls, condition == "plaintext-server");

    private static SmtpClientOptions Smtp(Server server, SmtpSecurity security, string condition) => new()
    {
        Host = "127.0.0.1",
        Port = server.Port,
        Security = security,
        Connection = Transport(condition),
        Credentials = new SaslCredentials { UserName = "user", Password = Password },
    };

    [Theory]
    // "auth": connected in clear text, then refused to send the password.
    [InlineData("offered", SmtpSecurity.StartTls, "", "EHLO,STARTTLS")]
    [InlineData("offered", SmtpSecurity.StartTlsIfOffered, "", "EHLO,STARTTLS")]
    [InlineData("offered", SmtpSecurity.None, "auth", "EHLO")]
    [InlineData("not-offered", SmtpSecurity.StartTls, "feature", "EHLO")]
    [InlineData("not-offered", SmtpSecurity.StartTlsIfOffered, "auth", "EHLO")]
    [InlineData("not-offered", SmtpSecurity.None, "auth", "EHLO")]
    [InlineData("helo-only", SmtpSecurity.StartTls, "feature", "EHLO,HELO")]
    [InlineData("helo-only", SmtpSecurity.StartTlsIfOffered, "auth", "EHLO,HELO")]
    [InlineData("refused-454", SmtpSecurity.StartTls, "greeting", "EHLO,STARTTLS")]
    [InlineData("refused-454", SmtpSecurity.StartTlsIfOffered, "greeting", "EHLO,STARTTLS")]
    [InlineData("refused-502", SmtpSecurity.StartTls, "greeting", "EHLO,STARTTLS")]
    [InlineData("injected", SmtpSecurity.StartTls, "violation", "EHLO,STARTTLS")]
    [InlineData("injected", SmtpSecurity.StartTlsIfOffered, "violation", "EHLO,STARTTLS")]
    [InlineData("bad-handshake", SmtpSecurity.StartTls, "handshake", "EHLO,STARTTLS")]
    [InlineData("bad-handshake", SmtpSecurity.StartTlsIfOffered, "handshake", "EHLO,STARTTLS")]
    [InlineData("bad-cert", SmtpSecurity.StartTls, "certificate", "EHLO,STARTTLS")]
    [InlineData("bad-cert", SmtpSecurity.StartTlsIfOffered, "certificate", "EHLO,STARTTLS")]
    public async Task SmtpStartTls(string condition, SmtpSecurity security, string error, string clear)
    {
        using Server server = SmtpServer(condition);
        SmtpClient? client = null;
        Exception? failure = await Record.ExceptionAsync(async () => client = await SmtpClient.ConnectAsync(Smtp(server, security, condition), Ct));
        Check(error, failure);
        if (client is not null)
        {
            Assert.True(client.IsEncrypted && client.IsAuthenticated);
            Assert.False(client.Raw.Capabilities!.Has("BEFORE-TLS"));
            await client.DisposeAsync();
        }

        await server.Done;
        Assert.Equal(clear, string.Join(',', server.Clear.Select(l => l.Split(' ')[0])));
        CheckWire(server, condition);
    }

    [Theory]
    [InlineData("plaintext-server")]
    [InlineData("bad-cert")]
    public async Task SmtpImplicitTlsNeverFallsBack(string condition)
    {
        using Server server = SmtpServer(condition, implicitTls: condition == "bad-cert");
        Exception? failure = await Record.ExceptionAsync(async () => await SmtpClient.ConnectAsync(Smtp(server, SmtpSecurity.ImplicitTls, condition), Ct));
        Check(condition == "bad-cert" ? "certificate" : "handshake", failure);
        await server.Done;
        CheckImplicit(server);
    }

    [Fact]
    public async Task MailSendAsyncKeepsTheRequiredPolicy()
    {
        using Server server = SmtpServer("not-offered");
        var message = new RecursiveAI.OneMail.Composition.OutgoingMessage
        {
            From = new("a@example.org"),
            To = [new("b@example.org")],
            Text = "hello",
        };
        await Assert.ThrowsAsync<SmtpFeatureRequiredException>(async () => await Mail.SendAsync(message, Smtp(server, SmtpSecurity.StartTls, "not-offered"), Ct));
        await server.Done;
        Assert.Equal(["EHLO localhost"], server.Clear);
    }
}
