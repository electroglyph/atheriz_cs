using Atheriz.Core.Network;
using Atheriz.Core.Settings;
using Atheriz.Core.Tests.Features.Regression;
using Atheriz.Core.Tests.Ported;

namespace Atheriz.Core.Tests.Features.Network;

// New pins for the async/bounded network output task. Source scans pin the
// removal of per-send Task.Run wrapping and the introduction of a bounded
// async outbound queue; behavioral pins cover ordering, convergence, and the
// async disconnect lifecycle.
[Collection("Ported")]
public sealed class AsyncNetworkOutputTests
{
    private sealed class OrderWriter : ITelnetWriter
    {
        public readonly List<string> Writes = [];
        private readonly object _gate = new();
        public void Write(string text) { lock (_gate) Writes.Add(text); }
        public void Iac(byte cmd, byte opt) { }
        public void Close() { }
        public int? GetWriteBufferSize() => null;
        public void SetExtCallback(byte opt, Action<int, int> callback) { }
        public string? GetPeerHost() => "127.0.0.1";
        public int Count { get { lock (_gate) return Writes.Count; } }
        public List<string> Snapshot() { lock (_gate) return new List<string>(Writes); }
    }

    [Fact]
    public void WebSocketSend_DoesNotWrapWithTaskRun()
    {
        var src = SourceScan.Read("src", "Atheriz.Core", "Network", "WebSocketProtocol.cs");
        var region = SourceScan.Region(src, "public override void SendCommand");
        Assert.DoesNotContain("Task.Run((", region);
    }

    [Fact]
    public void WebSocketClose_DoesNotWrapWithTaskRun()
    {
        var src = SourceScan.Read("src", "Atheriz.Core", "Network", "WebSocketProtocol.cs");
        var region = SourceScan.Region(src, "public override void Close()");
        Assert.DoesNotContain("Task.Run((", region);
    }

    [Fact]
    public void ConnectionManager_ExposesDisconnectAsync()
    {
        var method = typeof(ConnectionManager).GetMethod("DisconnectAsync");
        Assert.NotNull(method);
    }

    [Fact]
    public void BaseConnection_ExposesCloseAsync()
    {
        var method = typeof(BaseConnection).GetMethod("CloseAsync");
        Assert.NotNull(method);
    }

    [Fact]
    public void TelnetOffloop_UsesBoundedQueue()
    {
        var src = SourceScan.Read("src", "Atheriz.Core", "Network", "TelnetProtocol.cs");
        Assert.Contains("_outbound", src);
    }

    [Fact]
    public void TelnetOffloop_PreservesFifoOrder()
    {
        using var env = GlobalTestEnv.Enter();
        var writer = new OrderWriter();
        var conn = new TelnetConnection(new object(), writer) { ClientHost = "10.10.10.10" };
        try
        {
            var sender = new Thread(() =>
            {
                for (int i = 0; i < 20; i++)
                    conn.SendCommand("text", new List<object?> { $"msg-{i:D2}" }, new Dictionary<string, object?>());
            });
            sender.Start();
            sender.Join();
            var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(10);
            while (writer.Count < 20 && DateTime.UtcNow < deadline)
                Thread.Sleep(10);
            var got = writer.Snapshot();
            Assert.Equal(20, got.Count);
            for (int i = 0; i < 20; i++)
                Assert.Contains($"msg-{i:D2}", got[i]);
        }
        finally { try { conn.Dispose(); } catch { } }
    }

