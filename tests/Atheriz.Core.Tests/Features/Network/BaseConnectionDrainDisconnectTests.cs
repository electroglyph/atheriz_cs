using Atheriz.Core.Concurrency;
using Atheriz.Core.Network;
using Atheriz.Core.Tests;
using Atheriz.Core.Tests.Ported;

namespace Atheriz.Core.Tests.Features.Network;

// Disconnect during drain clears the queue without invoking handlers: the
// single remaining _disconnected test owns that outcome.
[Collection("Ported")]
public sealed class BaseConnectionDrainDisconnectTests
{
    [Fact]
    public void DisconnectDuringDrain_DropsQueuedHandlers()
    {
        using var env = GlobalTestEnv.Enter();
        var mgr = PortedHelpers.MakeManager(pool: new AsyncThreadPool(maxThreads: 2, queueLimit: 100));
        ConnectionManager.GlobalInstance = mgr;
        var conn = new TestConnection();
        var blockerStarted = new ManualResetEventSlim(false);
        var blockerRelease = new ManualResetEventSlim(false);
        int markersRan = 0;
        Action<BaseConnection, List<object?>, Dictionary<string, object?>> blocker = (_, _, _) =>
        {
            blockerStarted.Set();
            blockerRelease.Wait(TimeSpan.FromSeconds(10));
        };
        Action<BaseConnection, List<object?>, Dictionary<string, object?>> marker = (_, _, _) =>
            Interlocked.Increment(ref markersRan);
        try
        {
            conn.EnqueueInput(blocker, [], []);
            Assert.True(blockerStarted.Wait(5000), "blocker handler did not start");
            conn.EnqueueInput(marker, [], []);
            conn.SetDisconnected(true);
            blockerRelease.Set();
            // The worker finishes the blocker, then sees the disconnect and
            // clears the queue instead of running the marker.
            Thread.Sleep(500);
            Assert.Equal(0, Volatile.Read(ref markersRan));
        }
        finally
        {
            blockerRelease.Set();
            ConnectionManager.GlobalInstance = null;
            mgr.Atp.Stop(wait: false);
        }
    }

    [Fact]
    public void ClearPendingInput_LeavesRunningWorkerInCharge()
    {
        using var env = GlobalTestEnv.Enter();
        var pool = new AsyncThreadPool(maxThreads: 2, queueLimit: 100);
        var manager = PortedHelpers.MakeManager(pool: pool);
        ConnectionManager.GlobalInstance = manager;
        using var connection = new TestConnection();
        using var started = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        using var sentinel = new ManualResetEventSlim();
        using var completed = new ManualResetEventSlim();
        var order = new System.Collections.Concurrent.ConcurrentQueue<string>();

        try
        {
            Assert.True(manager.RegisterConnection("clear-pending", connection));
            connection.EnqueueInput((_, _, _) =>
            {
                started.Set();
                if (release.Wait(TimeSpan.FromSeconds(10))) order.Enqueue("first");
            }, [], []);
            Assert.True(started.Wait(TimeSpan.FromSeconds(5)));
            connection.EnqueueInput((_, _, _) => order.Enqueue("cleared"), [], []);
            connection.ClearPendingInput();
            connection.EnqueueInput((_, _, _) =>
            {
                order.Enqueue("second");
                completed.Set();
            }, [], []);
            Assert.True(pool.AddTask(sentinel.Set));
            Assert.True(sentinel.Wait(TimeSpan.FromSeconds(5)));
            Assert.Empty(order);
            release.Set();
            Assert.True(completed.Wait(TimeSpan.FromSeconds(5)));
            Assert.Equal(["first", "second"], order.ToArray());
        }
        finally
        {
            release.Set();
            pool.Stop();
        }
    }

    private sealed class ThrowOnFirstSubmission() : AsyncThreadPool(maxThreads: 2, queueLimit: 100)
    {
        private int _attempts;

        public override bool AddTask(Action action)
        {
            if (Interlocked.Increment(ref _attempts) == 1)
                throw new InvalidOperationException("submission failed before queueing");
            return base.AddTask(action);
        }
    }

    [Fact]
    public async Task EnqueueInput_SubmissionThrows_RetriesAndPreservesFifoAcrossIdleTransitions()
    {
        using var env = GlobalTestEnv.Enter();
        using var pool = new ThrowOnFirstSubmission();
        var manager = PortedHelpers.MakeManager(pool: pool);
        ConnectionManager.GlobalInstance = manager;
        using var connection = new TestConnection();
        Assert.True(manager.RegisterConnection("drain-retry", connection));
        var handled = new System.Collections.Concurrent.ConcurrentQueue<int>();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));

        var recovered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        connection.EnqueueInput((_, _, _) => recovered.SetResult(), [], []);
        await recovered.Task.WaitAsync(deadline.Token);

        for (int first = 0; first < 40; first += 2)
        {
            int firstIndex = first;
            var complete = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            connection.EnqueueInput((_, _, _) => handled.Enqueue(firstIndex), [], []);
            connection.EnqueueInput((_, _, _) =>
            {
                handled.Enqueue(firstIndex + 1);
                complete.SetResult();
            }, [], []);
            await complete.Task.WaitAsync(deadline.Token);
        }
        Assert.Equal(Enumerable.Range(0, 40), handled);
        manager.Disconnect(connection);
    }
}
