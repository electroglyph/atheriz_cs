namespace Atheriz.Core.Globals;

public partial class NodeHandler
{
    // --- simple helpers ---
    public Dictionary<string,Door>? GetDoors(Coord coord)
    {
        Lock3.EnterReadLock();
        try { return _doors.TryGetValue(coord,out var d) ? new Dictionary<string,Door>(d, StringComparer.OrdinalIgnoreCase): null; }
        finally { Lock3.ExitReadLock(); }
    }
    // The caller holds Lock3 write; this helper takes none.
    private Dictionary<string,Door> GetOrCreateDoorDictLocked(Coord c)
    {
        if (!_doors.TryGetValue(c,out var d)) { d=new(StringComparer.OrdinalIgnoreCase); _doors[c]=d; }
        return d;
    }
    public void AddDoor(Door door)
    {
        Lock3.EnterWriteLock();
        try
        {
            var d=GetOrCreateDoorDictLocked(door.FromCoord);
            d[door.FromExit]=door;
            var d2=GetOrCreateDoorDictLocked(door.ToCoord);
            d2[door.ToExit]=door;
            _modified3=true;
            _doorGen++;
        }
        finally { Lock3.ExitWriteLock(); }
        // nesting). MapClose/MapOpen already implement the post_grid (+pre_grid
        // if non-empty) stamp + render; the MapEnabled gate only skips render
        // work when maps are disabled.
        try { if (door.Closed) door.MapClose(); else door.MapOpen(); } catch (Exception logEx) { AtherizLogger.LogDebug($"Suppressed NodeHandler.AddDoor: {logEx.Message}", "NodeHandler"); }
    }
    // not by exit-name key.
    private static void RemoveDoorValue(Dictionary<string,Door> d, Door door)
    {
        List<string>? rem = null;
        foreach (var kv in d) if (Equals(kv.Value, door)) (rem ??= new()).Add(kv.Key);
        if (rem is not null) foreach (var k in rem) d.Remove(k);
    }
    public void RemoveDoor(Door door)
    {
        Lock3.EnterWriteLock();
        try
        {
            if(_doors.TryGetValue(door.FromCoord,out var d)) RemoveDoorValue(d, door);
            if(_doors.TryGetValue(door.ToCoord,out var d2)) RemoveDoorValue(d2, door);
            _modified3=true;
            // Gen bump (AddDoor parity — see RemoveTransition). No tombstone:
            // doors are values inside the per-coord dict row, which Save
            // rewrites wholesale, so the removal persists without a delete.
            _doorGen++;
        }
        finally { Lock3.ExitWriteLock(); }
        var fromNode=GetNode(door.FromCoord);
        fromNode?.RemoveLink(door.FromExit);
        var toNode=GetNode(door.ToCoord);
        toNode?.RemoveLink(door.ToExit);
        // render per (area,z)); after releasing Lock3, no lock nesting.
        try
        {
            var mh = GlobalServices.GetMapHandlerOrDefault();
            if (mh is not null && door.SymbolCoord is not null)
            {
                HashSet<(string, int)> seen = [];
                foreach (var coord in new[] {door.FromCoord, door.ToCoord})
                {
                    if (coord.Equals(default(Coord))) continue;
                    if (!seen.Add((coord.Area, coord.Z))) continue;
                    mh.GetMapInfo(coord.Area, coord.Z)?.UpdateGrid(door.SymbolCoord.Value, " ");
                }
            }
        }
        catch (Exception logEx) { AtherizLogger.LogDebug($"Suppressed NodeHandler.RemoveDoor: {logEx.Message}", "NodeHandler"); }
    }
    public void AddNode(Node node)
    {
        // Upgradeable read: two threads creating the same area concurrently
        // used to build duplicate NodeAreas (last-wins lost a grid).
        NodeArea? area;
        Lock.EnterUpgradeableReadLock();
        try
        {
            if (!_areas.TryGetValue(node.Coord.Area, out area))
            {
                area = new NodeArea(node.Coord.Area);
                Lock.EnterWriteLock();
                try
                {
                    if (!_areas.TryGetValue(node.Coord.Area, out var raced)) { _areas[area.Name] = area; _modified = true; _areaGen++; }
                    else area = raced;
                }
                finally { Lock.ExitWriteLock(); }
            }
        }
        finally { Lock.ExitUpgradeableReadLock(); }
        var grid=area.GetOrAddGrid(node.Coord.Z);
        grid.AddNode(node);
        using (WriteScope()) { _modified=true; _areaGen++; }
        ObjectRegistry.AddObject(node);
    }
    public void AddArea(NodeArea area)
    {
        using (WriteScope()) { _areas[area.Name]=area; _modified=true; _areaGen++; }
    }
    public void ReplaceArea(NodeArea area)
    {
        // Evict-then-install: a blind overwrite orphans the prior
        // generation's nodes in the registry (stale ids with no tombstone).
        // Collect under the handler lock, evict after release (RemoveObject
        // takes the registry AllLock) — same order as Clear().
        List<Node> evict = new();
        Lock.EnterWriteLock();
        try
        {
            if (_areas.TryGetValue(area.Name, out var old))
                foreach (var g in old.Grids.Values)
                    foreach (var n in g.Nodes.Values)
                        evict.Add(n);
            _areas[area.Name]=area; _modified=true; _areaGen++;
        }
        finally { Lock.ExitWriteLock(); }
        foreach (var n in evict)
            try { ObjectRegistry.RemoveObject(n); } catch (Exception logEx) { AtherizLogger.LogDebug($"Suppressed NodeHandler.ReplaceArea: {logEx.Message}", "NodeHandler"); }
    }
    public void RemoveArea(string name)
    {
        NodeArea? area=null;
        Lock.EnterWriteLock();
        try { _areas.Remove(name,out area); _modified=true; _areaGen++; _removedAreas.Add(name); }
        finally { Lock.ExitWriteLock(); }
// pop + area.clear() only. Nodes stay
        // registered (Python leaks them from _ALL_OBJECTS); only clear()
        // evicts, mirroring Python.
        area?.Clear();
    }
    public void Clear()
    {
        // Lock order handler -> registry: collect under the handler lock,
        // evict after release (RemoveObject takes the registry AllLock).
        List<Node> evict;
        Lock.EnterWriteLock();
        try
        {
            evict = [];
            foreach (var a in _areas.Values)
                foreach (var g in a.Grids.Values)
                    foreach (var n in g.Nodes.Values)
                        evict.Add(n);
            foreach (var k in _areas.Keys) _removedAreas.Add(k);
            _areas.Clear(); _modified = true; _areaGen++;
        }
        finally { Lock.ExitWriteLock(); }
        foreach (var n in evict)
            try { ObjectRegistry.RemoveObject(n); } catch (Exception logEx) { AtherizLogger.LogDebug($"Suppressed NodeHandler.Clear: {logEx.Message}", "NodeHandler"); }
        Lock2.EnterWriteLock();
        try { foreach (var k in _transitions.Keys) _removedTrans.Add(k); _transitions.Clear(); _modified2=true; _transGen++; }
        finally { Lock2.ExitWriteLock(); }
        Lock3.EnterWriteLock();
        try { foreach (var k in _doors.Keys) _removedDoors.Add(k); _doors.Clear(); _modified3=true; _doorGen++; }
        finally { Lock3.ExitWriteLock(); }
    }
    public NodeArea? GetArea(string name)
    {
        using (ReadScope()) { return _areas.TryGetValue(name,out var a)?a:null; }
    }
    public List<NodeArea> GetAreas()
    {
        using (ReadScope()) { return _areas.Values.ToList(); }
    }
    public Node? GetNode(Coord coord)
    {
        // Single-hold snapshot: area→grid→node resolve under one handler read
        // hold, so Clear/RemoveArea cannot swap the generation mid-traversal
        // and hand back a node from a discarded area. The nested area/grid
        // takes follow the established handler→area→grid order and re-enter
        // cleanly (all three locks allow recursion).
        Lock.EnterReadLock();
        try
        {
            if (!_areas.TryGetValue(coord.Area, out var area)) return null;
            var grid = area.GetGrid(coord.Z);
            return grid?.GetNode(coord.X, coord.Y);
        }
        finally { Lock.ExitReadLock(); }
    }
    public void RemoveNode(Coord coord) => RemoveNode(coord, null);

