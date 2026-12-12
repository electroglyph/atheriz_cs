using System.Net.WebSockets;
using System.Text.Json.Nodes;
using Atheriz.Core.Commands.UnloggedIn;
using Atheriz.Core.Network;
using Atheriz.Core.Objects;
using Atheriz.Server.Hosting;

namespace Atheriz.Server.Gateway;

internal sealed class WorkerConnections(ConnectionManager manager, PipeLink pipe, GameTokenService tokens)
{
    private readonly Dictionary<long, BaseConnection> _clients = [];

    internal void Open(long id, PeerInfo peer, Binding? saved = null)
    {
        string name = $"conn_{id}";
        BaseConnection connection = peer.Telnet
            ? new TelnetConnection(TextReader.Null, new RemoteTelnet(pipe, id, peer.Host), name)
            : new WebSocketConnection(new RemoteSocket(pipe, id), name, clientHost: peer.Host);
        if (!manager.RegisterConnection(name, connection))
        {
            connection.Dispose();
            pipe.Send(new(Kind.Close, id));
            return;
        }
        _clients.Add(id, connection);
        if (saved is not null)
        {
            if (!Restore(connection, saved))
            {
                _clients.Remove(id);
                manager.Disconnect(connection);
                pipe.Send(new(Kind.Close, id));
            }
            return;
        }
        if (peer.Telnet)
            manager.Dispatch(connection, "client_ready", [], []);
        else if (peer.Token is { Length: > 0 } token && tokens.Resolve(token) is { } account)
            ConnectCommand.AttachAuthenticatedSession(connection, account);
    }

    private static bool Restore(BaseConnection connection, Binding saved)
    {
        var session = connection.Session;
        connection.ConnectedAtUtc = saved.Opened;
        connection.FailedLoginAttempts = saved.Attempts;
        session.TermWidth = saved.Width;
        session.TermHeight = saved.Height;
        session.MapWidth = saved.Columns;
        session.MapHeight = saved.Rows;
        session.ScreenReader = saved.Reader;
        session.LastPuppet = saved.LastPuppet is int last ? ObjectRegistry.GetSingle(last) : null;
        if (connection is TelnetConnection telnet && saved.Features is { } features) telnet.Features = features;
        if (saved.Account is int accountId)
        {
            if (ObjectRegistry.GetSingle(accountId) is not Account { IsBanned: false, IsDeleted: false } account ||
                saved.Puppet is not int id || !account.Characters.Contains(id) ||
                ObjectRegistry.GetSingle(id) is not { IsDeleted: false, IsBanned: false } character) return false;
            try { if (!account.AtPrePuppet(character)) return false; }
            catch (Exception ex)
            {
                AtherizLogger.LogError($"Could not restore character {id}: {ex.Message}");
                return false;
            }
            session.Account = account;
            if (!SessionPuppetHelper.TryAttach(connection, character)) return false;
            if (character.ResolveLocationObject() is Node room) room.AddExitsForObject(character);
            character.RegisterPresence(resuming: true);
        }
        session.ConnectedAt = saved.Connected;
        session.ConnTime = saved.Since;
        session.SecondsPlayed = saved.Played;
        if (connection is TelnetConnection restored) restored.RefreshCommandList();
        return true;
    }

    internal bool CanRestart => _clients.Values.All(c => c.Session.CanHandoff);

    internal void CheckSessions()
    {
        foreach (var connection in _clients.Values)
        {
            if (!connection.Session.CanHandoff)
                throw new InvalidOperationException($"Cannot restart while {connection.SessionId} is in a prompt, guest session or puppet transition.");
            if (connection.HasQueuedInput || connection is TelnetConnection { Writing: true } or WebSocketConnection { PendingCount: > 0 })
                throw new InvalidOperationException($"Pending traffic on {connection.SessionId}. Try again.");
        }
    }

