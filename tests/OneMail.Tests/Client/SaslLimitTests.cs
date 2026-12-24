using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using RecursiveAI.OneMail.Client.Imap.Protocol;
using RecursiveAI.OneMail.Client.Pop3.Protocol;
using RecursiveAI.OneMail.Client.Protocol;
using RecursiveAI.OneMail.Client.Sasl;
using RecursiveAI.OneMail.Client.Smtp.Protocol;

namespace RecursiveAI.OneMail.Tests.Client;

/// <summary>A sign-in ends: after a few challenges, when it is cancelled, and when the server goes silent.</summary>
public class SaslLimitTests
{
    public enum Protocol { Smtp, Imap, Pop3 }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static ProtocolConnectionOptions Insecure => new() { AllowInsecureAuthentication = true };

    private static SaslMechanism Mechanism(string name) => name switch
    {
        "PLAIN" => new SaslPlain("u", "p"),
        "LOGIN" => new SaslLogin("u", "p"),
        "CRAM-MD5" => new SaslCramMd5("u", "p"),
        "XOAUTH2" => new SaslXOAuth2("u", "t"),
        "OAUTHBEARER" => new SaslOAuthBearer("u", "t"),
        _ => throw new ArgumentOutOfRangeException(nameof(name)),
    };

    public static TheoryData<Protocol, string, int> Limits()
    {
        var data = new TheoryData<Protocol, string, int>();
        foreach (Protocol p in Enum.GetValues<Protocol>())
        {
            data.Add(p, "PLAIN", 3);
            data.Add(p, "LOGIN", 4);
            data.Add(p, "CRAM-MD5", 3);
            data.Add(p, "XOAUTH2", 4);
            data.Add(p, "OAUTHBEARER", 4);
        }

        return data;
    }

    private static string Greeting(Protocol p) => p switch { Protocol.Imap => "* OK [CAPABILITY IMAP4rev1 SASL-IR] hi\r\n", Protocol.Pop3 => "+OK hi\r\n", _ => "" };

    private static string Challenge(Protocol p, string text) => (p == Protocol.Smtp ? "334 " : "+ ") + text + "\r\n";

    private static string Success(Protocol p) => p switch { Protocol.Smtp => "235 ok\r\n", Protocol.Imap => "A0001 OK done\r\n", _ => "+OK done\r\n" };

    private static async Task Authenticate(Protocol protocol, ProtocolConnection c, SaslMechanism m, CancellationToken ct)
    {
        switch (protocol)
        {
            case Protocol.Smtp:
                Assert.Equal(235, (await new SmtpRawConnection(c).AuthenticateAsync(m, ct)).Code);
                break;
            case Protocol.Imap:
                var imap = new ImapRawConnection(c);
                await imap.ReadGreetingAsync(ct);
                Assert.True((await imap.AuthenticateAsync(m, ct)).IsOk);
                break;
            default:
                var pop = new Pop3RawConnection(c);
                await pop.ReadGreetingAsync(ct);
                Assert.True((await pop.AuthenticateAsync(m, ct)).IsOk);
                break;
        }
    }

    [Theory]
    [MemberData(nameof(Limits))]
    public async Task AServerMaySendOnlySoManyChallenges(Protocol protocol, string name, int limit)
    {
        // As many as the limit, then success: an extra or an error challenge is still taken.
        string script = Greeting(protocol) + string.Concat(Enumerable.Repeat(Challenge(protocol, ""), limit)) + Success(protocol);
        (ProtocolConnection ok, _) = ClientTestSupport.Scripted(script, Insecure);
        await Authenticate(protocol, ok, Mechanism(name), Ct);

        // One more, readable or not (SMTP and POP3 answer an unreadable one with "*" and read on).
        foreach (string text in new[] { "", "!" })
        {
            script = Greeting(protocol) + string.Concat(Enumerable.Repeat(Challenge(protocol, text), limit + 50)) + Success(protocol);
            (ProtocolConnection c, ScriptedStream wire) = ClientTestSupport.Scripted(script, Insecure);
            await Assert.ThrowsAsync<SaslException>(() => Authenticate(protocol, c, Mechanism(name), Ct));
            Assert.InRange(wire.SentText.Count(ch => ch == '\n'), 1, limit + 1);
            await Assert.ThrowsAsync<MailConnectionClosedException>(async () => await c.Reader.ReadLineAsync(Ct));
        }
    }

    [Theory]
    [InlineData(Protocol.Smtp)]
    [InlineData(Protocol.Imap)]
    [InlineData(Protocol.Pop3)]
    public async Task ARefusedSignInLeavesTheConnectionForAnotherMethod(Protocol protocol)
    {
        // XOAUTH2's error challenge, then the refusal; then PLAIN on the same connection.
        (string refused, string accepted) = protocol switch
        {
            Protocol.Smtp => ("535 5.7.8 no\r\n", "235 ok\r\n"),
            Protocol.Imap => ("A0001 NO no\r\n", "A0002 OK done\r\n"),
            _ => ("-ERR no\r\n", "+OK done\r\n"),
        };
        (ProtocolConnection c, ScriptedStream wire) = ClientTestSupport.Scripted(Greeting(protocol) + Challenge(protocol, "e30=") + refused + accepted, Insecure);
        var first = new SaslXOAuth2("u", "t");
        var second = new SaslPlain("u", "p");
        switch (protocol)
        {
            case Protocol.Smtp:
                var smtp = new SmtpRawConnection(c);
                Assert.Equal(535, (await smtp.AuthenticateAsync(first, Ct)).Code);
                Assert.Equal(235, (await smtp.AuthenticateAsync(second, Ct)).Code);
                break;
            case Protocol.Imap:
                var imap = new ImapRawConnection(c);
                await imap.ReadGreetingAsync(Ct);
                Assert.False((await imap.AuthenticateAsync(first, Ct)).IsOk);
                Assert.True((await imap.AuthenticateAsync(second, Ct)).IsOk);
                break;
            default:
                var pop = new Pop3RawConnection(c);
                await pop.ReadGreetingAsync(Ct);
                Assert.False((await pop.AuthenticateAsync(first, Ct)).IsOk);
                Assert.True((await pop.AuthenticateAsync(second, Ct)).IsOk);
                break;
        }

        Assert.Contains("PLAIN", wire.SentText, StringComparison.Ordinal);
    }

