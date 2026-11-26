// Port of atheriz/tests/test_time.py remaining 18 — faithful individual facts
using System.Text.Json;
using Atheriz.Core.Globals;
using Atheriz.Core.Objects;
using Atheriz.Core.Settings;

namespace Atheriz.Core.Tests.Ported;

[Collection("Ported")]
public class PortedTimeTestsPart3
{
    private static GameTime MakeGt(long ticks = 0, AtherizSettings? s = null)
    {
        s ??= new AtherizSettings();
        var gt = new GameTime(s, autoLoad: false);
        gt.Ticks = ticks;
        var fld = typeof(GameTime).GetField("_alarms", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
        ((System.Collections.IDictionary)fld!.GetValue(gt)!).Clear();
        return gt;
    }

    // Port of test_time.py:284 test_five_minute_ticks — 12 ticks =>1 hour, 1 tick=>5 min
    [Fact]
    public void FiveMinuteTicks_Exact()
    {
        var s = new AtherizSettings { TickMinutes = 5.0 };
        var gt = MakeGt(0, s);
        double tph = s.MinutesPerHour / s.TickMinutes; // 12
        var r = gt.GetTimespan((int)tph);
        Assert.Equal(1, r.Hours);
        var r2 = gt.GetTimespan(1);
        Assert.True(Math.Abs(r2.Minutes - 5.0) < 0.001);
        var gt2 = MakeGt(12, s);
        var t = gt2.GetTime();
        Assert.Equal(1, t.Hour);
        Assert.Equal(0, t.Minute);
    }

    // Port of test_time.py:463 test_week_of_season — handler flag week_of_season >=1
    [Fact]
    public void WeekOfSeason_HandlerFlag()
    {
        var s = new AtherizSettings { TickMinutes = 1.0 };
        var gt = MakeGt(0, s);
        var t = gt.GetTime();
        Assert.True(t.WeekOfSeason >= 1);
    }
}