    private sealed class HangingWebSocket : System.Net.WebSockets.WebSocket
    {
        private int _aborts;
        public int AbortCount => Volatile.Read(ref _aborts);
        public override System.Net.WebSockets.WebSocketCloseStatus? CloseStatus => null;
        public override string? CloseStatusDescription => null;
        public override System.Net.WebSockets.WebSocketState State => System.Net.WebSockets.WebSocketState.Open;
        public override string? SubProtocol => null;
        public override void Abort() { Interlocked.Increment(ref _aborts); }
        public override void Dispose() { }
        public override Task CloseAsync(System.Net.WebSockets.WebSocketCloseStatus status, string? description, CancellationToken ct) => Task.CompletedTask;
        public override Task CloseOutputAsync(System.Net.WebSockets.WebSocketCloseStatus status, string? description, CancellationToken ct) => Task.CompletedTask;
        public override Task<System.Net.WebSockets.WebSocketReceiveResult> ReceiveAsync(ArraySegment<byte> buffer, CancellationToken c) =>
            Task.FromResult(new System.Net.WebSockets.WebSocketReceiveResult(0, System.Net.WebSockets.WebSocketMessageType.Text, true));
        public override async Task SendAsync(ArraySegment<byte> buffer, System.Net.WebSockets.WebSocketMessageType type, bool endOfMessage, CancellationToken ct)
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, ct).ConfigureAwait(false);
        }
    }

    [Fact]
    public void WebSocketSend_SlowPeer_ReturnsPromptlyAndAborts()
    {
        using var env = GlobalTestEnv.Enter();
        var socket = new HangingWebSocket();
        var conn = new WebSocketConnection(socket, "slow", null, "9.9.9.9");
        try
        {
            var sw = System.Diagnostics.Stopwatch.StartNew();
            conn.SendCommand("text", new List<object?> { "hang" }, new Dictionary<string, object?>());
            sw.Stop();
            Assert.True(sw.Elapsed < TimeSpan.FromSeconds(2), $"send must not block on a wedged peer (took {sw.Elapsed})");
            var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(15);
            while (socket.AbortCount == 0 && DateTime.UtcNow < deadline)
                Thread.Sleep(20);
            Assert.Equal(1, socket.AbortCount);
            deadline = DateTime.UtcNow + TimeSpan.FromSeconds(15);
            while (conn.PendingCount != 0 && DateTime.UtcNow < deadline)
                Thread.Sleep(20);
            Assert.Equal(0, conn.PendingCount);
        }
        finally { try { conn.Dispose(); } catch { } }
    }

    private sealed class CountingWebSocket : System.Net.WebSockets.WebSocket
    {
        private int _sends;
        public int SendCount => Volatile.Read(ref _sends);
        public override System.Net.WebSockets.WebSocketCloseStatus? CloseStatus => null;
        public override string? CloseStatusDescription => null;
        public override System.Net.WebSockets.WebSocketState State => System.Net.WebSockets.WebSocketState.Open;
        public override string? SubProtocol => null;
        public override void Abort() { }
        public override void Dispose() { }
        public override Task CloseAsync(System.Net.WebSockets.WebSocketCloseStatus status, string? description, CancellationToken ct) => Task.CompletedTask;
        public override Task CloseOutputAsync(System.Net.WebSockets.WebSocketCloseStatus status, string? description, CancellationToken ct) => Task.CompletedTask;
        public override Task<System.Net.WebSockets.WebSocketReceiveResult> ReceiveAsync(ArraySegment<byte> buffer, CancellationToken c) =>
            Task.FromResult(new System.Net.WebSockets.WebSocketReceiveResult(0, System.Net.WebSockets.WebSocketMessageType.Text, true));
        public override Task SendAsync(ArraySegment<byte> buffer, System.Net.WebSockets.WebSocketMessageType type, bool endOfMessage, CancellationToken ct)
        {
            Interlocked.Increment(ref _sends);
            return Task.CompletedTask;
        }
    }

    [Fact]
    public async Task DisconnectAsync_WebSocket_RemovesClosesAndDisposes()
    {
        using var env = GlobalTestEnv.Enter();
        var mgr = PortedHelpers.MakeManager();
        var prev = ConnectionManager.GlobalInstance;
        ConnectionManager.GlobalInstance = mgr;
        try
        {
            var socket = new CountingWebSocket();
            var conn = new WebSocketConnection(socket, "disc", null, "9.9.9.9");
            Assert.True(mgr.RegisterConnection("disc", conn));
            var sw = System.Diagnostics.Stopwatch.StartNew();
            await mgr.DisconnectAsync(conn).WaitAsync(TimeSpan.FromSeconds(15));
            sw.Stop();
            Assert.True(sw.Elapsed < TimeSpan.FromSeconds(10), "async disconnect must stay bounded");
            Assert.Equal(0, mgr.ConnectionCount);
            Assert.True(conn.IsClosing);
            Assert.Equal(0, conn.PendingCount);
        }
        finally
        {
            mgr.Atp.Stop(wait: false);
            ConnectionManager.GlobalInstance = prev;
        }
    }

    private sealed class GateWriter : ITelnetWriter
    {
        public readonly List<string> Writes = [];
        public readonly ManualResetEventSlim Gate = new(true);
        private readonly object _gate = new();
        public void Write(string text) { Gate.Wait(); lock (_gate) Writes.Add(text); }
        public void Iac(byte cmd, byte opt) { }
        public void Close() { }
        public int? GetWriteBufferSize() => null;
        public void SetExtCallback(byte opt, Action<int, int> callback) { }
        public string? GetPeerHost() => "10.10.10.10";
        public int Count { get { lock (_gate) return Writes.Count; } }
    }

    [Fact]
    public void TelnetOffloop_SlowPeer_EnqueueDoesNotBlock()
    {
        using var env = GlobalTestEnv.Enter();
        var writer = new GateWriter();
        writer.Gate.Reset();
        var conn = new TelnetConnection(new object(), writer) { ClientHost = "10.10.10.10" };
        try
        {
            var sw = System.Diagnostics.Stopwatch.StartNew();
            var sender = new Thread(() => conn.SendCommand("text", new List<object?> { "gated" }, new Dictionary<string, object?>()));
            sender.Start();
            sender.Join();
            sw.Stop();
            Assert.True(sw.Elapsed < TimeSpan.FromSeconds(2), $"off-loop send must not block on a wedged peer (took {sw.Elapsed})");
            var inflight = (int)typeof(TelnetConnection).GetField("_inflight", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!.GetValue(conn)!;
            Assert.Equal(1, inflight);
            writer.Gate.Set();
            var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(10);
            while (writer.Count < 1 && DateTime.UtcNow < deadline)
                Thread.Sleep(10);
            Assert.Equal(1, writer.Count);
        }
        finally { writer.Gate.Set(); try { conn.Dispose(); } catch { } }
    }

    [Fact]
    public void TelnetOffloop_QueueBound_ShedsPastCapacity()
    {
        using var env = GlobalTestEnv.Enter();
        var writer = new GateWriter();
        writer.Gate.Reset();
        var conn = new TelnetConnection(new object(), writer) { ClientHost = "10.10.10.10" };
        try
        {
            var sender = new Thread(() =>
            {
                for (int i = 0; i < 40; i++)
                    conn.SendCommand("text", new List<object?> { $"q-{i:D2}" }, new Dictionary<string, object?>());
            });
            sender.Start();
            sender.Join();
            var inflight = (int)typeof(TelnetConnection).GetField("_inflight", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!.GetValue(conn)!;
            Assert.True(inflight <= 32, $"queue must stay bounded (inflight={inflight})");
            writer.Gate.Set();
            var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(15);
            while (Volatile.Read(ref inflight) != 0 && DateTime.UtcNow < deadline)
            {
                Thread.Sleep(10);
                inflight = (int)typeof(TelnetConnection).GetField("_inflight", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!.GetValue(conn)!;
            }
            Assert.Equal(0, conn.PendingBytes);
            Assert.True(writer.Count <= 32, $"shed messages must not be delivered (got {writer.Count})");
            Assert.True(writer.Count > 0, "queued messages must drain in order");
            var got = new List<string>(writer.Writes);
            for (int i = 1; i < got.Count; i++)
            {
                int prev = int.Parse(got[i - 1].Substring(2, 2));
                int cur = int.Parse(got[i].Substring(2, 2));
                Assert.True(cur > prev, $"drained writes must stay FIFO (got {got[i - 1]} before {got[i]})");
            }
        }
        finally { writer.Gate.Set(); try { conn.Dispose(); } catch { } }
    }

    [Fact]
    public void TelnetOffloop_BackpressureExceeded_ClosesWithoutQueue()
    {
        using var env = GlobalTestEnv.Enter();
        var writer = new OrderWriter();
        var conn = new TelnetConnection(new object(), writer) { ClientHost = "10.10.10.10" };
        try
        {
            conn.Limiter.TryReserve(AtherizSettings.Global.TelnetMaxPendingBytes);
            var sender = new Thread(() => conn.SendCommand("text", new List<object?> { "overflow" }, new Dictionary<string, object?>()));
            sender.Start();
            sender.Join();
            var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(5);
            while (!conn.IsClosing && DateTime.UtcNow < deadline)
                Thread.Sleep(10);
            Assert.True(conn.IsClosing);
            // The refused message never reaches the queue: only the ordered
            // close marker (if any) drains. No payload write is delivered.
            deadline = DateTime.UtcNow + TimeSpan.FromSeconds(5);
            int inflight;
            do
            {
                Thread.Sleep(10);
                inflight = (int)typeof(TelnetConnection).GetField("_inflight", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!.GetValue(conn)!;
            } while (inflight != 0 && DateTime.UtcNow < deadline);
            Assert.Equal(0, inflight);
            Assert.Empty(writer.Snapshot());
        }
        finally { try { conn.Dispose(); } catch { } }
    }
}
