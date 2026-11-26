using Atheriz.Core.Concurrency;
using Atheriz.Core.Objects;
using Atheriz.Core.Tests;

namespace Atheriz.Core.Tests.Features.Concurrency;

[Collection("Ported")]
public sealed class NonPositiveTickerIntervalClampTests
{
    [Fact]
    public void ZeroIntervalTicker_DoesNotSpinTightLoop()
    {
        using var env = GlobalTestEnv.Enter();
        using var pool = new AsyncThreadPool();
        var ticker = new AsyncTicker(pool);
        try
        {
            int calls = 0;
            ticker.AddCoro(() => { Interlocked.Increment(ref calls); return Task.CompletedTask; }, TimeSpan.Zero);
            Thread.Sleep(300);
            Assert.True(Volatile.Read(ref calls) <= 20);
        }
        finally { try { ticker.Clear(); } catch { } }
    }

    [Fact]
    public void NodeTickSeconds_NonPositive_ClampsToPositive()
    {
        using var env = GlobalTestEnv.Enter();
        var node = new Node(new Atheriz.Core.Coord("clamp-tick", 0, 0, 0));
        node.TickSeconds = 0;
        Assert.True(node.TickSeconds > 0);
        node.TickSeconds = -5;
        Assert.True(node.TickSeconds > 0);
    }
}
