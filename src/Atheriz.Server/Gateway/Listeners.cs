using System.Collections.Concurrent;
using System.Net.WebSockets;
using Atheriz.Core.Network;
using telnet_cs.Server;
using Yarp.ReverseProxy.Forwarder;

namespace Atheriz.Server.Gateway;

internal sealed partial class Gateway
{
    private async Task<long> AdmitAsync(string host, CancellationToken token)
    {
        long id = Interlocked.Increment(ref _nextId);
        TaskCompletionSource<bool> check = new(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (_gate)
        {
            if (_paused || _active is null ||
                (settings.MaxTotalConnections > 0 && _checks.Count + _players.Count >= settings.MaxTotalConnections) ||
                !_active.Link.TrySend(new(Kind.Check, id, Encoding.UTF8.GetBytes(host)))) return 0;
            _checks.Add(id, check);
        }
        try
        {
            if (await check.Task.WaitAsync(TimeSpan.FromSeconds(10), token)) return id;
        }
        catch (TimeoutException) { }
        catch (OperationCanceledException) { }
        lock (_gate) _checks.Remove(id);
        return 0;
    }

    private void Open(Player client, PeerInfo info)
    {
        lock (_gate)
        {
            _checks.Remove(client.Id);
            if (_paused || _active is null) throw new IOException("Game unavailable.");
            _active.Link.Send(Frame.Json(Kind.Open, client.Id, info));
            _players.Add(client.Id, client);
        }
    }

    internal async Task WebAsync(HttpContext context)
    {
        if (!Ready) { context.Response.StatusCode = 503; return; }
        if (!context.WebSockets.IsWebSocketRequest) { context.Response.StatusCode = 400; return; }
        var stopping = context.RequestServices.GetRequiredService<IHostApplicationLifetime>().ApplicationStopping;
        string host = context.Connection.RemoteIpAddress?.ToString() ?? "?";
        long id = await AdmitAsync(host, stopping);
        if (id == 0) { context.Response.StatusCode = 403; return; }
        try
        {
            using var socket = await context.WebSockets.AcceptWebSocketAsync();
            var client = new Player(id, settings, socket, null);
            Open(client, new(host, false, context.Request.Query["token"]));
            var output = client.SendAsync(stopping);
            try
            {
                byte[] buffer = new byte[8192];
                using var message = new MemoryStream();
                while (!stopping.IsCancellationRequested)
                {
                    var part = await socket.ReceiveAsync(buffer.AsMemory(), stopping);
                    if (part.MessageType == WebSocketMessageType.Close) break;
                    if (message.Length + part.Count > settings.WebsocketMaxMessageSize)
                    {
                        await socket.CloseOutputAsync(WebSocketCloseStatus.MessageTooBig, "Message too large", stopping);
                        break;
                    }
                    message.Write(buffer, 0, part.Count);
                    if (!part.EndOfMessage) continue;
                    Input(new(Kind.Web, id, message.ToArray()));
                    message.SetLength(0);
                }
            }
            finally
            {
                Remove(client);
                await output;
            }
        }
        catch (Exception ex) when (ex is OperationCanceledException or WebSocketException or IOException) { }
        finally { lock (_gate) _checks.Remove(id); }
    }

    internal async Task TelnetAsync(CancellationToken stopping)
    {
        var hosts = new ConcurrentQueue<string?>();
        using var cert = settings.TelnetTlsEnabled ? TelnetProtocol.BuildTelnetSslContext(settings) : null;
        var options = TelnetProtocol.BuildServerOptions(settings, cert, peer =>
        {
            hosts.Enqueue(TelnetProtocol.HostOf(peer));
            return new AcceptDecision(Ready);
        });
        using var server = new TelnetServer(settings.TelnetPort, options);
        server.Start();
        using var registration = stopping.Register(server.Stop);
        await TelnetProtocol.AcceptClientsAsync(server, hosts, stopping, HandleTelnetAsync);
    }

    private async Task HandleTelnetAsync(TelnetServer server, ServerSession pending, string host, CancellationToken token)
    {
        using var raw = pending;
        long id = await AdmitAsync(host, token);
        if (id == 0) return;
        try
        {
            using var session = await server.NegotiateAsync(pending, token);
            using var writer = new TelnetCsWriter(session, host);
            using var reader = new TelnetSessionReader(session, token);
            await writer.WriteAsync("\r\n\e[1;1H\e[2J", token);
            var client = new Player(id, settings, null, writer);
            Open(client, new(host, true));
            var output = client.SendAsync(token);
            try
            {
                session.GmcpReceived += (package, data) => Input(Frame.Json(Kind.Gmcp, id, new object?[] { package, data }));
                await session.OfferGmcpAsync(token);
                (int Width, int Height) previous = default;
                await foreach (var rawLine in TelnetProtocol.ReadCappedLines(reader, settings.TelnetMaxLine))
                {
                    if (rawLine is null) continue;
                    string line = rawLine.TrimStart('\uFFFD', (char)255, (char)253, (char)251, (char)250, (char)240, (char)31).Trim();
                    if (line.Length == 0) continue;
                    if (session.ClientWindowSize is { Width: > 0, Height: > 0 } size && previous != (size.Width, size.Height))
                    {
                        previous = (size.Width, size.Height);
                        Input(Frame.Json(Kind.Resize, id, new[] { size.Height, size.Width }));
                    }
                    Input(new(Kind.Text, id, Encoding.UTF8.GetBytes(line)));
                }
            }
            finally
            {
                Remove(client);
                await output;
            }
        }
        catch (Exception ex) when (ex is IOException or OperationCanceledException or ObjectDisposedException) { }
        finally { lock (_gate) _checks.Remove(id); }
    }

    internal async Task ProxyAsync(HttpContext ctx, IHttpForwarder forwarder, HttpMessageInvoker client)
    {
        string address;
        bool stream = ctx.Request.Path.Equals("/server-log/stream");
        CancellationToken token;
        lock (_gate)
        {
            if (_paused || _active is null) { ctx.Response.StatusCode = 503; return; }
            address = _active.Address;
            token = stream ? _streams.Token : ctx.RequestAborted;
            if (!stream) _requests++;
        }
        try
        {
            await forwarder.SendAsync(ctx, address, client, ForwarderRequestConfig.Empty, HttpTransformer.Default, token);
        }
        finally
        {
            if (!stream)
            {
                lock (_gate)
                    if (--_requests == 0) _requestsDone?.TrySetResult();
            }
        }
    }
}
