using System.Runtime.CompilerServices;
using Atheriz.Core.Concurrency;
using Atheriz.Core.Objects;

namespace Atheriz.Core.Globals;

// Typed tick re-registration for reload paths. Every delegate this helper
// installs is tracked per ticker, so re-registration evicts exactly its own
// stale entries (deleted objects, changed cadences) instead of inspecting
// compiler-generated closure fields. Delegates installed by anyone else
// (GameTime, autosave, hand-rolled AddCoro) are never touched.
public static class TickRegistrar
{
    private sealed class Registrations
    {
        public readonly Lock Gate = new();
        public readonly Dictionary<int, (Action Act, TimeSpan Interval)> ById = new();
    }

    private static readonly ConditionalWeakTable<AsyncTicker, Registrations> _registrations = new();

    /// <summary>
    /// Re-registers registry tickables and node-grid tickables on the tick
    /// ticker exactly once each (a node lives in both — the grid sweep skips
    /// nodes the registry sweep already gathered). Repeat calls are
    /// idempotent: already-registered delegates are kept, never stacked.
    /// </summary>
    public static void ReregisterTicks(AsyncTicker ticker)
    {
        ArgumentNullException.ThrowIfNull(ticker);
        var regs = _registrations.GetValue(ticker, _ => new Registrations());
        // Gather-then-register: the registry sweep used to register every
        // tickable inline and the grid sweep re-registered tickable nodes
        // with no dedupe (nodes are AddObject'd — NodeHandler.AddNode), so
        // one tickable node got two delegates and ticked twice per interval.
        List<(GameObject Go, string Label)> tickables = [];
        try
        {
            foreach (var obj in ObjectRegistry.FilterBy(o => o.IsTickable))
            {
                tickables.Add((obj, "object"));
            }
        }
        catch (Exception ex) { Atheriz.Core.AtherizLogger.LogError($"Tick re-registration failed (objects):\n{ex}"); }

        try
        {
            var nh = GlobalServices.TryGetNodeHandler();
            if (nh is not null)
            {
                List<NodeArea> areas;
                // GetAreas snapshots under its own read lock; wrapping it in
                // another read here only works via lock recursion.
                areas = nh.GetAreas();
                foreach (var area in areas)
                {
                    List<NodeGrid> grids;
                    area.Lock.EnterReadLock();
                    try { grids = area.Grids.Values.ToList(); }
                    finally { area.Lock.ExitReadLock(); }
                    foreach (var grid in grids)
                    {
                        List<Node> nodes;
                        grid.Lock.EnterReadLock();
                        try { nodes = grid.Nodes.Values.Where(n => n.IsTickable).ToList(); }
                        finally { grid.Lock.ExitReadLock(); }
                        foreach (var node in nodes)
                        {
                            if (!tickables.Any(t => ReferenceEquals(t.Go, node))) tickables.Add((node, "node"));
                        }
                    }
                }
            }
        }
        catch (Exception ex) { Atheriz.Core.AtherizLogger.LogError($"Node tick re-registration failed:\n{ex}"); }

        // Key by object id: the registry keys by id too, so two live
        // instances never share one. First sweep wins on collision.
        var desired = new Dictionary<int, (GameObject Go, double Seconds, string Label)>();
        foreach (var (go, label) in tickables)
        {
            double seconds = 1.0;
            try { seconds = go.TickSeconds; } catch { seconds = 1.0; }
            if (seconds <= 0) seconds = 1.0;
            if (!desired.ContainsKey(go.Id)) desired[go.Id] = (go, seconds, label);
        }

        lock (regs.Gate)
        {
            foreach (var (id, (act, interval)) in regs.ById.ToList())
            {
                if (desired.TryGetValue(id, out var want)
                    && want.Seconds == interval.TotalSeconds
                    && IsPresent(ticker, act, interval))
                    continue;
                try { ticker.RemoveCoro(act, interval); }
                catch (Exception ex) { Atheriz.Core.AtherizLogger.LogError($"Failed to remove tick for object {id}:\n{ex}"); }
                regs.ById.Remove(id);
            }
            foreach (var (id, (go, seconds, label)) in desired)
            {
                if (regs.ById.ContainsKey(id)) continue;
                var interval = TimeSpan.FromSeconds(seconds);
                var atTick = TryGetAtTick(go, label, id);
                if (atTick is null) continue;
                try
                {
                    ticker.AddCoro(atTick, interval);
                    regs.ById[id] = (atTick, interval);
                }
                catch (Exception ex) { Atheriz.Core.AtherizLogger.LogError($"Failed to re-register tick for {label} {id}:\n{ex}"); }
            }
        }
    }

    // Drops tracked state for one ticker (used after ticker.Clear wipes
    // every delegate, including tracked ones). Public so tests can isolate
    // one ticker generation from the next.
    public static void ForgetTicker(AsyncTicker ticker)
    {
        ArgumentNullException.ThrowIfNull(ticker);
        _registrations.Remove(ticker);
    }

    internal static void RemoveObjectTick(AsyncTicker ticker, GameObject old)
    {
        if (!_registrations.TryGetValue(ticker, out var registrations)) return;
        lock (registrations.Gate)
        {
            if (registrations.ById.Remove(old.Id, out var entry))
                ticker.RemoveCoro(entry.Act, entry.Interval);
        }
    }

    private static bool IsPresent(AsyncTicker ticker, Action act, TimeSpan interval)
    {
        try
        {
            return ticker.TryGetSlot(interval.TotalSeconds, out var slot) && slot is not null && slot.ContainsCoro(act);
        }
        catch
        {
            return false;
        }
    }

    private static Action? TryGetAtTick(GameObject go, string label, int id)
    {
        // Typed dispatch: every tickable is a GameObject (Node overrides
        // AtTick). Tick faults stay silent per-tick, matching the old
        // Invoke catch-swallow.
        try
        {
            return () => { try { go.AtTick(); } catch (Exception ex) { AtherizLogger.LogWarning($"AtTick failed on '{go.Name}': {ex.Message}"); } };
        }
        catch (Exception ex)
        {
            Atheriz.Core.AtherizLogger.LogError($"Failed to re-register tick for {label} {id}:\n{ex}");
            return null;
        }
    }
}