    // Repeats one line, cancelling after a number of reads. It ends after a bound, so that a client that does not look at the token
    // fails the test instead of hanging it.
    private sealed class FloodStream(string head, string line, int cancelAfter, CancellationTokenSource cts) : Stream
    {
        private readonly byte[] _head = Encoding.ASCII.GetBytes(head);
        private readonly byte[] _line = Encoding.ASCII.GetBytes(line);
        private long _pos;
        private int _reads;

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => _pos; set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) { }
        public override int Read(byte[] buffer, int offset, int count) => Fill(buffer.AsSpan(offset, count));
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) => new(Fill(buffer.Span));

        private int Fill(Span<byte> buffer)
        {
            if (++_reads == cancelAfter)
            {
                cts.Cancel();
            }

            if (_pos < _head.Length)
            {
                int n = Math.Min(buffer.Length, _head.Length - (int)_pos);
                _head.AsSpan((int)_pos, n).CopyTo(buffer);
                _pos += n;
                return n;
            }

            if (_reads > cancelAfter + 100)
            {
                return 0;
            }

            for (int i = 0; i < buffer.Length; i++)
            {
                buffer[i] = _line[(int)((_pos - _head.Length + i) % _line.Length)];
            }

            _pos += buffer.Length;
            return buffer.Length;
        }
    }

    [Theory]
    [InlineData(Protocol.Smtp)]
    [InlineData(Protocol.Imap)]
    [InlineData(Protocol.Pop3)]
    public async Task CancellingEndsASignInTheServerFloods(Protocol protocol)
    {
        // IMAP may put any number of untagged responses in between; SMTP and POP3 replies are bounded, so there the challenges flood.
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        string line = protocol == Protocol.Imap ? "* 1 EXISTS\r\n" : Challenge(protocol, "");
        var stream = new FloodStream(Greeting(protocol), line, protocol switch { Protocol.Smtp => 1, Protocol.Pop3 => 2, _ => 5 }, cts);
        ProtocolConnection c = ProtocolConnection.FromStream(stream, "localhost", Insecure);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Authenticate(protocol, c, new SaslCramMd5("u", "p"), cts.Token));
        await Assert.ThrowsAsync<MailConnectionClosedException>(async () => await c.Reader.ReadLineAsync(Ct));
    }

    [Theory]
    [InlineData(Protocol.Smtp)]
    [InlineData(Protocol.Imap)]
    [InlineData(Protocol.Pop3)]
    public async Task CancellingEndsASignInTheServerIsSilentOn(Protocol protocol)
    {
        (Stream client, Stream server) = ClientTestSupport.Pair();
        await using (server)
        {
            await server.WriteAsync(Encoding.ASCII.GetBytes(Greeting(protocol)), Ct);
            await server.FlushAsync(Ct);
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(Ct);
            cts.CancelAfter(TimeSpan.FromMilliseconds(200));
            ProtocolConnection c = ProtocolConnection.FromStream(client, "localhost", Insecure);
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Authenticate(protocol, c, new SaslCramMd5("u", "p"), cts.Token).WaitAsync(TimeSpan.FromSeconds(30), Ct));
            // Disposed: the pipe under it refuses further reads.
            await Assert.ThrowsAsync<InvalidOperationException>(() => c.Reader.ReadLineAsync(Ct).AsTask().WaitAsync(TimeSpan.FromSeconds(30), Ct));
        }
    }

    [Theory]
    [InlineData(Protocol.Smtp)]
    [InlineData(Protocol.Imap)]
    [InlineData(Protocol.Pop3)]
    public async Task TheSynchronousSignInRespectsTheTimeOut(Protocol protocol)
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var options = new ProtocolConnectionOptions { AllowInsecureAuthentication = true, ReadTimeout = TimeSpan.FromMilliseconds(300) };
        var endpoint = (IPEndPoint)listener.LocalEndpoint;
        using ProtocolConnection c = await ProtocolConnection.ConnectAsync(endpoint.Address.ToString(), endpoint.Port, options, Ct);
        using TcpClient server = await listener.AcceptTcpClientAsync(Ct);
        await server.GetStream().WriteAsync(Encoding.ASCII.GetBytes(Greeting(protocol)), Ct);
        var clock = Stopwatch.StartNew();
        Exception? thrown = Record.Exception(() =>
        {
            var m = new SaslCramMd5("u", "p");
            switch (protocol)
            {
                case Protocol.Smtp:
                    new SmtpRawConnection(c).Authenticate(m);
                    break;
                case Protocol.Imap:
                    var imap = new ImapRawConnection(c);
                    imap.ReadGreeting();
                    imap.Authenticate(m);
                    break;
                default:
                    var pop = new Pop3RawConnection(c);
                    pop.ReadGreeting();
                    pop.Authenticate(m);
                    break;
            }
        });
        Assert.True(thrown is IOException or TimeoutException, thrown?.ToString());
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(30));
    }
}
