using Atheriz.Core.Persistence;
using Atheriz.Core.Tests;

namespace Atheriz.Core.Tests.Features.Persistence;

[Collection("Ported")]
public sealed class CheckpointJournalBoundedTimeoutTests
{
    [Fact]
    public async Task JournalMark_WhenGateHeld_FailsBoundedInsteadOfHanging()
    {
        using var env = GlobalTestEnv.Enter();
        DbWriteGate.Enter();
        try
        {
            Task task;
            var flow = System.Threading.ExecutionContext.SuppressFlow();
            try { task = Task.Run(() => CheckpointJournal.MarkDirty(Path.Combine(env.TempPath, "probe-journal"))); }
            finally { flow.Undo(); }
            var completed = await Task.WhenAny(task, Task.Delay(TimeSpan.FromSeconds(35)));
            Assert.Same(task, completed);
            await task.WaitAsync(TimeSpan.FromSeconds(5));
        }
        finally
        {
            try { DbWriteGate.Exit(); } catch { }
        }
        Assert.False(DbWriteGate.IsHeld);
    }
}
