
namespace Atheriz.Core.Objects;

public partial class GameObject
{
    private static readonly (double threshold, string desc)[] LoudnessLevels = new (double, string)[]
    {
        (20, " nearly inaudible"),
        (40, " faint"),
        (60, ""),
        (80, " loud"),
        (100, " very loud"),
        (120, " extremely loud"),
    };
    private static readonly (double threshold, double pct)[] ReplaceLevels = new (double, double)[]
    {
        (1, 95.0),
        (10, 80.0),
        (20, 60.0),
        (30, 40.0),
        (40, 20.0),
        (50, 10.0),
    };

    // Shared pre-hook core for the identical AtPreHear/AtPreEmitSound shape:
    // both pass the same tuple through the same Hookable/catch-fallback, differing
    // only in the hook name.
    private (bool ok, GameObject emitter, string desc, string msg, double loudness, bool isSay) RunPreHook(HookName hook, GameObject emitter, string soundDesc, string soundMsg, double loudness, bool isSay)
    {
        try { return Hookable<(bool, GameObject, string, string, double, bool)>(hook, () => (true, emitter, soundDesc, soundMsg, loudness, isSay), emitter, soundDesc, soundMsg, loudness, isSay); }
        catch (Exception ex)
        {
            // Fail-open like before (sound still plays), but loudly: a
            // throwing pre-hook must not hide behind a silent success.
            // AtherizLogger never throws out of here (internal guards).
            AtherizLogger.LogWarning($"GameObject pre-hook {hook} threw; proceeding with unmodified sound: {ex.Message}", "GameObject");
            return (true, emitter, soundDesc, soundMsg, loudness, isSay);
        }
    }

    public virtual (bool ok, GameObject emitter, string desc, string msg, double loudness, bool isSay) AtPreHear(GameObject emitter, string soundDesc, string soundMsg, double loudness, bool isSay)
    {
        // hookable wrapper simplified: just call Hookable if hooks exist
        return RunPreHook(HookName.AtPreHear, emitter, soundDesc, soundMsg, loudness, isSay);
    }

    public virtual (bool ok, GameObject emitter, string desc, string msg, double loudness, bool isSay) AtPreEmitSound(GameObject emitter, string soundDesc, string soundMsg, double loudness, bool isSay)
    {
        return RunPreHook(HookName.AtPreEmitSound, emitter, soundDesc, soundMsg, loudness, isSay);
    }

    // Directional suffix shared with area yell (same exact wording/order:
    // " from above you" / " from below you" then " to the {direction}").
    // Empty parts mean same room or no coordinates.
    public static (string ZStr, string DirStr) HearDirection(GameObject? listenerLoc, GameObject? emitterLoc)
    {
        string zStr = "";
        string dirStr = "";
        try
        {
            Coord? ec = emitterLoc is Node en ? en.Coord : (Coord?)null;
            Coord? lc = listenerLoc is Node ln ? ln.Coord : (Coord?)null;
            if (ec is not null && lc is not null && ec.Value.Area == lc.Value.Area)
            {
                var direction = GameUtils.GetDir(lc.Value, ec.Value);
                int zDiff = ec.Value.Z - lc.Value.Z;
                zStr = zDiff == 0 ? "" : (zDiff > 0 ? " from above you" : " from below you");
                if (!string.IsNullOrEmpty(direction)) dirStr = $" to the {direction}";
            }
        }
        catch (Exception logEx) { AtherizLogger.LogDebug($"Suppressed GameObject.HearDirection: {logEx.Message}", "GameObject"); }
        return (zStr, dirStr);
    }

// base returns void in Python, but for uniformity return double like Node
    public virtual double AtHear(GameObject emitter, string soundDesc, string soundMsg, double loudness, bool isSay)
    {
        return Hookable(HookName.AtHear, () =>
        {
            if (!CanHear) return 0.0;
        var loc = ResolveLocationObject();
        if (loc is null) return 0;
        string adj = " deafening";
        foreach (var (thr, desc) in LoudnessLevels) { if (loudness < thr) { adj = desc; break; } }
        if (isSay && !string.IsNullOrEmpty(soundMsg))
        {
            double replacePct = 0;
            foreach (var (thr, pct) in ReplaceLevels) { if (loudness < thr) { replacePct = pct; break; } }
            if (replacePct > 0)
            {
                soundMsg = GameUtils.WordReplace(soundMsg, replacePct / 100.0);
            }
        }
        var emitterLoc = emitter.ResolveLocationObject();
        // if same location or emitter has no location -> direct
        if (emitterLoc == loc || emitterLoc is null)
        {
            Msg($"You hear something{adj}: {soundDesc}{soundMsg}");
        }
        else
        {
            var (zStr, dirStr) = HearDirection(loc, emitterLoc);
            Msg($"You hear something{adj}{zStr}{dirStr}: {soundDesc}{soundMsg}");
        }
            return 0.0;
        }, emitter, soundDesc, soundMsg, loudness, isSay);
    }

