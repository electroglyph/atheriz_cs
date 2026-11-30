using Atheriz.Core;
using Atheriz.Core.Concurrency;
using Atheriz.Core.Globals;
using Atheriz.Core.Network;
using Atheriz.Core.Objects;
using Atheriz.Core.Utils;


namespace Atheriz.Core.Tests.Features.Concurrency;

// AsyncTicker TimeSlot duplicate accessors stay consistent.
[Collection("Ported")]
public class AsyncTickerTests
{
    [Fact]
    public void Ticker_DupAccessors_Agree()
    {
        // Behavior pin: TimeSlot.running/Coros duplicates must stay
        // consistent until the aliases are removed.
        var pool = new AsyncThreadPool(maxThreads: 1);
        try
        {
            var slot = new AsyncTicker.TimeSlot(TimeSpan.FromSeconds(1), pool);
            Assert.Equal(slot.Running, slot.running);
            Assert.Equal(slot.Coros.Count, slot.CorosSnapshot.Count);
        }
        finally { pool.Stop(wait: false); }
    }

    private sealed class TickProbe : GameObject { }

    private static int CountCoros(AsyncTicker ticker) => ticker.Slots.Values.Sum(s => s.Coros.Count);

    [Fact]
    public async Task TickerSlot_StuckAsyncCoro_PendingHoldExpiresAndTicksAgain()
    {
        // A never-completing async coro must not pin its slot forever — the
        // pending hold expires and the slot ticks the coro again.
        using var env = GlobalTestEnv.Enter();
        using var pool = new AsyncThreadPool(maxThreads: 2, queueLimit: 100, reliefLimit: 0);
        var ticker = new AsyncTicker(pool);
        try
        {
            var interval = TimeSpan.FromMilliseconds(50);
            int ticks = 0;
            var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            Func<Task> stuck = async () => { Interlocked.Increment(ref ticks); await gate.Task; };
            ticker.AddCoro(stuck, interval);
            var slot = ticker.GetSlot(interval.TotalSeconds);
            Assert.NotNull(slot);
            slot!.PendingHoldTimeout = TimeSpan.FromMilliseconds(200);
            var sw = System.Diagnostics.Stopwatch.StartNew();
            while (Volatile.Read(ref ticks) < 2 && sw.Elapsed < TimeSpan.FromSeconds(10))
                await Task.Delay(20);
            Assert.True(Volatile.Read(ref ticks) >= 2, "stuck coro was never re-ticked; pending hold never expired");
        }
        finally { ticker.Clear(); pool.Stop(); }
    }

