// Port of atheriz/tests/test_reload_ticks.py:1
using Atheriz.Core.Concurrency;
using Atheriz.Core.Globals;
using Atheriz.Core.Objects;

namespace Atheriz.Core.Tests.Ported;

[Collection("Ported")]
public class PortedReloadTicksTests
{
    [Fact] public void BrokenAtTick_DoesNotAbortRest()
    {
        using var env = GlobalTestEnv.Enter();
        var ticker = GlobalServices.GetAsyncTicker();
        ticker.Clear();
        var bad = GameObject.Create("BadTick");
        bad.IsTickable = true;
        ObjectRegistry.AddObject(bad);
        var good = GameObject.Create("GoodTick");
        good.IsTickable = true;
        ObjectRegistry.AddObject(good);
        var ex = Record.Exception(() => StartStop.DoReload(ticker: ticker));
        Assert.Null(ex);
        ticker.AddCoro(() => good.Msg("ok"), 0.05);
        Assert.True(ticker.Slots.Count > 0);
        ticker.Clear();
    }
    [Fact] public void MockedNodeHandler_DoesNotCrash()
    {
        using var env = GlobalTestEnv.Enter();
        var ticker = GlobalServices.GetAsyncTicker();
        ticker.Clear();
        // INTENT: existing do_reload tests patch get_node_handler with bare MagicMocks; the helper must tolerate non-iterable shapes by logging and continuing.
        var nh = GlobalServices.GetNodeHandler();
        var field = typeof(NodeHandler).GetField("_areas", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
        var saved = field!.GetValue(nh);
        field.SetValue(nh, null);
        try
        {
            var ex = Record.Exception(() => StartStop.DoReload(ticker: ticker));
            Assert.Null(ex);
            var mi = typeof(StartStop).GetMethod("ReregisterTicks", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static);
            var ex2 = Record.Exception(() => mi!.Invoke(null, new object[]{ticker}));
            Assert.Null(ex2);
        }
        finally
        {
            field.SetValue(nh, saved);
            ticker.Clear();
        }
    }
    [Fact] public void ReregisterTicks_TickableNode_RegisteredOnce()
    {
        // A tickable node lives in the registry AND the grids (AddNode
        // publishes both): one reload — or two — must leave exactly one
        // delegate, not one per sweep per reload.
        using var env = GlobalTestEnv.Enter();
        var pool = new AsyncThreadPool(maxThreads: 2, queueLimit: 100);
        var ticker = new AsyncTicker(pool);
        try
        {
            var nh = GlobalServices.GetNodeHandler();
            var node = new Node(new Coord("rereg-pin", 0, 0, 0)) { IsTickable = true, TickSeconds = 60 };
            nh.AddNode(node);
            var mi = typeof(StartStop).GetMethod("ReregisterTicks", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static);
            Assert.NotNull(mi);
            mi.Invoke(null, new object[] { ticker });
            Assert.Equal(1, ticker.Slots.Values.Sum(s => s.Coros.Count));
            mi.Invoke(null, new object[] { ticker });
            Assert.Equal(1, ticker.Slots.Values.Sum(s => s.Coros.Count));
        }
        finally { ticker.Clear(); pool.Stop(); }
    }

    [Fact]
    public void ReregisterTicks_FractionalCadence_PreservesExternalCallback()
    {
        using var env = GlobalTestEnv.Enter();
        var ticker = GlobalServices.GetAsyncTicker();
        var obj = GameObject.Create("fractional tick");
        obj.IsTickable = true;
        obj.TickSeconds = 61.125;
        ObjectRegistry.AddObject(obj);
        Action external = static () => { };
        ticker.AddCoro(external, 61.125);

        TickRegistrar.ReregisterTicks(ticker);
        var first = ticker.Slots[61.125].Coros;
        TickRegistrar.ReregisterTicks(ticker);
        Assert.True(first.SetEquals(ticker.Slots[61.125].Coros));

        obj.TickSeconds = 72.375;
        TickRegistrar.ReregisterTicks(ticker);
        Assert.Same(external, Assert.Single(ticker.Slots[61.125].Coros));
        Assert.Single(ticker.Slots[72.375].Coros);

        ticker.Clear();
        TickRegistrar.ReregisterTicks(ticker);
        Assert.Single(ticker.Slots[72.375].Coros);
    }

    [Fact]
    public void ReregisterTicks_RemovesDeletedTickableButLeavesSeparatelyRegisteredCallback()
    {
        using var env = GlobalTestEnv.Enter();
        var ticker = GlobalServices.GetAsyncTicker();
        const double interval = 61.125;
        Action external = static () => { };
        ticker.AddCoro(external, interval);
        var removed = GameObject.Create("removed tickable");
        removed.IsTickable = true;
        removed.TickSeconds = interval;
        ObjectRegistry.AddObject(removed);
        TickRegistrar.ReregisterTicks(ticker);
        Assert.Equal(2, ticker.Slots[interval].Coros.Count);

        ObjectRegistry.RemoveObject(removed);
        TickRegistrar.ReregisterTicks(ticker);
        Assert.Same(external, Assert.Single(ticker.Slots[interval].Coros));
    }
}