    internal void RemoveNode(Coord coord, Node? expected)
    {
        // Resolve + grid-remove stay under one write hold (split
        // acquisitions let a mid-sequence coord replace leak one instance
        // and drop the other), but the registry eviction runs after
        // release: RemoveObject takes the registry AllLock, so evicting
        // inside the hold inverts the handler -> registry order that
        // ReplaceArea() and Clear() keep. (SupportsRecursion: the nested
        // read locks below are re-entrant.)
        Node? node;
        Lock.EnterWriteLock();
        try
        {
            node = GetNode(coord);
            if (expected is not null && !ReferenceEquals(expected, node)) return;
            var area = GetArea(coord.Area);
            var grid = area?.GetGrid(coord.Z);
            grid?.RemoveNode((coord.X, coord.Y));
            _modified = true; _areaGen++;
        }
        finally { Lock.ExitWriteLock(); }
        if (node is not null)
            try { ObjectRegistry.RemoveObject(node); } catch (Exception logEx) { AtherizLogger.LogDebug($"Suppressed NodeHandler.RemoveNode: {logEx.Message}", "NodeHandler"); }
    }
    public List<Node> GetNodes(IEnumerable<Coord> coords)
    {
        ArgumentNullException.ThrowIfNull(coords);
        // Single-hold batch lookup: one handler read scope for every coord
        // instead of one acquisition per coord. Same nesting as GetNode
        // (handler → area → grid, all recursion-capable), same order,
        // same null-skip — the snapshot is only more consistent.
        List<Node> res = [];
        Lock.EnterReadLock();
        try
        {
            foreach (var c in coords)
            {
                if (!_areas.TryGetValue(c.Area, out var area)) continue;
                var n = area.GetGrid(c.Z)?.GetNode(c.X, c.Y);
                if (n is not null) res.Add(n);
            }
        }
        finally { Lock.ExitReadLock(); }
        return res;
    }
    public void AddTransition(Transition t)
    {
        Lock2.EnterWriteLock();
        try { _transitions[(t.FromCoord, t.ToCoord)] = t; _modified2 = true; _transGen++; }
        finally { Lock2.ExitWriteLock(); }
    }
    // Destination-only removal drops every fan-in edge to dest (previously at
    // most one could exist); tombstones record the exact (from,to) keys.
    // Prefer the exact-key overload below: bulk removal by destination alone
    // deletes fresh edges from other sources added concurrently.
    public void RemoveTransition(Coord dest)
    {
        Lock2.EnterWriteLock();
        // Gen bump (AddTransition parity): without it a concurrent save can
        // snapshot, then clear _modified2 post-commit and lose this removal.
        try
        {
            foreach (var k in _transitions.Keys.Where(k => k.To.Equals(dest)).ToList())
            {
                _transitions.Remove(k);
                _removedTrans.Add(k);
            }
            _modified2 = true;
            _transGen++;
        }
        finally { Lock2.ExitWriteLock(); }
    }
    // Exact-key removal for link teardown: removes only the (from, dest)
    // edge, so a concurrent AddLink from another source to the same dest
    // survives. Callers tearing down a known link must use this.
    public void RemoveTransition(Coord from, Coord dest)
    {
        Lock2.EnterWriteLock();
        try
        {
            var key = (from, dest);
            if (_transitions.Remove(key))
                _removedTrans.Add(key);
            _modified2 = true;
            _transGen++;
        }
        finally { Lock2.ExitWriteLock(); }
    }
    public List<Transition> FindTransitions(int? fromZ=null,int? toZ=null,string? fromArea=null,string? toArea=null)
    {
        int req=0;
        if(fromZ is not null) req++; if(toZ is not null) req++; if(fromArea is not null) req++; if(toArea is not null) req++;
        List<Transition> res = [];
        Lock2.EnterReadLock();
        try
        {
            foreach(var t in _transitions.Values)
            {
                int m=0;
                if(fromZ is not null && t.FromCoord.Z==fromZ) m++;
                if(toZ is not null && t.ToCoord.Z==toZ) m++;
                if(fromArea is not null && t.FromCoord.Area==fromArea) m++;
                if(toArea is not null && t.ToCoord.Area==toArea) m++;
                if(m==req) res.Add(t);
            }
        }
        finally { Lock2.ExitReadLock(); }
        return res;
    }