    [Fact]
    public async Task ClearingTickerDiscardsQueuedTicksFromPreviousRegistration()
    {
        using var pool = new AsyncThreadPool(maxThreads: 1, reliefLimit: 0);
        var ticker = new AsyncTicker(pool);
        var interval = TimeSpan.FromMilliseconds(20);
        using var unblock = new ManualResetEventSlim();
        using var workerStarted = new ManualResetEventSlim();
        int oldCalls = 0;
        var replacement = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            Assert.True(pool.AddTask(() =>
            {
                workerStarted.Set();
                unblock.Wait(TimeSpan.FromSeconds(10));
            }));
            Assert.True(workerStarted.Wait(TimeSpan.FromSeconds(5)));
            ticker.AddCoro(() => Interlocked.Increment(ref oldCalls), interval);
            Assert.True(SpinWait.SpinUntil(() => pool.QueueCount > 0, TimeSpan.FromSeconds(5)));
            ticker.Clear();
            ticker.AddCoro(() => replacement.TrySetResult(), interval);
            unblock.Set();
            await replacement.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(0, Volatile.Read(ref oldCalls));
        }
        finally
        {
            unblock.Set();
            ticker.Clear();
            pool.Stop();
        }
    }

    [Fact]
    public async Task RegistrationsAddedWhileClearedSlotStopsRemainReachable()
    {
        using var pool = new AsyncThreadPool(maxThreads: 1, reliefLimit: 0);
        var ticker = new AsyncTicker(pool);
        ticker.AddCoro(() => { }, 60);
        var oldSlot = Assert.IsType<AsyncTicker.TimeSlot>(ticker.GetSlot(60));
        var lockField = typeof(AsyncTicker.TimeSlot).GetField("_lock",
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
        var slotLock = Assert.IsType<Lock>(lockField?.GetValue(oldSlot));
        var deadline = TimeSpan.FromSeconds(5);
        using var release = new ManualResetEventSlim();
        using var locked = new ManualResetEventSlim();
        // Stall only the old slot's Stop so Clear and AddCoro use their real locks.
        var holder = Task.Run(() =>
        {
            lock (slotLock)
            {
                locked.Set();
                release.Wait(TimeSpan.FromSeconds(10));
            }
        });
        Task clear = Task.CompletedTask;
        try
        {
            Assert.True(locked.Wait(deadline));
            clear = Task.Run(ticker.Clear);
            Assert.True(SpinWait.SpinUntil(() => ticker.GetSlot(60) is null, deadline));
            ticker.AddCoro(() => { }, 60);
            Assert.False(clear.IsCompleted);
            release.Set();
            await clear.WaitAsync(deadline);
            var newSlot = Assert.IsType<AsyncTicker.TimeSlot>(ticker.GetSlot(60));
            Assert.True(newSlot.Running);
            Assert.False(oldSlot.Running);
        }
        finally
        {
            release.Set();
            await Task.WhenAll(holder, clear).WaitAsync(deadline);
            ticker.Clear();
        }
    }

    [Fact]
    public async Task ExpiredInvocationCompletingLeavesItsRetryPending()
    {
        using var pool = new AsyncThreadPool(maxThreads: 1, reliefLimit: 0);
        var slot = new AsyncTicker.TimeSlot(TimeSpan.FromMilliseconds(20), pool)
        {
            PendingHoldTimeout = TimeSpan.FromMilliseconds(100)
        };
        var first = new TaskCompletionSource();
        var retry = new TaskCompletionSource();
        var retryStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int calls = 0;
        slot.AddCoro(() =>
        {
            if (Interlocked.Increment(ref calls) == 1) return first.Task;
            slot.PendingHoldTimeout = TimeSpan.Zero;
            retryStarted.TrySetResult();
            return retry.Task;
        });
        try
        {
            slot.Start();
            await retryStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            first.SetResult();
            // Observe several subsequent timer passes while the retry is outstanding.
            var observed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            int passes = 0;
            slot.AddCoro(() => { if (++passes >= 5) observed.TrySetResult(); });
            await observed.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(2, Volatile.Read(ref calls));
        }
        finally
        {
            slot.Stop();
            first.TrySetResult();
            retry.TrySetResult();
        }
    }

    [Fact]
    public async Task RestartingSlotGivesCallbacksANewCancellationToken()
    {
        using var pool = new AsyncThreadPool(maxThreads: 1, reliefLimit: 0);
        var slot = new AsyncTicker.TimeSlot(TimeSpan.FromMilliseconds(20), pool);
        var tokens = System.Threading.Channels.Channel.CreateUnbounded<CancellationToken>();
        slot.AddCoro(async token =>
        {
            tokens.Writer.TryWrite(token);
            await Task.Delay(Timeout.InfiniteTimeSpan, token).ConfigureAwait(false);
        });
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        try
        {
            slot.Start();
            var first = await tokens.Reader.ReadAsync(deadline.Token);
            slot.Stop();
            Assert.True(first.IsCancellationRequested);
            slot.Start();
            var second = await tokens.Reader.ReadAsync(deadline.Token);
            Assert.False(second.IsCancellationRequested);
            slot.Stop();
            Assert.True(second.IsCancellationRequested);
        }
        finally { slot.Stop(); }
    }
}