    internal IEnumerable<Frame> Capture()
    {
        foreach (var (id, connection) in _clients)
        {
            var s = connection.Session;
            var telnet = connection as TelnetConnection;
            yield return Frame.Json(Kind.Snapshot, id, new Binding(new(connection.ClientHost, telnet is not null),
                s.AccountId, s.Puppet?.Id, s.LastPuppet?.Id, s.TermWidth, s.TermHeight, s.MapWidth, s.MapHeight,
                s.ScreenReader, s.ConnTime, s.SecondsPlayed, s.ConnectedAt, connection.ConnectedAtUtc,
                connection.FailedLoginAttempts, telnet?.Features));
        }
    }

    internal async Task DispatchAsync(Frame frame)
    {
        long id = frame.Id;
        if (!_clients.TryGetValue(id, out var client)) return;
        switch (frame.Kind)
        {
            case Kind.Close:
                _clients.Remove(id);
                await manager.DisconnectAsync(client);
                break;
            case Kind.Web:
                manager.HandleCommand(client, frame.Text);
                break;
            case Kind.Text:
                manager.Dispatch(client, "text", [frame.Text], []);
                break;
            case Kind.Resize:
                var size = frame.Read<int[]>();
                (client.Session.TermHeight, client.Session.TermWidth) = TelnetProtocol.ClampNaws(size[0], size[1]);
                break;
            case Kind.Gmcp when client is TelnetConnection telnet:
                var message = frame.Read<JsonArray>();
                if (message[0]?.GetValue<string>() is { } package) telnet.ReceiveAtherizGmcp(package, message[1]);
                break;
            case Kind.Barrier:
                _ = client.WhenInputDrained().ContinueWith(_ => pipe.TrySend(new(Kind.Drained, id)),
                    CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
                break;
        }
    }

    private sealed class RemoteTelnet(PipeLink pipe, long id, string host) : ITelnetWriter, IGmcpWriter
    {
        public bool Enabled => true;
        public string GetPeerHost() => host;
        public int? GetWriteBufferSize() => 0;
        public void SetExtCallback(byte opt, Action<int, int> callback) { }
        public void Write(string text) => pipe.Send(new(Kind.Text, id, Encoding.UTF8.GetBytes(text)));
        public void Iac(byte cmd, byte opt) => pipe.Send(new(Kind.Echo, id, [cmd, opt]));
        public void IacWithText(byte cmd, byte opt, string text) =>
            pipe.Send(new(Kind.Prompt, id, [cmd, opt, .. Encoding.UTF8.GetBytes(text)]));
        public void Close() => pipe.TrySend(new(Kind.Close, id));
        public Task SendAsync(byte[] body)
        {
            pipe.Send(new(Kind.Gmcp, id, body));
            return Task.CompletedTask;
        }
    }

    // Only output is consumed through WebSocketConnection. Input arrives on the shared reader.
    private sealed class RemoteSocket(PipeLink pipe, long id) : WebSocket
    {
        private int _closed;
        public override WebSocketCloseStatus? CloseStatus => null;
        public override string? CloseStatusDescription => null;
        public override WebSocketState State => _closed == 0 ? WebSocketState.Open : WebSocketState.Closed;
        public override string? SubProtocol => null;
        public override void Abort()
        {
            if (Interlocked.Exchange(ref _closed, 1) == 0) pipe.TrySend(new(Kind.Close, id));
        }
        public override void Dispose() => Abort();
        public override Task CloseAsync(WebSocketCloseStatus closeStatus, string? statusDescription, CancellationToken cancellationToken)
        {
            Abort();
            return Task.CompletedTask;
        }
        public override Task CloseOutputAsync(WebSocketCloseStatus closeStatus, string? statusDescription, CancellationToken cancellationToken) =>
            CloseAsync(closeStatus, statusDescription, cancellationToken);
        public override Task<WebSocketReceiveResult> ReceiveAsync(ArraySegment<byte> buffer, CancellationToken cancellationToken) =>
            throw new NotSupportedException();
        public override Task SendAsync(ArraySegment<byte> buffer, WebSocketMessageType messageType, bool endOfMessage, CancellationToken cancellationToken)
        {
            byte[] bytes = buffer.Array is { } data && data.Length == buffer.Count ? data : buffer.ToArray();
            if (!pipe.TrySend(new(Kind.Web, id, bytes))) Abort();
            return Task.CompletedTask;
        }
    }
}
