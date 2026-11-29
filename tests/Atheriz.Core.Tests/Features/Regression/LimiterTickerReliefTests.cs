using Atheriz.Core.Concurrency;
using Atheriz.Core.Network;
using Atheriz.Core.Tests.Features.Regression;

namespace Atheriz.Core.Tests.Features.Regression;

// Pins for limiter/ticker/relief-spawn behavior.
[Collection("Ported")]
public class LimiterTickerReliefTests
{
    private static async Task<List<string?>> Collect(IEnumerable<string> chunks, int maxLine)
    {
        var reader = new System.IO.StringReader(string.Concat(chunks));
        var list = new List<string?>();
        await foreach (var line in TelnetProtocol.ReadCappedLines(reader, maxLine))
            list.Add(line);
        return list;
    }

    // An overlong tail closed by EOF yields the same drop marker as a
    // mid-stream overlong line instead of vanishing silently.
    [Fact]
    public async Task OverlongEofTail_YieldsDropMarker()
    {
        var res = await Collect(new[] { new string('x', 100) }, maxLine: 10);
        Assert.Single(res);
        Assert.Null(res[0]);
    }

    [Fact]
    public async Task OverlongMidStreamLine_YieldsDropMarker()
    {
        var res = await Collect(new[] { new string('x', 100) + "\r\n", "ok\r\n" }, maxLine: 10);
        Assert.Equal(2, res.Count);
        Assert.Null(res[0]);
        Assert.Equal("ok", res[1]);
    }

    // A zero reserve takes no count slot: reserve and release are both
    // no-ops for zero, so neither leaks nor double-returns.
    [Fact]
    public void PendingLimiter_ZeroReserve_TakesNoSlot()
    {
        var lim = new PendingLimiter(maxBytes: 1024, maxCount: 4);
        Assert.True(lim.TryReserve(0));
        Assert.Equal(0, lim.PendingCount);
        lim.ReleaseSync(0);
        Assert.Equal(0, lim.PendingCount);
        Assert.True(lim.TryReserve(10));
        Assert.Equal(1, lim.PendingCount);
        lim.ReleaseSync(10);
        Assert.Equal(0, lim.PendingCount);
    }

    // Tick re-registration tracks its own delegates per ticker: a repeat
    // call reuses the tracked delegate instead of stacking, and a deleted
    // tickable is evicted by id. No closure inspection — TickRegistrar
    // never reads Delegate.Target or compiler-generated fields.
    [Fact]
    public void TickRegistrar_TracksOwnDelegates_EvictsDeletedById()
    {
        var src = SourceScan.Read("src", "Atheriz.Core", "Globals", "TickRegistrar.cs");
        Assert.Contains("ConditionalWeakTable<AsyncTicker, Registrations>", src);
        Assert.Contains("slot.Coros.Contains(act)", src);
        Assert.DoesNotContain(".Target", src);
        Assert.DoesNotContain("GetField(", src);
        Assert.DoesNotContain("CompilerGenerated", src);
    }

    // Timer loop faults are logged where they happen instead of dying in an
    // unobserved task, and a stillborn (canceled) timer never reports
    // running.
    [Fact]
    public void AsyncTicker_LoopFaults_Logged_StillbornNotRunning()
    {
        var src = SourceScan.Read("src", "Atheriz.Core", "Concurrency", "AsyncTicker.cs");
        var timer = SourceScan.Region(src, "private async Task TimerAsync(");
        Assert.Contains("catch (Exception ex)", timer);
        var start = SourceScan.Region(src, "public void Start()");
        Assert.Contains("IsCanceled: true", start);
    }

    [Fact]
    public void ConcurrentReliefRequests_RegisterOnlyTheWorkerThatStarts()
    {
        using var pool = new AsyncThreadPool(2, 10, 1);
        using var gate = new ManualResetEventSlim();
        using var fixedStarted = new ManualResetEventSlim();
        using var reliefStarted = new ManualResetEventSlim();
        Thread? running = null;
        try
        {
            Assert.True(pool.AddTask(() => { fixedStarted.Set(); gate.Wait(TimeSpan.FromSeconds(5)); }));
            Assert.True(fixedStarted.Wait(TimeSpan.FromSeconds(2)));
            Assert.True(pool.AddTask(() =>
            {
                running = Thread.CurrentThread;
                reliefStarted.Set();
                gate.Wait(TimeSpan.FromSeconds(5));
            }));
            Assert.True(reliefStarted.Wait(TimeSpan.FromSeconds(2)));
            Assert.True(pool.AddTask(() => { }));
            Parallel.For(0, 16, _ => pool.MaybeSpawnReliefWorker());
            Assert.Same(running, Assert.Single(pool.ReliefThreads));
            Assert.Equal(pool.ReliefThreads.Count, pool.ReliefCount);
        }
        finally { gate.Set(); pool.Stop(); }
    }
}