    // One choke point for the RemapDoors/RemapTransitions first-wins merges:
    // a relocated entry landing on an occupied destination is dropped loudly,
    // never silently clobbered. Plain generics, no reflection; the warning
    // text and log scope stay per-caller so both messages are byte-identical.
    private static bool TryInsertFirstWins<TKey, TVal>(Dictionary<TKey, TVal> dst, TKey key, TVal value, string warnMsg, string logScope)
        where TKey : notnull
    {
        if (dst.TryAdd(key, value)) return true;
        try { AtherizLogger.LogWarning(warnMsg); } catch (Exception logEx) { AtherizLogger.LogDebug($"Suppressed NodeHandler.{logScope}: {logEx.Message}", "NodeHandler"); }
        return false;
    }
    public void RemapDoors(Dictionary<Coord, Coord> oldToNewFull, Dictionary<(int,int),(int,int)> remap)
    {
        Lock3.EnterWriteLock();
        try
        {
            Dictionary<Coord, Dictionary<string, Door>> relocated = [];
            foreach (var oldFull in oldToNewFull.Keys.ToList())
            {
                if (_doors.TryGetValue(oldFull, out var dict))
                {
                    _doors.Remove(oldFull);
                    relocated[oldToNewFull[oldFull]] = dict;
                    // The old-coord row must die in the DB or the next Load
                    // resurrects the pre-move dict alongside the relocated one.
                    _removedDoors.Add(oldFull);
                }
            }
            foreach (var (newFull, doorsDict) in relocated)
            {
                if (!_doors.TryGetValue(newFull, out var existing))
                    _doors[newFull] = doorsDict;
                else
                    // First-wins like RemapTransitions below: the pre-existing dict
                    // stays, per-name newcomers are dropped loudly —
                    // never silently clobber on a merge.
                    foreach (var kv in doorsDict)
                        TryInsertFirstWins(existing, kv.Key, kv.Value,
                            $"RemapDoors: dropping relocated door '{kv.Key}' at {newFull} (destination already has one).",
                            "RemapDoors");
            }
            HashSet<Door> seenRef = [];
            foreach (var doorsDict in relocated.Values)
            {
                foreach (var door in doorsDict.Values)
                {
                    if (!seenRef.Add(door)) continue;
                    door.Lock.EnterWriteLock();
                    try
                    {
                        int fdx = 0, fdy = 0, tdx = 0, tdy = 0;
                        var from = door.FromCoord;
                        var to = door.ToCoord;
                        if (oldToNewFull.TryGetValue(from, out var newFrom))
                        {
                            fdx = newFrom.X - from.X;
                            fdy = newFrom.Y - from.Y;
                            from = newFrom;
                        }
                        if (oldToNewFull.TryGetValue(to, out var newTo))
                        {
                            tdx = newTo.X - to.X;
                            tdy = newTo.Y - to.Y;
                            to = newTo;
                        }
                        // Paired publish (see Door.SetEndpoints): two separate
                        // sets would strand a mixed generation for concurrent
                        // GetNodes snapshots.
                        door.SetEndpoints(from, to);
                        // The symbol cell is stamped into both endpoint grids,
                        // but it is a single coord: it cannot follow two
                        // different deltas. The From side anchors door identity
                        // (exit naming, MapClose order), so its delta wins;
                        // the To delta applies only when From did not move.
                        int dx = (fdx != 0 || fdy != 0) ? fdx : tdx;
                        int dy = (fdx != 0 || fdy != 0) ? fdy : tdy;
                        if (door.SymbolCoord is not null && (dx != 0 || dy != 0))
                            door.SymbolCoord = (door.SymbolCoord.Value.X + dx, door.SymbolCoord.Value.Y + dy);
                    }
                    finally { door.Lock.ExitWriteLock(); }
                }
            }
            if (relocated.Count > 0) { _modified3 = true; _doorGen++; }
        }
        finally { Lock3.ExitWriteLock(); }
    }
    // Overload for NodeGrid call with only Coord map
    public void RemapDoors(Dictionary<Coord, Coord> oldToNewFull)
        => RemapDoors(oldToNewFull, []);

