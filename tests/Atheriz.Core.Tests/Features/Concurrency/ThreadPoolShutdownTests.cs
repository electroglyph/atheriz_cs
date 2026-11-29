using System.Diagnostics;
using Atheriz.Core.Concurrency;

namespace Atheriz.Core.Tests.Features.Concurrency;

[Collection("Ported")]
public class ThreadPoolShutdownTests
{
    private static void OccupyWorker(AsyncThreadPool pool, ManualResetEventSlim release)
    {
        using var started = new ManualResetEventSlim();
        Assert.True(pool.AddTask(() => { started.Set(); release.Wait(TimeSpan.FromSeconds(10)); }));
        Assert.True(started.Wait(TimeSpan.FromSeconds(2)));
    }

    [Fact]
    public void FullQueue_StartsReliefAfterCooldownWithoutAnotherSubmission()
    {
        using var pool = new AsyncThreadPool(2, 1, 2, watchdogInterval: TimeSpan.FromMilliseconds(50));
        using var release = new ManualResetEventSlim();
        using var ran = new ManualResetEventSlim();
        try
        {
            OccupyWorker(pool, release);
            OccupyWorker(pool, release);
            Assert.True(pool.AddTask(ran.Set));
            Assert.True(ran.Wait(TimeSpan.FromSeconds(3)), "Queued work never reached the available relief slot.");
        }
        finally { release.Set(); pool.Stop(); }
    }

    [Fact]
    public async Task WaitingStop_AfterNonblockingStop_WaitsForAcceptedWork()
    {
        using var pool = new AsyncThreadPool(2, 1, 0);
        using var release = new ManualResetEventSlim();
        using var entering = new ManualResetEventSlim();
        OccupyWorker(pool, release);
        pool.Stop(wait: false);
        var waiter = Task.Run(() =>
        {
            entering.Set();
            pool.Stop();
            return pool.FixedThreads[0].IsAlive;
        });
        try
        {
            Assert.True(entering.Wait(TimeSpan.FromSeconds(2)));
            Assert.NotSame(waiter, await Task.WhenAny(waiter, Task.Delay(150)));
        }
        finally { release.Set(); }
        Assert.False(await waiter.WaitAsync(TimeSpan.FromSeconds(2)));
    }

    [Fact]
    public void Stop_SharesTimeoutWithBlockedReliefWorkers()
    {
        using var pool = new AsyncThreadPool(2, 1, 1);
        using var release = new ManualResetEventSlim();
        try
        {
            OccupyWorker(pool, release);
            OccupyWorker(pool, release);
            var elapsed = Stopwatch.StartNew();
            pool.Stop(timeout: TimeSpan.FromMilliseconds(100));
            Assert.True(elapsed.Elapsed < TimeSpan.FromMilliseconds(800), $"Stop took {elapsed.Elapsed}.");
        }
        finally { release.Set(); pool.Stop(); }
    }

    [Fact]
    public void WorkerCanStopItsOwnPoolWithoutWaitingForItself()
    {
        using var pool = new AsyncThreadPool(2, 1, 0);
        using var finished = new ManualResetEventSlim();
        Assert.True(pool.AddTask(() =>
        {
            pool.Stop(timeout: TimeSpan.FromSeconds(3));
            finished.Set();
        }));
        Assert.True(finished.Wait(TimeSpan.FromSeconds(1)), "Stop waited for its calling worker.");
    }

    // Pause at the virtual submission boundary so shutdown wins the race
    // between a delayed callback firing and the queue accepting it.
    private sealed class StopBeforeSubmit : AsyncThreadPool
    {
        public readonly TaskCompletionSource Rejected = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public StopBeforeSubmit() : base(2, 1, 0) { }

        public override bool AddTask(Action action)
        {
            Stop();
            bool accepted = base.AddTask(action);
            if (!accepted) Rejected.SetResult();
            return accepted;
        }

        public override bool AddTask(Func<Task> callback)
        {
            Stop();
            bool accepted = base.AddTask(callback);
            if (!accepted) Rejected.SetResult();
            return accepted;
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Delay_RejectedDuringShutdown_DiscardsCallback(bool asynchronous)
    {
        using var pool = new StopBeforeSubmit();
        var ran = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        if (asynchronous)
            pool.Delay(TimeSpan.Zero, () => { ran.SetResult(); return Task.CompletedTask; });
        else
            pool.Delay(TimeSpan.Zero, ran.SetResult);
        await pool.Rejected.Task.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.NotSame(ran.Task, await Task.WhenAny(ran.Task, Task.Delay(200)));
    }
}