    public virtual void AtEmitSound(string soundDesc, string soundMsg, double loudness, bool isSay)
    {
        Hookable<int>(HookName.AtEmitSound, () =>
        {
            // AtHear renders desc+msg, so only skip when there is nothing to render at all.
            if (string.IsNullOrEmpty(soundMsg) && string.IsNullOrEmpty(soundDesc)) return 0;
            var loc = ResolveLocationObject();
            var allow1 = AtPreEmitSound(this, soundDesc, soundMsg, loudness, isSay);
            if (!allow1.ok) return 0;
            soundDesc = allow1.desc; soundMsg = allow1.msg; loudness = allow1.loudness; isSay = allow1.isSay;
            var emitter = allow1.emitter;
            if (loc is not null)
            {
                // Single type test: the node location (when present) serves the
                // pre-emit gate, the contents broadcast, and the BFS below.
                var nodeLoc = loc as Node;
                // loc pre emit
                if (nodeLoc is not null)
                {
                    var allow2 = nodeLoc.AtPreEmitSound(allow1.emitter, soundDesc, soundMsg, loudness, isSay);
                    if (!allow2.ok) return 0;
                    soundDesc = allow2.desc; soundMsg = allow2.msg; loudness = allow2.loudness; isSay = allow2.isSay;
                    // The node gate may swap the emitter (a proxy speaking
                    // through an effect): fan-out below must use the gated
                    // emitter, not the pre-gate one.
                    emitter = allow2.emitter;
                }
                // broadcast to contents that can hear in source room
                var contents = nodeLoc is not null ? nodeLoc.GetContents() : Globals.ObjectRegistry.Get(loc.ContentsSnapshot);
                foreach (var o in contents)
                {
                    if (!o.CanHear) continue;
                    var pre = o.AtPreHear(emitter, soundDesc, soundMsg, loudness, isSay);
                    if (!pre.ok) continue;
                    o.AtHear(pre.emitter, pre.desc, pre.msg, pre.loudness, pre.isSay);
                }
                // BFS propagation to neighboring nodes faithful to base_obj.py:1869-1913
                if (nodeLoc is not null)
                {
                    var srcNode = nodeLoc;
                    var nh = NodeHandler.GetCurrent() ?? GlobalServices.GetNodeHandler();
                    var c = srcNode.Coord;
                    var area = nh.GetArea(c.Area);
                    if (area is not null)
                    {
                        // Determine attenuation at source
                        var doors = nh.GetDoors(c);
                        bool open = doors is null || doors.Count == 0 || doors.Values.Any(d => !d.Closed);
                        double attenuation = open ? srcNode.OpenAttenuation : srcNode.EnclosedAttenuation;
                        double nextLoud = loudness - attenuation;
                        var sourceLocal = (c.X, c.Y, c.Z);
                        // `seen` guards every enqueue including the seeds, so each
                        // node dequeues at most once — no separate visited set needed.
                        var seen = new HashSet<(int,int,int)>{ sourceLocal };
                        var queue = new Queue<(Node node, double loud)>();
                        foreach (var neighbor in area.GetNeighbors(sourceLocal))
                        {
                            if (neighbor is not null)
                            {
                                var ncoord = (neighbor.Coord.X, neighbor.Coord.Y, neighbor.Coord.Z);
                                seen.Add(ncoord);
                                queue.Enqueue((neighbor, nextLoud));
                            }
                        }
                        while (queue.Count>0)
                        {
                            var (node, nodeLoud) = queue.Dequeue();
                            var ncoord = (node.Coord.X, node.Coord.Y, node.Coord.Z);
                            double ret = node.AtHear(emitter, soundDesc, soundMsg, nodeLoud, isSay);
                            if (ret > 0)
                            {
                                foreach (var neighbor in area.GetNeighbors(ncoord))
                                {
                                    if (neighbor is null) continue;
                                    var nnc = (neighbor.Coord.X, neighbor.Coord.Y, neighbor.Coord.Z);
                                    if (!seen.Contains(nnc))
                                    {
                                        seen.Add(nnc);
                                        queue.Enqueue((neighbor, ret));
                                    }
                                }
                            }
                        }
                    }
                }
            }
            return 0;
        }, soundDesc, soundMsg, loudness, isSay);
    }

    public bool EmitSound(string soundDesc, string soundMsg, double loudness, bool isSay = false)
    {
        // Explicit drop accounting: a pool rejection warns AND reports
        // false so callers can react — never a silent loss.
        try
        {
            var pool = GlobalServices.GetAsyncThreadPool();
            if (pool is not null)
            {
                if (!pool.AddTask(() => AtEmitSound(soundDesc, soundMsg, loudness, isSay)))
                {
                    AtherizLogger.LogWarning($"[Sound] Task queue full; sound from {this} dropped.");
                    return false;
                }
                return true;
            }
        }
        catch (Exception logEx) { AtherizLogger.LogDebug($"Suppressed GameObject.EmitSound: {logEx.Message}", "GameObject"); }
        AtEmitSound(soundDesc, soundMsg, loudness, isSay);
        return true;
    }

}