    // Room moves are simultaneous. Remove every old key before inserting
    // replacements so swaps cannot overwrite or move the same edge twice.
    internal void MoveTransitionEndpoints(Dictionary<Coord, Coord> moves)
    {
        using (WriteScope2())
        {
            var edges = _transitions.Where(pair => moves.ContainsKey(pair.Key.From)
                || moves.ContainsKey(pair.Key.To)).ToList();
            if (edges.Count == 0) return;
            foreach (var (key, _) in edges)
            {
                _transitions.Remove(key);
                _removedTrans.Add(key);
            }
            foreach (var (key, edge) in edges)
            {
                var from = moves.GetValueOrDefault(key.From, key.From);
                var to = moves.GetValueOrDefault(key.To, key.To);
                _transitions.TryAdd((from, to), new Transition(from, to, edge.Name));
            }
            _modified2 = true;
            _transGen++;
        }
    }

    public void RemapTransitions(Dictionary<Coord, Coord> oldToNewFull)
    {
        Lock2.EnterWriteLock();
        try
        {
            // Snapshot the caller dict: it may be mutated concurrently, and
            // half a remap must never persist.
            var moves = oldToNewFull.ToList();
            if (moves.Count == 0) return;

            // Stale-from drop: ApplyMoves re-adds cross-area edges with fresh
            // From coords right after this call. One scan replaces one full
            // transition scan per moved source.
            var movedSources = new HashSet<Coord>(moves.Select(m => m.Key));
            List<(Coord From, Coord To)>? staleFrom = null;
            foreach (var key in _transitions.Keys)
                if (movedSources.Contains(key.From)) (staleFrom ??= []).Add(key);
            if (staleFrom is not null)
            {
                foreach (var key in staleFrom)
                {
                    _transitions.Remove(key);
                    _removedTrans.Add(key);
                    _modified2 = true;
                    _transGen++;
                }
            }

            // Index the surviving edges by destination once. Relocated edges
            // join a later bucket only when that destination still has a move
            // to process, preserving chained remaps in caller order.
            var byDestination = new Dictionary<Coord, List<KeyValuePair<(Coord From, Coord To), Transition>>>();
            foreach (var kv in _transitions)
            {
                if (!byDestination.TryGetValue(kv.Key.To, out var bucket))
                    byDestination[kv.Key.To] = bucket = [];
                bucket.Add(kv);
            }
            var remainingDestinations = new HashSet<Coord>(moves.Select(m => m.Key));
            foreach (var (oldFull, newFull) in moves)
            {
                remainingDestinations.Remove(oldFull);
                if (!byDestination.TryGetValue(oldFull, out var pending)) continue;
                byDestination.Remove(oldFull);
                foreach (var kv in pending)
                {
                    var key = kv.Key;
                    var trans = kv.Value;
                    _transitions.Remove(key);
                    trans.Lock.EnterWriteLock();
                    try { trans.ToCoord = newFull; } finally { trans.Lock.ExitWriteLock(); }
                    var newKey = (trans.FromCoord, newFull);
                    // Never silently clobber a pre-existing destination edge:
                    // first-wins, the dropped relocation is logged loudly.
                    bool inserted = TryInsertFirstWins(_transitions, newKey, trans,
                        $"RemapTransitions: dropping relocated edge to {newFull} (destination already has one).",
                        "RemapTransitions");
                    _modified2 = true;
                    _transGen++;
                    // Old-coord row must die in the DB (see RemapDoors).
                    _removedTrans.Add(key);
                    if (inserted && remainingDestinations.Contains(newFull))
                    {
                        if (!byDestination.TryGetValue(newFull, out var later))
                            byDestination[newFull] = later = [];
                        later.Add(new KeyValuePair<(Coord From, Coord To), Transition>(newKey, trans));
                    }
                }
            }
        }
        finally { Lock2.ExitWriteLock(); }
    }
}
