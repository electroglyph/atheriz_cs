using System.Net.WebSockets;
using System.Threading.Channels;
using Atheriz.Core.Network;

namespace Atheriz.Server.Gateway;

internal sealed class Player(long id, AtherizSettings settings, WebSocket? web, TelnetCsWriter? telnet)
{
    internal long Id => id;
    internal readonly Queue<Frame> Held = [];
    internal int Bytes;
    internal bool Waiting;
    private readonly Channel<Frame> _messages = Channel.CreateBounded<Frame>(
        web is null ? settings.TelnetMaxPendingSends : settings.WebsocketMaxPendingSends);
    private int _pending;
    private readonly int _maxBytes = web is null ? settings.TelnetMaxPendingBytes : settings.WebsocketMaxPendingBytes;

    internal void Output(Frame frame)
    {
        if (frame.Kind == Kind.Close) { Finish(); return; }
        if (Interlocked.Add(ref _pending, frame.Data.Length) <= _maxBytes && _messages.Writer.TryWrite(frame)) return;
        Finish();
    }

    internal void Finish() => _messages.Writer.TryComplete();

    internal async Task SendAsync(CancellationToken stopping)
    {
        try
        {
            await foreach (var frame in _messages.Reader.ReadAllAsync(stopping))
            {
                byte[] data = frame.Data;
                if (web is not null)
                {
                    using var deadline = CancellationTokenSource.CreateLinkedTokenSource(stopping);
                    deadline.CancelAfter(TimeSpan.FromSeconds(5));
                    await web.SendAsync(data.AsMemory(), WebSocketMessageType.Text, true, deadline.Token);
                }
                else if (telnet is not null)
                {
                    switch (frame.Kind)
                    {
                        case Kind.Text: await telnet.WriteAsync(frame.Text, stopping); break;
                        case Kind.Echo: await telnet.IacAsync(data[0], data[1], stopping); break;
                        case Kind.Prompt: await telnet.IacWithTextAsync(data[0], data[1], Encoding.UTF8.GetString(data, 2, data.Length - 2), stopping); break;
                        case Kind.Gmcp: await ((IGmcpWriter)telnet).SendAsync(data); break;
                    }
                }
                Interlocked.Add(ref _pending, -data.Length);
            }
            if (web?.State is WebSocketState.Open or WebSocketState.CloseReceived)
            {
                using var expiry = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                await web.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "", expiry.Token);
            }
        }
        catch (Exception ex) when (ex is IOException or OperationCanceledException or WebSocketException or ObjectDisposedException) { }
        finally
        {
            web?.Abort();
            telnet?.Close();
        }
    }
}
