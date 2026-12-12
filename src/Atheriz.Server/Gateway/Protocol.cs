using System.Buffers.Binary;
using System.Threading.Channels;
using Atheriz.Core.Network;

namespace Atheriz.Server.Gateway;

internal enum Kind : byte
{
    Hello = 1, Activate, Snapshot, EndRestore, Ready, Pause, Prepared, Refused, Resume, Resumed,
    Commit, Stop, Restart, Result, Check, Accepted, Rejected, Open, Close, Web, Text, Resize,
    Gmcp, Echo, Prompt, Barrier, Drained, Reserve, Reserved, Release
}

internal sealed record PeerInfo(string Host, bool Telnet, string? Token = null);
internal sealed record Binding(PeerInfo Peer, int? Account, int? Puppet, int? LastPuppet,
    int Width, int Height, int Columns, int Rows, bool Reader, double Since, double Played,
    DateTime Connected, DateTime Opened, int Attempts, TelnetFeatures? Features);

internal readonly record struct Frame(Kind Kind, long Id, byte[] Data)
{
    internal Frame(Kind kind, long id = 0) : this(kind, id, []) { }
    internal static Frame Json<T>(Kind kind, long id, T value) => new(kind, id, JsonSerializer.SerializeToUtf8Bytes(value));
    internal T Read<T>() => JsonSerializer.Deserialize<T>(Data) ?? throw new InvalidDataException("Missing frame data.");
    internal string Text => Encoding.UTF8.GetString(Data);

    internal bool IsTraffic => Kind is Kind.Text or Kind.Web or Kind.Resize or Kind.Gmcp or Kind.Prompt or Kind.Echo;

    internal const int HeaderSize = 13;
    internal const int MaxBytes = 64 * 1024 * 1024;

    internal void WriteHeader(Span<byte> header)
    {
        BinaryPrimitives.WriteInt32LittleEndian(header, Data.Length);
        header[4] = (byte)Kind;
        BinaryPrimitives.WriteInt64LittleEndian(header[5..], Id);
    }

    internal static async ValueTask<Frame> ReceiveAsync(Stream input, Memory<byte> header, CancellationToken token)
    {
        await input.ReadExactlyAsync(header, token);
        int length = BinaryPrimitives.ReadInt32LittleEndian(header.Span);
        var kind = (Kind)header.Span[4];
        long id = BinaryPrimitives.ReadInt64LittleEndian(header.Span[5..]);
        int cap = kind is Kind.Web or Kind.Text or Kind.Gmcp or Kind.Prompt ? MaxBytes : 65536;
        if (!Enum.IsDefined(kind) || length < 0 || length > cap || id < 0)
            throw new InvalidDataException("Invalid gateway frame.");
        byte[] data = length == 0 ? [] : GC.AllocateUninitializedArray<byte>(length);
        await input.ReadExactlyAsync(data, token);
        return new(kind, id, data);
    }
}

// A single writer orders control messages with player traffic. Never block a socket reader
// on a write to the child, which can itself be waiting for the gateway to read output.
internal sealed class PipeLink(Stream input, Stream output) : IDisposable
{
    private readonly Channel<Frame> _queue = Channel.CreateBounded<Frame>(new BoundedChannelOptions(8192)
    {
        SingleReader = true
    });
    private readonly byte[] _header = new byte[Frame.HeaderSize];
    private long _bytes;
    private int _frames;

    internal ValueTask<Frame> ReceiveAsync(CancellationToken token = default) => Frame.ReceiveAsync(input, _header, token);

    internal bool TrySend(Frame frame)
    {
        // Reserve space for closes and control even under sustained output.
        int count = Interlocked.Increment(ref _frames);
        long bytes = Interlocked.Add(ref _bytes, frame.Data.Length);
        if ((!frame.IsTraffic || (count <= 7168 && bytes <= Frame.MaxBytes)) &&
            bytes <= Frame.MaxBytes + 4 * 1024 * 1024 && _queue.Writer.TryWrite(frame)) return true;
        Interlocked.Decrement(ref _frames);
        Interlocked.Add(ref _bytes, -frame.Data.Length);
        return false;
    }

    internal void Send(Frame frame)
    {
        if (!TrySend(frame)) throw new IOException("Gateway pipe queue is full or closed.");
    }

    internal async Task WriteAsync()
    {
        var buffer = new byte[8192];
        try
        {
            await foreach (var frame in _queue.Reader.ReadAllAsync())
            {
                frame.WriteHeader(buffer);
                if (frame.Data.Length <= buffer.Length - Frame.HeaderSize)
                {
                    frame.Data.CopyTo(buffer, Frame.HeaderSize);
                    await output.WriteAsync(buffer.AsMemory(0, Frame.HeaderSize + frame.Data.Length));
                }
                else
                {
                    await output.WriteAsync(buffer.AsMemory(0, Frame.HeaderSize));
                    await output.WriteAsync(frame.Data);
                }
                Interlocked.Decrement(ref _frames);
                Interlocked.Add(ref _bytes, -frame.Data.Length);
            }
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException)
        {
            Console.Error.WriteLine($"Gateway pipe closed: {ex.Message}");
        }
        finally
        {
            _queue.Writer.TryComplete();
            input.Dispose();
        }
    }

    public void Dispose()
    {
        _queue.Writer.TryComplete();
        input.Dispose();
        output.Dispose();
    }
}
