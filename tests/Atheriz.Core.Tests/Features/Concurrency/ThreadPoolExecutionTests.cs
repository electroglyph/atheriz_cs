using Atheriz.Core.Concurrency;
using Atheriz.Core.Settings;

namespace Atheriz.Core.Tests.Features.Concurrency;

[Collection("Ported")]
public class ThreadPoolExecutionTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(3);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task WorkerStart_DoesNotInheritCreatorContext(bool relief)
    {
        var local = new AsyncLocal<object?> { Value = new() };
        using var pool = new AsyncThreadPool(2, 2, relief ? 1 : 0);
        using var release = new ManualResetEventSlim();
        try
        {
            if (relief) OccupyWorker(pool, release);
            var seen = new TaskCompletionSource<object?>(TaskCreationOptions.RunContinuationsAsynchronously);
            Assert.True(pool.AddTask(() => seen.SetResult(local.Value)));
            Assert.Null(await seen.Task.WaitAsync(Timeout));
        }
        finally { release.Set(); pool.Stop(); }
    }

    [Fact]
    public async Task WorkerReuse_RestoresContextAfterCallback()
    {
        var local = new AsyncLocal<object?>();
        using var pool = new AsyncThreadPool(2, 2, 0);
        var seen = new TaskCompletionSource<object?>(TaskCreationOptions.RunContinuationsAsynchronously);
        Assert.True(pool.AddTask(() => { local.Value = new(); }));
        Assert.True(pool.AddTask(() => seen.SetResult(local.Value)));
        Assert.Null(await seen.Task.WaitAsync(Timeout));
    }

    private static void OccupyWorker(AsyncThreadPool pool, ManualResetEventSlim release)
    {
        using var started = new ManualResetEventSlim();
        Assert.True(pool.AddTask(() => { started.Set(); release.Wait(TimeSpan.FromSeconds(10)); }));
        Assert.True(started.Wait(Timeout));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DelegateSubmission_HoldsSlotUntilTaskCompletes(bool withArgument)
    {
        using var pool = new AsyncThreadPool(2, 2, 0);
        var pending = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var next = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task Run() { started.SetResult(); return pending.Task; }
        try
        {
            if (withArgument)
            {
                Delegate callback = (Func<object, Task>)(arg => ReferenceEquals(arg, pending) ? Run() : Task.CompletedTask);
                Assert.True(pool.AddTask(callback, pending));
            }
            else Assert.True(pool.AddTask((Delegate)(Func<Task>)Run));
            await started.Task.WaitAsync(Timeout);
            Assert.True(pool.AddTask(next.SetResult));
            Assert.NotSame(next.Task, await Task.WhenAny(next.Task, Task.Delay(150)));
        }
        finally { pending.TrySetResult(); }
        await next.Task.WaitAsync(Timeout);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Stop_WaitsForDelayedWorkRunningOutsideFullQueue(bool asynchronous)
    {
        using var pool = new AsyncThreadPool(2, 1, 0);
        using var worker = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var pending = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            OccupyWorker(pool, worker);
            Assert.True(pool.AddTask(() => { }));
            if (asynchronous) pool.Delay(0, () => { started.SetResult(); return pending.Task; });
            else pool.Delay(0, () => { started.SetResult(); release.Wait(TimeSpan.FromSeconds(10)); });
            await started.Task.WaitAsync(Timeout);
            worker.Set();
            Assert.True(SpinWait.SpinUntil(() => pool.QueueCount == 0, Timeout));
            var stop = Task.Run(() => pool.Stop());
            Assert.True(SpinWait.SpinUntil(() => pool.IsStopped, Timeout));
            Assert.NotSame(stop, await Task.WhenAny(stop, Task.Delay(150)));
            Assert.Equal(1, pool.Busy);
            pending.SetResult();
            release.Set();
            await stop.WaitAsync(Timeout);
            Assert.Equal(0, pool.Busy);
        }
        finally { worker.Set(); pending.TrySetResult(); release.Set(); pool.Stop(); }
    }

    [Fact]
    public void Stop_ConcurrentWorkersDoNotJoinEachOther()
    {
        using var pool = new AsyncThreadPool(3, 2, 0);
        using var barrier = new Barrier(2);
        using var done = new CountdownEvent(2);
        void Stop()
        {
            if (!barrier.SignalAndWait(Timeout)) return;
            pool.Stop(timeout: Timeout);
            done.Signal();
        }
        Assert.True(pool.AddTask(Stop));
        Assert.True(pool.AddTask(Stop));
        bool finished = done.Wait(TimeSpan.FromSeconds(1));
        pool.Stop();
        Assert.True(finished, "Workers waited for each other during shutdown.");
    }

    [Fact]
    public async Task Stop_AfterAwaitDoesNotWaitForOwnWorker()
    {
        using var pool = new AsyncThreadPool(2, 1, 0);
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Assert.True(pool.AddTask(async () =>
        {
            await Task.Yield();
            pool.Stop(timeout: Timeout);
            done.SetResult();
        }));
        await done.Task.WaitAsync(TimeSpan.FromSeconds(1));
    }

    [Theory]
    [InlineData(0.0001)]
    [InlineData(5184000)]
    public void WatchdogInterval_RejectsUnusableTimerPeriods(double seconds)
    {
        var settings = new AtherizSettings { ThreadpoolWatchdogInterval = seconds };
        var result = new AtherizSettingsValidator().Validate(null, settings);
        Assert.Contains(result.Failures ?? [], message => message.Contains(nameof(settings.ThreadpoolWatchdogInterval)));
        Assert.Throws<ArgumentOutOfRangeException>(() =>
        {
            using var pool = new AsyncThreadPool(2, watchdogInterval: TimeSpan.FromSeconds(seconds));
        });
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task AsyncTimeout_ReleasesSlotAndKeepsCallbackInShutdownDrain()
    {
        using var pool = new AsyncThreadPool(2, 2, 0);
        var pending = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var next = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            Assert.True(pool.AddTask(() => pending.Task));
            Assert.True(pool.AddTask(next.SetResult));
            await next.Task.WaitAsync(TimeSpan.FromSeconds(40));
            var stop = Task.Run(() => pool.Stop());
            Assert.True(SpinWait.SpinUntil(() => pool.IsStopped, Timeout));
            Assert.NotSame(stop, await Task.WhenAny(stop, Task.Delay(150)));
            Assert.Equal(1, pool.Busy);
            pending.SetResult();
            await stop.WaitAsync(Timeout);
            Assert.Equal(0, pool.Busy);
        }
        finally { pending.TrySetResult(); }
    }

    [Fact]
    public async Task Stop_DrainsQueuedWorkWhenAllSlotsAreAwaiting()
    {
        using var pool = new AsyncThreadPool(3, 4, 0);
        var pending = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var started = new CountdownEvent(2);
        var next = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            for (int i = 0; i < 2; i++)
                Assert.True(pool.AddTask(() => { started.Signal(); return pending.Task; }));
            Assert.True(started.Wait(Timeout));
            Assert.True(pool.AddTask(next.SetResult));
            pool.Stop(wait: false);
            Assert.False(next.Task.IsCompleted);
            pending.SetResult();
            await next.Task.WaitAsync(Timeout);
            pool.Stop();
            Assert.All(pool.FixedThreads, thread => Assert.False(thread.IsAlive));
        }
        finally { pending.TrySetResult(); }
    }

    [Fact]
    public async Task Stop_ChildOfCompletedCallbackWaitsForOtherWork()
    {
        using var pool = new AsyncThreadPool(2, 2, 0);
        using var release = new ManualResetEventSlim();
        var startShutdown = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var stopped = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            Assert.True(pool.AddTask(() =>
            {
                _ = Task.Run(async () =>
                {
                    await startShutdown.Task;
                    pool.Stop();
                    stopped.SetResult();
                });
            }));
            OccupyWorker(pool, release);
            startShutdown.SetResult();
            Assert.True(SpinWait.SpinUntil(() => pool.IsStopped, Timeout));
            Assert.NotSame(stopped.Task, await Task.WhenAny(stopped.Task, Task.Delay(150)));
            release.Set();
            await stopped.Task.WaitAsync(Timeout);
        }
        finally { startShutdown.TrySetResult(); release.Set(); pool.Stop(); }
    }
}
