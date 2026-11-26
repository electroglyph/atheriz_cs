using Atheriz.Core.Commands.UnloggedIn;
using Atheriz.Core.Network;
using Atheriz.Core.Objects;

namespace Atheriz.Server.Hosting;

public static class WebSocketHandler
{
    // No throttle holder here: this class is a static entry point with no
    // instance, so per-host oversize suppression shares the registering
    // manager's world-scoped budget (manager.ShouldLogOversize) instead of a
    // process-wide static that one world's burst uses to silence another's.

    public static async Task HandleAsync(HttpContext context, AtherizSettings settings)
    {
        string clientHost = "?";
        try { clientHost = context.Connection?.RemoteIpAddress?.ToString() ?? "?"; } catch { }

        if (ObjectRegistry.IsIpBanned(clientHost))
        {
            Atheriz.Core.AtherizLogger.LogWarning($"Host {clientHost} in temp ban list has tried to connect.");
            try { context.Response.StatusCode = 403; } catch { }
            return;
        }

        bool isWsRequest = false;
        try { isWsRequest = context.WebSockets.IsWebSocketRequest; } catch { }
        if (!isWsRequest) { try { context.Response.StatusCode = 400; } catch { } return; }

        System.Net.WebSockets.WebSocket webSocket;
        try { webSocket = await context.WebSockets.AcceptWebSocketAsync().ConfigureAwait(false); } catch { return; }

        var manager = ConnectionManager.GlobalInstance;
        if (manager is null)
        {
            // Fail closed: without the global manager this socket would live
            // in a private throwaway world (uncounted, no broadcasts or
            // presence). Post-startup the global is always set; null means a
            // miswired host, so refuse the socket instead of forking a world.
            try { await webSocket.CloseAsync(System.Net.WebSockets.WebSocketCloseStatus.InternalServerError, "Server not ready", default).ConfigureAwait(false); } catch { }
            // Refused socket is never registered: nothing will Disconnect
            // (and thereby dispose) it, so dispose the raw socket here —
            // otherwise each refusal leaks the socket and FD until GC.
            try { webSocket.Dispose(); } catch { }
            return;
        }
        var connId = manager.GenerateConnectionId();
        var connection = new WebSocketConnection(webSocket, sessionId: connId, settings: settings, clientHost: clientHost);
        if (!manager.RegisterConnection(connId, connection))
        {
            // Refused (ban/cap): RegisterConnection already ran
            // RefuseConnection (Close only, no dispose) and nothing will
            // Disconnect this connection later — dispose here like the
            // telnet refusal path, or socket + send-lock leak until GC.
            try { connection.Dispose(); } catch { }
            return;
        }

        try
        {
            // Token auto-login for the landing page Play button: a valid
            // ?token= binds the account and runs the same character wizard
            // as the in-band login. Absent/invalid tokens fall through to
            // the normal unauthenticated prompt flow.
            try
            {
                var token = context.Request.Query["token"].ToString();
                if (!string.IsNullOrEmpty(token))
                {
                    var tokenService = context.RequestServices?.GetService(typeof(GameTokenService)) as GameTokenService;
                    var gameAccount = tokenService?.Resolve(token);
                    if (gameAccount is not null && !gameAccount.IsBanned)
                        ConnectCommand.AttachAuthenticatedSession(connection, gameAccount);
                }
            }
            catch { }
            var buffer = new byte[8192];
            // socket ops observe host shutdown — graceful stop
            // cancels open sockets (whose OperationCanceledException flows
            // to finally/Disconnect below) instead of dangling until the
            // client closes. RequestAborted is deliberately NOT used: it
            // fires during normal WS lifetime behind some proxies.
            var lifetime = context.RequestServices?.GetService(typeof(Microsoft.Extensions.Hosting.IHostApplicationLifetime)) as Microsoft.Extensions.Hosting.IHostApplicationLifetime;
            var shutdownToken = lifetime?.ApplicationStopping ?? default(System.Threading.CancellationToken);
            // Streaming size gate: fragments are measured as they
            // arrive and the message is abandoned as soon as it exceeds the
            // limit — never accumulate an unbounded MemoryStream.
            // this gate is the single enforcement point (the old
            // post-hoc byte-count re-check was dead: assembled bytes can
            // never exceed what the streaming gate already measured).
            var maxMessageSize = settings.WebsocketMaxMessageSize;
            while (true)
            {
                string rawMessage;
                bool isClose = false;
                bool tooBig = false;
                using (var ms = new MemoryStream())
                {
                    System.Net.WebSockets.WebSocketReceiveResult result;
                    do
                    {
                        // observe host shutdown (see above).
                        result = await webSocket.ReceiveAsync(new ArraySegment<byte>(buffer), shutdownToken).ConfigureAwait(false);
                        if (result.MessageType == System.Net.WebSockets.WebSocketMessageType.Close)
                        {
                            isClose = true;
                            break;
                        }
                        if (ms.Length + result.Count > maxMessageSize) { tooBig = true; break; }
                        ms.Write(buffer, 0, result.Count);
                    } while (!result.EndOfMessage);
                    if (isClose) break;
                    if (!tooBig) rawMessage = DecodeMessage(ms);
                    else rawMessage = "";
                }
                if (isClose) break;
                if (tooBig)
                {
                    bool shouldLog = manager.ShouldLogOversize(clientHost);
                    if (shouldLog)
                    {
                        var msg = $"[WebSocket] Message too large from {clientHost} (over {maxMessageSize} bytes)";
                        try { Atheriz.Core.AtherizLogger.LogWarning(msg); } catch { }
                        Console.Error.WriteLine(msg);
                    }
                    try { await webSocket.CloseAsync(System.Net.WebSockets.WebSocketCloseStatus.MessageTooBig, "Message too large", shutdownToken).ConfigureAwait(false); } catch { }
                    break;
                }

                manager.HandleCommand(connection, rawMessage);
            }
        }
        catch (System.Net.WebSockets.WebSocketException) { }
        catch (OperationCanceledException) { }
        catch (Exception e)
        {
            var msg = $"[WebSocket] Connection error: {e}";
            try { Atheriz.Core.AtherizLogger.LogWarning(msg); } catch { }
            Console.Error.WriteLine(msg);
        }
        finally
        {
            // disconnect on the REGISTERING manager instance, not a
            // fresh GlobalInstance read (which may have been swapped since).
            // Async: awaits the bounded close handshake instead of parking a
            // thread, while the session teardown stays queued fire-and-forget.
            await manager.DisconnectAsync(connection).ConfigureAwait(false);
        }
    }

    // Decode an assembled message without the ToArray copy: the streaming
    // gate already bounded the length, so the buffer slice is small and the
    // span decode preserves bytes exactly (including multi-byte glyphs).
    public static string DecodeMessage(MemoryStream ms)
    {
        ArgumentNullException.ThrowIfNull(ms);
        if (ms.TryGetBuffer(out var segment) && segment.Array is not null)
            return Encoding.UTF8.GetString(new ReadOnlySpan<byte>(segment.Array, segment.Offset, (int)ms.Length));
        return Encoding.UTF8.GetString(ms.ToArray());
    }
}
