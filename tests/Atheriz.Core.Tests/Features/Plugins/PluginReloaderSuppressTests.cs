using System.Diagnostics;
using Atheriz.Core.Globals;
using Atheriz.Core.Objects;
using Atheriz.Core.Tests;

namespace Atheriz.Core.Tests.Features.Plugins;

// Reload gate and live-untouched pins: a check in progress makes a second
// check skip (never block), and no check path mutates the world, the
// registry, or the ticker.
[Collection("Ported")]
public sealed class PluginReloaderSuppressTests
{
    private static int CountCoros(Atheriz.Core.Concurrency.AsyncTicker ticker)
        => ticker.Slots.Values.Sum(s => s.Coros.Count);

    [Fact]
    public async Task ReloadCheck_GateHeldOnOtherFlow_SkipsWithoutBlocking()
    {
        using var env = GlobalTestEnv.Enter();
        var gate = typeof(Atheriz.Core.Plugins.PluginReloader).GetMethod("TryEnterGate",
            System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic);
        var exit = typeof(Atheriz.Core.Plugins.PluginReloader).GetMethod("ExitGate",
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
        // Suppress the ExecutionContext flow so the holder thread starts with a
        // fresh gate view instead of inheriting this flow's recursion count.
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
            var sw = Stopwatch.StartNew();
            var result = await Atheriz.Core.Plugins.PluginReloader.ReloadGameLogicAsync(ticker, pool, settings);
            sw.Stop();
            Assert.Equal("Reload already in progress; skipping.", result);
            Assert.True(sw.Elapsed < TimeSpan.FromSeconds(5));
        }
        finally
        {
            release.Set();
            holder.Join(TimeSpan.FromSeconds(5));
        }
    }

    [Fact]
    public async Task ReloadCheck_WithBuild_LeavesTicksAndWorldUntouched()
    {
        using var env = GlobalTestEnv.Enter();
        var dir = Path.Combine(Path.GetTempPath(), "atheriz_suppress_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            File.WriteAllText(Path.Combine(dir, "suppressgame.csproj"), "<Project />");
            var settings = new Atheriz.Core.Settings.AtherizSettings { SavePath = Path.Combine(dir, "save") };
            var ticker = GlobalServices.GetAsyncTicker();
            var pool = GlobalServices.GetAsyncThreadPool();
            var ticking = GameObject.Create("suppresstick", isTickable: true);
            ObjectRegistry.AddObject(ticking);
            var countBefore = ObjectRegistry.FilterBy(_ => true).Count;
            var corosBefore = CountCoros(ticker);
            Task<bool> failBuild(string csproj, CancellationToken ct) => Task.FromResult(false);

            // Failed build: aborts with live-untouched, world and ticks intact.
            var aborted = await Atheriz.Core.Plugins.PluginReloader.ReloadGameLogicWithBuildAsync(
                ticker, pool, settings, failBuild, CancellationToken.None);
            Assert.StartsWith("Reload aborted", aborted);
            Assert.Contains("Live code untouched", aborted);
            Assert.Contains(ticking, ObjectRegistry.FilterBy(x => ReferenceEquals(x, ticking)));
            Assert.Equal(countBefore, ObjectRegistry.FilterBy(_ => true).Count);
            Assert.Equal(corosBefore, CountCoros(ticker));

            // Stale-tree check without building: restart-required, still untouched.
            var stale = await Atheriz.Core.Plugins.PluginReloader.ReloadGameLogicAsync(ticker, pool, settings);
            Assert.StartsWith("Restart required", stale);
            Assert.Contains(ticking, ObjectRegistry.FilterBy(x => ReferenceEquals(x, ticking)));
            Assert.Equal(countBefore, ObjectRegistry.FilterBy(_ => true).Count);
            Assert.Equal(corosBefore, CountCoros(ticker));
        }
        finally { try { Directory.Delete(dir, true); } catch { } }
    }
}
