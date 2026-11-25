using Atheriz.Core.Concurrency;
using Atheriz.Core.Globals;
using Atheriz.Core.Objects;
using Atheriz.Core.Settings;
using Atheriz.Core.Tests;

namespace Atheriz.Core.Tests.Features.Globals;

// The shared tick-registration helper keeps reload sweeps working: a
// re-registration covers registry tickables and node-grid tickables on the
// tick ticker exactly once each (a node lives in both — the grid sweep
// skips nodes the registry sweep already gathered), repeats are idempotent,
// and deleted tickables are evicted without inspecting closures.
[Collection("Ported")]
public class TickReregistrationTests
{
    private static void Reset()
    {
        ObjectRegistry.ClearAll();
        GlobalServices.Reset();
        MapEdit.Reset();
    }

    [Fact]
    public void DoReload_ReregistersObjectAndNodeTicks()
    {
        using var env = GlobalTestEnv.Enter();
        NodeHandler? nh = null;
        var ticker = new AsyncTicker();
        try
        {
            nh = new NodeHandler(autoLoad: false);
            GlobalServices.SetNodeHandler(nh);
            var obj = GameObject.Create("tickobj", isTickable: true);
            ObjectRegistry.AddObject(obj);
            var node = new Node(new Coord("tickarea", 0, 0, 0));
            node.IsTickable = true;
            nh.AddNode(node);
            var settings = new AtherizSettings { TimeSystemEnabled = false, AutosaveMinutes = 0 };
            StartStop.DoReload(settings, ticker);
            int total = ticker.Slots.Values.Sum(s => s.Coros.Count);
            // One registry object + one node (registry + grid membership
            // registers a single delegate, not one per sweep).
            Assert.Equal(2, total);
        }
        finally
        {
            try { ticker.Stop(); } catch (Exception) { }
            NodeHandler.SetCurrent(null);
            StartStop.Reset();
            Reset();
        }
    }

    private sealed class TickProbe : GameObject { }

    private static int CountCoros(AsyncTicker ticker) => ticker.Slots.Values.Sum(s => s.Coros.Count);

    [Fact]
    public void ReregisterTicks_IsIdempotent_NoDuplicateCoros()
    {
        using var env = GlobalTestEnv.Enter();
        using var pool = new AsyncThreadPool(maxThreads: 2, queueLimit: 100);
        var ticker = new AsyncTicker(pool);
        try
        {
            var o = new TickProbe { IsTickable = true, TickSeconds = 60 };
            ObjectRegistry.AddObject(o);
            Assert.Equal(0, CountCoros(ticker));
            TickRegistrar.ReregisterTicks(ticker);
            Assert.Equal(1, CountCoros(ticker));
            TickRegistrar.ReregisterTicks(ticker);
            Assert.Equal(1, CountCoros(ticker));
            // Foreign delegates (not installed by the registrar) are left
            // alone: the helper only manages its own registrations.
            ticker.AddCoro(static () => { }, TimeSpan.FromSeconds(60));
            TickRegistrar.ReregisterTicks(ticker);
            Assert.Equal(2, CountCoros(ticker));
        }
        finally { TickRegistrar.ForgetTicker(ticker); ticker.Clear(); pool.Stop(); }
    }

    [Fact]
    public void ReregisterTicks_EvictsDelegateTargetingDeletedTickable()
    {
        // A tick delegate whose object was deleted is evicted on the next
        // re-registration — tracked by id, with no closure inspection.
        using var env = GlobalTestEnv.Enter();
        using var pool = new AsyncThreadPool(maxThreads: 2, queueLimit: 100, reliefLimit: 0);
        var ticker = new AsyncTicker(pool);
        try
        {
            var o = new TickProbe { IsTickable = true, TickSeconds = 60 };
            ObjectRegistry.AddObject(o);
            TickRegistrar.ReregisterTicks(ticker);
            Assert.Equal(1, CountCoros(ticker));
            ObjectRegistry.RemoveObject(o);
            TickRegistrar.ReregisterTicks(ticker);
            Assert.Equal(0, CountCoros(ticker));
        }
        finally { TickRegistrar.ForgetTicker(ticker); ticker.Clear(); pool.Stop(); }
    }
}
