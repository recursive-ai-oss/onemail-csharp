using System.Net;
using System.Net.Sockets;
using System.Text;
using RecursiveAI.OneMail.Client.Imap;
using RecursiveAI.OneMail.Client.Imap.Protocol;
using RecursiveAI.OneMail.Client.Protocol;

namespace RecursiveAI.OneMail.Tests.Client;

// A server that sends untagged responses and never completes the command: the read time-out does not end that, since data keeps coming.
public class ImapUntaggedLimitTests
{
    private const string Head = "* PREAUTH [CAPABILITY IMAP4rev1 IDLE] ready\r\n";
    private const string Selected = "* 1 EXISTS\r\nA0001 OK [READ-WRITE] done\r\n";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    // Plays head, then unit again and again; with no unit it stays silent until the read is cancelled. Like a buffering stream it does
    // not look at the token while it has data.
    private sealed class EndlessStream(string head, string? unit) : Stream
    {
        private readonly byte[] _head = Encoding.ASCII.GetBytes(head);
        private readonly byte[]? _unit = unit is null ? null : Encoding.ASCII.GetBytes(unit);

        public long Served { get; private set; }

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (_unit is null && Served >= _head.Length)
            {
                await Task.Delay(Timeout.Infinite, cancellationToken);
            }

            return Read(buffer.Span);
        }

        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

        public override int Read(Span<byte> buffer)
        {
            int n = 0;
            for (; n < buffer.Length && (Served < _head.Length || _unit is not null); n++, Served++)
            {
                buffer[n] = Served < _head.Length ? _head[Served] : _unit![(Served - _head.Length) % _unit.Length];
            }

            return n;
        }

