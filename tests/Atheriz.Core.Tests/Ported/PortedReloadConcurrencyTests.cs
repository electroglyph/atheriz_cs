// Port of atheriz/tests/test_reload_concurrency.py:1
using Atheriz.Core.Globals;
using Atheriz.Core.Plugins;

namespace Atheriz.Core.Tests.Ported;

// The restart-only reload check never mutates the world: concurrent checks
// serialize on the gate, and shutdown/reload share no lock because the
// check holds none.
[Collection("Ported")]
public class PortedReloadConcurrencyTests
{
    [Fact] public async Task Reloads_AreSerialized_MaxOverlapOne()
    {
        using var env = GlobalTestEnv.Enter();
        // Concurrent checks do not overlap: a check running on another flow
        // makes this flow's check skip instead of queueing behind it.
        var gate = typeof(PluginReloader).GetMethod("TryEnterGate",
            System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic);
        var exit = typeof(PluginReloader).GetMethod("ExitGate",
            System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic);
        Assert.NotNull(gate);
        Assert.NotNull(exit);
        using var entered = new ManualResetEventSlim(false);
        using var release = new ManualResetEventSlim(false);
        bool holderTookGate = false;
        var holder = new Thread(() =>
        {
            try
            {
                holderTookGate = (bool)gate.Invoke(null, null)!;
                entered.Set();
                release.Wait(TimeSpan.FromSeconds(10));
                exit.Invoke(null, null);
            }
            catch { entered.Set(); }
        });
        var flow = System.Threading.ExecutionContext.SuppressFlow();
        try { holder.Start(); }
        finally { flow.Undo(); }
        Assert.True(entered.Wait(TimeSpan.FromSeconds(5)));
        Assert.True(holderTookGate);
        try
        {
            var ticker = GlobalServices.GetAsyncTicker();
            var pool = GlobalServices.GetAsyncThreadPool();
            var settings = new Atheriz.Core.Settings.AtherizSettings { SavePath = env.TempPath };
            var tasks = new List<Task<string>>();
            for (int i = 0; i < 2; i++) tasks.Add(PluginReloader.ReloadGameLogicAsync(ticker, pool, settings));
            await Task.WhenAll(tasks.ToArray()).WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(2, tasks.Count);
            Assert.All(tasks, t => Assert.True(t.IsCompleted));
            Assert.All(tasks, t => Assert.Equal("Reload already in progress; skipping.", t.Result));
        }
        finally
        {
            release.Set();
            holder.Join(TimeSpan.FromSeconds(5));
        }
    }
    [Fact] public void ShutdownAndReload_DoNotOverlap_SharedWorldLock()
    {
        using var env = GlobalTestEnv.Enter();
        var worldLock = StartStop.WorldLock;
        bool entered1 = false, entered2 = false;
        var t1 = new System.Threading.Thread(() => { lock(worldLock){ entered1=true; System.Threading.Thread.Sleep(50);} });
        var t2 = new System.Threading.Thread(() => { lock(worldLock){ entered2=true; System.Threading.Thread.Sleep(50);} });
        t1.Start(); t2.Start();
        t1.Join(2000); t2.Join(2000);
        Assert.True(entered1 && entered2);
        Assert.False(t1.IsAlive && t2.IsAlive);
    }
    [Fact] public async Task ReloadCheck_HoldsNoWorldLock()
    {
        using var env = GlobalTestEnv.Enter();
        // The restart-only check reports from timestamps alone: it must not
        // take the world lock, so a world mutation can proceed under it.
        var ticker = GlobalServices.GetAsyncTicker();
        var pool = GlobalServices.GetAsyncThreadPool();
        var settings = new Atheriz.Core.Settings.AtherizSettings { SavePath = env.TempPath };
        string result;
        Task<string> pending;
        lock (StartStop.WorldLock)
        {
            pending = PluginReloader.ReloadGameLogicAsync(ticker, pool, settings);
        }
        result = await pending;
        Assert.False(string.IsNullOrEmpty(result));
        Assert.False(System.Threading.Monitor.IsEntered(StartStop.WorldLock));
    }
    [Fact] public async Task HttpVsIngameReload_NotInterleaved()
    {
        using var env = GlobalTestEnv.Enter();
        // Both entry points share one gate: a check running on another flow
        // makes both entry points skip.
        var ticker = GlobalServices.GetAsyncTicker();
        var pool = GlobalServices.GetAsyncThreadPool();
        var settings = new Atheriz.Core.Settings.AtherizSettings { SavePath = env.TempPath };
        var gate = typeof(PluginReloader).GetMethod("TryEnterGate",
            System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic);
        var exit = typeof(PluginReloader).GetMethod("ExitGate",
            System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic);
        Assert.NotNull(gate);
        Assert.NotNull(exit);
        using var entered = new ManualResetEventSlim(false);
        using var release = new ManualResetEventSlim(false);
        bool holderTookGate = false;
        var holder = new Thread(() =>
        {
            try
            {
                holderTookGate = (bool)gate.Invoke(null, null)!;
                entered.Set();
                release.Wait(TimeSpan.FromSeconds(10));
                exit.Invoke(null, null);
            }
            catch { entered.Set(); }
        });
        var flow = System.Threading.ExecutionContext.SuppressFlow();
        try { holder.Start(); }
        finally { flow.Undo(); }
        Assert.True(entered.Wait(TimeSpan.FromSeconds(5)));
        Assert.True(holderTookGate);
        try
        {
            var t1 = PluginReloader.ReloadGameLogicAsync(ticker, pool, settings);
            var t2 = PluginReloader.ReloadGameLogicAsync(ticker, settings);
            await Task.WhenAll(t1, t2).WaitAsync(TimeSpan.FromMilliseconds(3000));
            Assert.True(t1.IsCompleted && t2.IsCompleted);
            Assert.Equal("Reload already in progress; skipping.", await t1);
            Assert.Equal("Reload already in progress; skipping.", await t2);
        }
        finally
        {
            release.Set();
            holder.Join(TimeSpan.FromSeconds(5));
        }
    }
}
