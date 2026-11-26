// Port of atheriz/tests/test_reload.py:1
using Atheriz.Core.Globals;

namespace Atheriz.Core.Tests.Ported;

[Collection("Ported")]
public class PortedReloadTests
{
    [Fact] public void Reload_KeepsGameClock()
    {
        using var env = GlobalTestEnv.Enter();
        var gt = GlobalServices.GetGameTime();
        var ticker = GlobalServices.GetAsyncTicker();
        gt.Start(ticker);
        Assert.True(ticker.Slots.Count > 0);
        // Reload must not throw with a running clock; re-registration itself
        // stays pinned by ReloadReRegistersTimeTicker and
        // ReregisterTicks_TickableNode_RegisteredOnce.
        var ex = Record.Exception(() => StartStop.DoReload(ticker: ticker));
        Assert.Null(ex);
        gt.Stop(ticker);
    }
    [Fact] public void Reload_KeepsAutosave()
    {
        using var env = GlobalTestEnv.Enter();
        var ticker = GlobalServices.GetAsyncTicker();
        var settings = new Atheriz.Core.Settings.AtherizSettings { AutosaveMinutes = 5 };
        Autosave.StartAutosave(ticker, settings);
        StartStop.DoReload(ticker: ticker, settings: settings);
        // DoReload restarts autosave when AutosaveMinutes != 0, so the tick
        // must be present after reload — not merely a non-negative count.
        Assert.Contains(ticker.Slots.Values,
            s => s.Coros.Any(d => d.Method.Name.Contains("AutosaveTick")));
        Autosave.StopAutosave(ticker);
    }
    [Fact] public void Reload_BootsMissingGameTimeFromPassedSettings()
    {
        using var env = GlobalTestEnv.Enter();
        var ticker = GlobalServices.GetAsyncTicker();
        var settings = new Atheriz.Core.Settings.AtherizSettings { SavePath = env.TempPath };
        StartStop.DoReload(ticker: ticker, settings: settings);
        try
        {
            var gt = GlobalServices.GetGameTime(settings);
            var field = typeof(GameTime).GetField("_settings", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
            Assert.NotNull(field);
            Assert.Same(settings, field!.GetValue(gt));
        }
        finally { try { GlobalServices.GetGameTime(settings).Stop(ticker); } catch { } }
    }
}
