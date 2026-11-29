using System.Collections.Concurrent;
using System.Diagnostics;
using Atheriz.Core.Concurrency;

namespace Atheriz.Core.Tests.Features.Concurrency;

// relief-path task loss, QueueCount truthfulness, shutdown join bound.
[Collection("Ported")]
public class ThreadPoolReliefLossTests
{
    private static bool Wait(Func<bool> cond, int timeoutMs = 5000) => Ported.PortedHelpers.WaitFor(cond, timeoutMs);

    [Fact]
    public void Stop_WithFullQueueAndReliefWorker_RunsEveryAcceptedTaskOnce()
    {
        using var pool = new AsyncThreadPool(maxThreads: 2, queueLimit: 3, reliefLimit: 1);
        using var gate = new ManualResetEventSlim();
        using var fixedStarted = new ManualResetEventSlim();
        using var reliefStarted = new ManualResetEventSlim();
        var ran = new ConcurrentBag<int>();
        try
        {
            Assert.True(pool.AddTask(() => { fixedStarted.Set(); gate.Wait(TimeSpan.FromSeconds(10)); }));
            Assert.True(fixedStarted.Wait(TimeSpan.FromSeconds(2)));
            Assert.True(pool.AddTask(() => { reliefStarted.Set(); gate.Wait(TimeSpan.FromSeconds(10)); }));
            Assert.True(reliefStarted.Wait(TimeSpan.FromSeconds(2)));
            foreach (int id in Enumerable.Range(0, pool.QueueLimit))
                Assert.True(pool.AddTask(() => ran.Add(id)));

            pool.Stop(wait: false);
        }
        finally { gate.Set(); }
        pool.Stop();
        Assert.Equal(new[] { 0, 1, 2 }, ran.Order());
    }

    [Fact]
    public void QueueCount_ReportsPendingWorkDuringShutdown()
    {
        using var pool = new AsyncThreadPool(maxThreads: 2, queueLimit: 10, reliefLimit: 0);
        var gate = new ManualResetEventSlim(false);
        var started = new ManualResetEventSlim(false);
        var ran = new ConcurrentBag<int>();
        Assert.True(pool.AddTask(() => { started.Set(); gate.Wait(10000); }));
        Assert.True(started.Wait(2000));
        Assert.True(pool.AddTask(() => ran.Add(1)));

        pool.Stop(wait: false, timeout: TimeSpan.FromSeconds(2));
        Assert.Equal(1, pool.QueueCount);

        gate.Set();
        Assert.True(Wait(() => ran.Count == 1, 3000));
    }

    [Fact]
    [Trait("Category", "Slow")]
    public void Stop_JoinsFixedWorkersAgainstSharedDeadline()
    {
        // Three stuck fixed workers with a 2s timeout must stall ~2s total,
        // not 3 x 2s of sequential Join calls.
        using var pool = new AsyncThreadPool(maxThreads: 4, queueLimit: 100, reliefLimit: 0);
        var gate = new ManualResetEventSlim(false);
        var started = new CountdownEvent(3);
        for (int i = 0; i < 3; i++)
            pool.AddTask(() => { started.Signal(); gate.Wait(30000); });
        Assert.True(started.Wait(3000), "workers did not pick up blockers");

        var sw = Stopwatch.StartNew();
        pool.Stop(wait: true, timeout: TimeSpan.FromSeconds(2));
        sw.Stop();
        gate.Set();
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(5), $"stop took {sw.Elapsed}");
    }
}
