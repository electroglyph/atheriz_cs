using Atheriz.Core.Concurrency;
using Atheriz.Server.Gateway;

namespace Atheriz.Core.Tests.Features.Hosting;

[Collection("Ported")]
public sealed class GatewayTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(5);

    [Fact]
    public async Task RestartDrainWaitsForYieldedTicksAndTheirQueuedWork()
    {
        using var pool = new AsyncThreadPool(1, 8, 0);
        var tick = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var child = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            Assert.True(pool.AddTick(async () =>
            {
                await tick.Task;
                pool.AddTask(async () =>
                {
                    entered.SetResult();
                    await child.Task;
                });
            }, "parent"));
            pool.PauseTicks(true);
            var drain = pool.DrainAsync();
            Assert.False(drain.IsCompleted);
            Assert.False(pool.AddTick(() => Task.CompletedTask, "paused"));
            tick.SetResult();
            await entered.Task.WaitAsync(Timeout);
            Assert.False(drain.IsCompleted);
            child.SetResult();
            await drain.WaitAsync(Timeout);
            pool.PauseTicks(false);
            Assert.True(pool.AddTick(() => Task.CompletedTask, "resumed"));
        }
        finally
        {
            tick.TrySetResult();
            child.TrySetResult();
        }
    }

    private sealed class FragmentedStream : MemoryStream
    {
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
            base.ReadAsync(buffer[..Math.Min(buffer.Length, 3)], cancellationToken);
    }

    [Fact]
    public async Task FragmentedReadsKeepPlayerMessagesBeforeThePause()
    {
        using var wire = new FragmentedStream();
        var first = new Frame(Kind.Web, long.MaxValue, "move 北"u8.ToArray());
        var second = new Frame(Kind.Pause, 42);
        var header = new byte[Frame.HeaderSize];
        foreach (var frame in new[] { first, second })
        {
            frame.WriteHeader(header);
            wire.Write(header);
            wire.Write(frame.Data);
        }
        wire.Position = 0;
        var input = await Frame.ReceiveAsync(wire, header, default);
        Assert.Equal(first.Id, input.Id);
        Assert.Equal(first.Data, input.Data);
        var pause = await Frame.ReceiveAsync(wire, header, default);
        Assert.Equal(second.Kind, pause.Kind);
        Assert.Equal(second.Id, pause.Id);
        Assert.Equal(wire.Length, wire.Position);
    }

    [Fact]
    public async Task TruncatedInputIsNeverReturnedAsACompleteCommand()
    {
        using var wire = new FragmentedStream();
        var header = new byte[Frame.HeaderSize];
        var frame = new Frame(Kind.Text, 1, "north"u8.ToArray());
        frame.WriteHeader(header);
        wire.Write(header);
        wire.Write(frame.Data.AsSpan(0, 2));
        wire.Position = 0;
        await Assert.ThrowsAsync<EndOfStreamException>(() => Frame.ReceiveAsync(wire, header, default).AsTask());
    }
}