        public override void Write(byte[] buffer, int offset, int count) { }
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default) => ValueTask.CompletedTask;
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
    }

    private static async Task<(ImapClient Client, EndlessStream Stream)> OpenAsync(string head, string? unit, long limit = 1L << 40, TimeSpan? readTimeout = null)
    {
        var stream = new EndlessStream(Head + head, unit);
        var options = new ProtocolConnectionOptions { Limits = new ProtocolLimits { MaxUntaggedSize = limit }, ReadTimeout = readTimeout ?? TimeSpan.FromMinutes(2) };
        ImapClient c = await ImapClient.FromConnectionAsync(ProtocolConnection.FromStream(stream, "localhost", options), new ImapClientOptions { StartTls = ImapStartTlsMode.Never }, Ct);
        if (head.StartsWith(Selected, StringComparison.Ordinal))
        {
            await c.SelectAsync("INBOX", cancellationToken: Ct);
        }

        return (c, stream);
    }

    private static Task Run(ImapClient c, string command, CancellationToken ct) => command switch
    {
        "fetch" => Task.Run(() => c.Fetch(ImapSet.All, new ImapFetchQuery { Flags = true }), ct),
        "stream" => Task.Run(
            async () =>
            {
                await foreach (ImapMessage m in c.FetchAsync(ImapSet.All, new ImapFetchQuery { Flags = true }, cancellationToken: ct))
                {
                }
            },
            ct),
        "list" => c.ListAsync(cancellationToken: ct).AsTask(),
        _ => c.NoopAsync(ct).AsTask(),
    };

    private const string FetchLine = "* 1 FETCH (FLAGS (\\Seen))\r\n";
    private const string ListLine = "* LIST () \"/\" m\r\n";
    private const string UnknownLine = "* XFOO a b c\r\n";

    [Theory]
    [InlineData("fetch", FetchLine)]
    [InlineData("stream", UnknownLine)]
    [InlineData("list", ListLine)]
    [InlineData("noop", UnknownLine)]
    public async Task AServerThatNeverStopsRunsIntoTheLimit(string command, string unit)
    {
        (ImapClient c, EndlessStream s) = await OpenAsync(Selected, unit, limit: 1 << 20);
        MailProtocolLimitException e = await Assert.ThrowsAsync<MailProtocolLimitException>(() => Run(c, command, Ct));
        Assert.Contains("MaxUntaggedSize", e.Message, StringComparison.Ordinal);
        Assert.InRange(s.Served, 1, 1 << 20);
        await Assert.ThrowsAsync<MailConnectionClosedException>(() => c.NoopAsync(Ct).AsTask());
    }

    [Fact]
    public async Task ALineOfManyValuesCountsForWhatKeepingItTakes()
    {
        // 500 attributes in 1,000 bytes: kept, they take some twenty times their length.
        (ImapClient c, EndlessStream s) = await OpenAsync(Selected, "* LIST (" + string.Join(' ', Enumerable.Repeat("a", 500)) + ") \"/\" m\r\n", limit: 1 << 20);
        await Assert.ThrowsAsync<MailProtocolLimitException>(() => Run(c, "list", Ct));
        Assert.InRange(s.Served, 1, 100_000);
    }

    [Fact]
    public async Task MessagesHandedOutOneByOneDoNotCount()
    {
        string lines = string.Concat(Enumerable.Repeat(FetchLine, 2_000));
        (ImapClient c, _) = await OpenAsync(Selected + lines + "A0002 OK done\r\n", null, limit: 10_000);
        int n = 0;
        await foreach (ImapMessage m in c.FetchAsync(ImapSet.All, new ImapFetchQuery { Flags = true }, cancellationToken: Ct))
        {
            n++;
        }

        Assert.Equal(2_000, n);
    }

    [Fact]
    public async Task TheRawLayerCountsWhatItKeepsAndNotWhatACallbackTakes()
    {
        var options = new ProtocolConnectionOptions { Limits = new ProtocolLimits { MaxUntaggedSize = 10_000 } };
        string script = string.Concat(Enumerable.Repeat(UnknownLine, 500)) + "A0001 OK done\r\n" + string.Concat(Enumerable.Repeat(UnknownLine, 500)) + "A0002 OK done\r\n";
        using var raw = new ImapRawConnection(ProtocolConnection.FromStream(new EndlessStream(script, null), "localhost", options));
        int seen = 0;
        await raw.ExecuteAsync(ImapCommand.Create("NOOP"), null, _ => seen++, Ct);
        Assert.Equal(500, seen);
        await Assert.ThrowsAsync<MailProtocolLimitException>(() => raw.ExecuteAsync(ImapCommand.Create("NOOP"), cancellationToken: Ct).AsTask());
    }

    // Over a socket, as in use: the server writes head, then unit for as long as it is read.
    [Theory]
    [InlineData("stream", FetchLine)]
    [InlineData("list", ListLine)]
    [InlineData("noop", UnknownLine)]
    [InlineData("stream", null)]
    [InlineData("list", null)]
    [InlineData("noop", null)]
    public async Task CancellingEndsTheCall(string command, string? unit)
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        using var done = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var flooding = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task server = Serve(listener, unit, flooding, done.Token);

        var options = new ProtocolConnectionOptions { Limits = new ProtocolLimits { MaxUntaggedSize = 1L << 40 } };
        ProtocolConnection conn = await ProtocolConnection.ConnectAsync("127.0.0.1", ((IPEndPoint)listener.LocalEndpoint).Port, options, Ct);
        await using ImapClient c = await ImapClient.FromConnectionAsync(conn, new ImapClientOptions { StartTls = ImapStartTlsMode.Never }, Ct);
        if (command == "stream")
        {
            await c.SelectAsync("INBOX", cancellationToken: Ct);
        }

        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        Task call = Run(c, command, cancel.Token);
        await flooding.Task.WaitAsync(Ct);
        cancel.CancelAfter(50);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => call.WaitAsync(TimeSpan.FromSeconds(30), Ct));
        done.Cancel();
        await server;
    }

    private static async Task Serve(TcpListener listener, string? unit, TaskCompletionSource flooding, CancellationToken done)
    {
        try
        {
            using TcpClient client = await listener.AcceptTcpClientAsync(done);
            NetworkStream s = client.GetStream();
            await s.WriteAsync(Encoding.ASCII.GetBytes(Head), done);

            // Answer the SELECT, if one comes, and leave the command after it unanswered.
            using var commands = new StreamReader(s, Encoding.ASCII);
            string? line = await commands.ReadLineAsync(done);
            if (line?.Contains("SELECT", StringComparison.Ordinal) == true)
            {
                await s.WriteAsync(Encoding.ASCII.GetBytes("* 1 EXISTS\r\n" + line[..line.IndexOf(' ', StringComparison.Ordinal)] + " OK done\r\n"), done);
                await commands.ReadLineAsync(done);
            }

            flooding.SetResult();
            byte[] block = unit is null ? [] : Encoding.ASCII.GetBytes(string.Concat(Enumerable.Repeat(unit, 512)));
            while (block.Length > 0)
            {
                await s.WriteAsync(block, done);
            }

            await Task.Delay(Timeout.Infinite, done);
        }
        catch (Exception e) when (e is OperationCanceledException or IOException)
        {
            // The client has gone, or the test is over.
        }
    }

    [Fact]
    public async Task IdleEndsAfterAStopThatAFloodingServerIgnores()
    {
        (ImapClient c, _) = await OpenAsync(Selected + "+ idling\r\n", UnknownLine, limit: 1 << 20);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        stop.CancelAfter(50);
        await Assert.ThrowsAsync<MailProtocolLimitException>(() => Idle(c, stop.Token));
    }

    [Theory]
    [InlineData("+ idling\r\n")]
    [InlineData("")]
    public async Task IdleEndsAfterAStopThatASilentServerIgnores(string continuation)
    {
        (ImapClient c, _) = await OpenAsync(Selected + continuation, null, readTimeout: TimeSpan.FromMilliseconds(300));
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        stop.CancelAfter(50);
        await Assert.ThrowsAsync<TimeoutException>(() => Idle(c, stop.Token));
    }

    // Gives one chunk to each read and then stays silent. Like a socket, it looks at the token before it reads.
    private sealed class ChunkStream(params string[] chunks) : Stream
    {
        private int _next;

        public bool Disposed { get; private set; }

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (_next == chunks.Length)
            {
                await Task.Delay(Timeout.Infinite, cancellationToken);
            }

            return Encoding.ASCII.GetBytes(chunks[_next++], buffer.Span);
        }

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) { }
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default) => ValueTask.CompletedTask;
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        protected override void Dispose(bool disposing)
        {
            Disposed = true;
            base.Dispose(disposing);
        }
    }

    private static async Task<ImapClient> OpenAsync(ChunkStream stream)
    {
        var options = new ProtocolConnectionOptions { ReadTimeout = TimeSpan.FromMilliseconds(300) };
        ImapClient c = await ImapClient.FromConnectionAsync(ProtocolConnection.FromStream(stream, "localhost", options), new ImapClientOptions { StartTls = ImapStartTlsMode.Never }, Ct);
        await c.SelectAsync("INBOX", cancellationToken: Ct);
        return c;
    }

    [Fact]
    public async Task TimeTheCallerSpendsOnAnEventIsNotTheServersAfterAStop()
    {
        var stream = new ChunkStream(Head, Selected, "+ idling\r\n* 2 EXISTS\r\n", "A0002 OK done\r\n");
        ImapClient c = await OpenAsync(stream);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        await foreach (ImapEvent e in c.IdleAsync(stop: stop.Token))
        {
            await stop.CancelAsync();
            await Task.Delay(TimeSpan.FromMilliseconds(900), Ct);
        }

        Assert.False(stream.Disposed);
    }

    [Fact]
    public async Task LeavingAFetchThatTheServerDoesNotFinishClosesTheConnection()
    {
        var stream = new ChunkStream(Head, Selected, FetchLine);
        ImapClient c = await OpenAsync(stream);
        await Assert.ThrowsAsync<TimeoutException>(async () =>
        {
            await foreach (ImapMessage m in c.FetchAsync(ImapSet.All, new ImapFetchQuery { Flags = true }, cancellationToken: Ct))
            {
                break;
            }
        });
        Assert.True(stream.Disposed);
    }

    [Fact]
    public async Task LeavingAnIdleThatTheServerDoesNotEndClosesTheConnection()
    {
        var stream = new ChunkStream(Head, Selected, "+ idling\r\n* 2 EXISTS\r\n");
        ImapClient c = await OpenAsync(stream);
        await foreach (ImapEvent e in c.IdleAsync(stop: Ct))
        {
            break;
        }

        Assert.True(stream.Disposed);
    }

    private static async Task Idle(ImapClient c, CancellationToken stop)
    {
        await foreach (ImapEvent e in c.IdleAsync(stop: stop))
        {
        }
    }
}
