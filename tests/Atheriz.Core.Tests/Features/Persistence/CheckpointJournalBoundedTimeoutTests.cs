using Atheriz.Core.Persistence;
using Atheriz.Core.Tests;

namespace Atheriz.Core.Tests.Features.Persistence;

[Collection("Ported")]
public sealed class CheckpointJournalBoundedTimeoutTests
{
    [Fact]
    [Trait("Category", "Slow")]
    public async Task JournalMark_WhenGateHeld_FailsBoundedInsteadOfHanging()
    {
        using var env = GlobalTestEnv.Enter();
        // Hold the gate on a dedicated thread with no awaits in between: a
        // sync Enter awaited across pool threads would Exit on another thread,
        // where the gate refuses to release another flow's permit (fail-fast)
        // and the semaphore would stay taken for the rest of the process.
        var holder = Task.Run(() =>
        {
            DbWriteGate.Enter();
            try { Thread.Sleep(TimeSpan.FromSeconds(35)); }
            finally { DbWriteGate.Exit(); }
        });
        try
        {
            Task task;
            var flow = System.Threading.ExecutionContext.SuppressFlow();
            try { task = Task.Run(() => CheckpointJournal.MarkDirty(Path.Combine(env.TempPath, "probe-journal"))); }
            finally { flow.Undo(); }
            var completed = await Task.WhenAny(task, Task.Delay(TimeSpan.FromSeconds(40)));
            Assert.Same(task, completed);
            await task.WaitAsync(TimeSpan.FromSeconds(5));
        }
        finally
        {
            await holder.WaitAsync(TimeSpan.FromSeconds(45));
        }
        Assert.False(DbWriteGate.IsHeld);
    }
}
