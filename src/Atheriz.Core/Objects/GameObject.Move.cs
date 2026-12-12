using Atheriz.Core.Persistence.Dto;

namespace Atheriz.Core.Objects;

// Faithful to base_obj.py:2105 no invention. See Plan2 Phase 12 spec.
public partial class GameObject
{
    // --- hooks ---
// advisory hookable, returns bool gate (can abort)
    // Spec: advisory before cannot abort except AtPreMove specialized — here AtPreMove itself is gate.
    public virtual bool AtPreMove(GameObject? destination, string? toExit = null)
    {
        // Hookable wrapper: before hooks advisory, replace hooks override
        return Hookable(HookName.AtPreMove, () =>
        {
            var locObj = ResolveLocationObject();
            if (locObj is not null && !locObj.Access(this, "exit")) return false;
            if (destination is not null && !destination.Access(this, "enter")) return false;
            return true;
        }, destination, toExit);
    }

// advisory hookable
    public virtual void AtPostMove(MoveDetails move)
    {
        Hookable(HookName.AtPostMove, () => 0, move);
    }

    public virtual bool AtPreObjectLeave(GameObject? destination, string? toExit = null)
    {
        return Hookable(HookName.AtPreObjectLeave, () => true, destination, toExit);
    }
    public virtual void AtObjectLeave(GameObject? destination, string? toExit = null)
    {
        Hookable(HookName.AtObjectLeave, () => 0, destination, toExit);
    }
    public virtual bool AtPreObjectReceive(GameObject? source, string? fromExit = null)
    {
        return Hookable(HookName.AtPreObjectReceive, () => true, source, fromExit);
    }
    public virtual void AtObjectReceive(GameObject? source, string? fromExit = null)
    {
        Hookable(HookName.AtObjectReceive, () => 0, source, fromExit);
    }

    // For Node subclasses, override to provide proper at_pre_object_* checks
    // (Node.cs will override these virtuals)

    // --- content helpers ---
    // Keep existing AddContent/RemoveContent; add object overloads for API parity spec: AddObject(GameObject), RemoveObject, ForContents(Action)
    public void AddObject(GameObject obj)
    {
        if (obj is null) return;
        // Ordered two-lock hold: the old container-then-child sequence
        // (container write, release, child Location write) inverted MoveTo's
        // CompareLockOrder set and deadlocked opposite-direction moves
        // (ABBA). Both locks now join in the same global order MoveTo uses.
        if (ReferenceEquals(obj, this))
        {
            _lock.EnterWriteLock();
            try
            {
                if (_flags.IsDeleted) return;
                AddLocatedChild(obj.Id); _flags.IsModified = true;
            }
            finally { _lock.ExitWriteLock(); }
            return;
        }
        GameObject first = CompareLockOrder(this, obj) <= 0 ? this : obj;
        GameObject second = ReferenceEquals(first, this) ? obj : this;
        first.SyncRoot.EnterWriteLock();
        try
        {
            second.SyncRoot.EnterWriteLock();
            try
            {
                // A deleted container accepts no new contents: without this, an add
                // landing after a recursive-delete walk snapshot escapes deletion
                // with a dangling location at a deleted parent. The child is left
                // untouched at its previous location.
                if (_flags.IsDeleted) return;
                AddLocatedChild(obj.Id); _flags.IsModified = true;
                // Own write locks are held, so assign directly — no nested acquire.
                if (!obj.IsNode)
                {
                    obj._location = new LocationRef.ObjectLocation(Id);
                    obj._flags.IsModified = true;
                }
            }
            finally { second.SyncRoot.ExitWriteLock(); }
        }
        finally { first.SyncRoot.ExitWriteLock(); }
    }

    public void RemoveObject(GameObject obj)
    {
        if (obj is null) return;
        // Ordered two-lock hold, mirror of AddObject: R6 pins only
        // MoveTo-vs-MoveTo, while Remove-vs-MoveTo deadlocked the same way.
        if (ReferenceEquals(obj, this))
        {
            _lock.EnterWriteLock();
            try { RemoveChild(obj.Id); _flags.IsModified = true; }
            finally { _lock.ExitWriteLock(); }
            return;
        }
        GameObject first = CompareLockOrder(this, obj) <= 0 ? this : obj;
        GameObject second = ReferenceEquals(first, this) ? obj : this;
        first.SyncRoot.EnterWriteLock();
        try
        {
            second.SyncRoot.EnterWriteLock();
            try
            {
                RemoveChild(obj.Id); _flags.IsModified = true;
                // Mirror AddObject: Location was pointed at this container, so clear
                // it (base_obj.py leaves location alone, but C# maintains Location on
                // add — leaving it would resolve a stale location via the registry).
                if (!obj.IsNode && obj._location is LocationRef.ObjectLocation ol && ol.ObjectId == this.Id)
                {
                    obj._location = LocationRef.NullLocation.Instance;
                    obj._flags.IsModified = true;
                }
            }
            finally { second.SyncRoot.ExitWriteLock(); }
        }
        finally { first.SyncRoot.ExitWriteLock(); }
    }

    /// <summary>
    /// Helper to resolve current LocationRef to live GameObject/Node via ObjectRegistry.
    /// </summary>
    public GameObject? ResolveLocationObject() => ResolveLocationObject(Location);

    internal static GameObject? ResolveLocationObject(LocationRef loc)
    {
        if (loc is LocationRef.ObjectLocation ol)
        {
            return ObjectRegistry.GetSingle(ol.ObjectId);
        }
        if (loc is LocationRef.CoordLocation cl)
        {
            // O(1) handler index first, registry scan only for ungridded nodes.
            return ObjectRegistry.FindNodeByCoord(cl.Coord);
        }
        return null;
    }

    private int _lastTouchedBy = -1;
    public int LastTouchedBy { get => Read(() => _lastTouchedBy); set => Write(() => _lastTouchedBy = value); }

    internal void RemapRoomLocation(Coord from, Coord to)
    {
        _lock.EnterWriteLock();
        try
        {
            if (_location is not LocationRef.CoordLocation current || current.Coord != from) return;
            _location = LocationRef.FromCoord(to);
            _flags.IsModified = true;
        }
        finally { _lock.ExitWriteLock(); }
    }

    // Discover the lock set before the hooks. A coordinate ends the chain:
    // resolving it while holding object locks would invert grid edit order.
    private bool CollectMoveChain(GameObject destination,
        Dictionary<GameObject, LocationRef> parents, Dictionary<GameObject, HashSet<int>> descendants)
    {
        GameObject? current = destination;
        while (current is not null && !current.IsNode)
        {
            var location = current.Location;
            if (current.Id == Id || !parents.TryAdd(current, location)) return false;
            if (location is LocationRef.CoordLocation) return true;
            current = location is LocationRef.ObjectLocation parent
                ? ObjectRegistry.GetSingle(parent.ObjectId) : null;
        }
        if (current is not null || !IsContainer) return true;

        // An incomplete parent chain can hide stale downward membership.
        Stack<GameObject> pending = new();
        pending.Push(this);
        while (pending.TryPop(out var container))
        {
            if (descendants.ContainsKey(container)) continue;
            var contents = container.ContentsSnapshot;
            descendants.Add(container, contents);
            foreach (int id in contents)
            {
                if (id == destination.Id) return false;
                if (ObjectRegistry.GetSingle(id) is { IsContainer: true } child) pending.Push(child);
            }
        }
        return true;
    }

    // Typed front doors: each forwards to the object core so callers get
    // compiler-checked destinations instead of manual is-dispatch at call sites.
    public bool MoveTo(GameObject? destination, GameObject? caller = null, bool force = false, bool announce = true, string? toExit = null)
        => MoveTo((object?)destination, caller, force, announce, toExit);
    public bool MoveTo(Coord destination, GameObject? caller = null, bool force = false, bool announce = true, string? toExit = null)
        => MoveTo((object?)destination, caller, force, announce, toExit);
    // Named (not an overload): a LocationRef overload would make MoveTo(null)
    // ambiguous between GameObject? and LocationRef. LocationRef callers use
    // this name or the object core.
    public bool MoveToLocation(LocationRef destination, GameObject? caller = null, bool force = false, bool announce = true, string? toExit = null)
        => MoveTo((object?)destination, caller, force, announce, toExit);
    public bool MoveToNowhere(GameObject? caller = null, bool force = false, bool announce = true, string? toExit = null)
        => MoveTo((object?)null, caller, force, announce, toExit);
    public bool MoveTo(object? destination, GameObject? caller = null, bool force = false, bool announce = true, string? toExit = null)
        => MoveTo(destination, caller, force, announce, toExit, out _);
    // Churn-reporting overload for bulk movers: `changed` is true only
    // when membership actually moved. A concurrent bulk mover's MoveTo on
    // the same item then reports (true, false) instead of firing a second
    // round of hooks/announces for a no-op.
    public bool MoveTo(object? destination, GameObject? caller, bool force, bool announce, string? toExit, out bool changed)
    {
        changed = false;
        var destObj = destination switch
        {
            GameObject obj => obj,
            Coord coord => ObjectRegistry.FindNodeByCoord(coord),
            LocationRef location => ResolveLocationObject(location),
            _ => null
        };
        if (destObj is null && destination is not (null or LocationRef.NullLocation)) return false;

        return MoveToResolved(destObj, caller, force, announce, toExit, ref changed);
    }

    internal bool MoveThroughExit(Node destination, ExitCommand exit)
    {
        bool changed = false;
        return MoveToResolved(destination, null, false, true, exit.ExitName, ref changed, exit);
    }

    private bool MoveToResolved(GameObject? destObj, GameObject? caller, bool force, bool announce,
        string? toExit, ref bool changed, ExitCommand? exit = null)
    {
        if (!force)
        {
            var effectiveCaller = caller ?? this;
            if (!Access(effectiveCaller, "move")) return false;
            if (!AtPreMove(destObj, toExit)) return false;
        }

        if (destObj is null)
        {
            var nullSnap = Location;
            GameObject? locObj = ResolveLocationObject(nullSnap);
            // Same ordered-acquire discipline as the main path — loc then
            // self in CompareLockOrder sequence, not loc-always-first.
            if (locObj is not null && !ReferenceEquals(locObj, this))
            {
                List<GameObject> pair = [locObj, this];
                pair.Sort(CompareLockOrder);
                foreach (var o in pair) o.SyncRoot.EnterWriteLock();
                try
                {
                    // R6 re-verify (same as the main path): abort if this
                    // moved between the resolve above and the acquire here,
                    // instead of removing from a stale room. Record
                    // value-compare against the pre-acquire snapshot.
                    if (!Equals(_location, nullSnap)) return false;
                    locObj.RemoveChild(this.Id); locObj._flags.IsModified = true;
                    _location = LocationRef.NullLocation.Instance; _flags.IsModified = true;
                    changed = true;
                }
                finally
                {
                    for (int i = pair.Count - 1; i >= 0; i--)
                        try { pair[i].SyncRoot.ExitWriteLock(); } catch (Exception logEx) { AtherizLogger.LogDebug($"Suppressed GameObject.MoveTo: {logEx.Message}", "GameObject"); }
                }
            }
            else
            {
                _lock.EnterWriteLock();
                try
                {
                    if (!Equals(_location, nullSnap)) return false;
                    _location = LocationRef.NullLocation.Instance;
                    _flags.IsModified = true;
                }
                finally { _lock.ExitWriteLock(); }
            }
            AtPostMove(new(locObj, null, toExit, force));
            return true;
        }

        if (destObj.Id == Id) return false;
        Dictionary<GameObject, LocationRef>? parents = null;
        Dictionary<GameObject, HashSet<int>>? descendants = null;
        if (!destObj.IsNode && !CollectMoveChain(destObj, parents = [], descendants = [])) return false;

        // Resolve old location from the live map first; if the in-memory link
        // is gone, fall back to the ever-created registry entry so an
        // unloaded-but-persisted location still resolves instead of stranding
        // the move with no source to detach from.
        GameObject? oldLoc = ResolveLocationObject();
        if (oldLoc is null && Location is LocationRef.ObjectLocation olLoc)
            oldLoc = ObjectRegistry.GetEver(olLoc.ObjectId);

        List<GameObject> toLock = [this, destObj];
        if (oldLoc is not null && !ReferenceEquals(oldLoc, destObj) && !ReferenceEquals(oldLoc, this))
            toLock.Add(oldLoc);
        if (parents is not null && descendants is not null)
        {
            HashSet<GameObject> participants = new(toLock, ReferenceEqualityComparer.Instance);
            participants.UnionWith(parents.Keys);
            participants.UnionWith(descendants.Keys);
            toLock = [.. participants];
        }
        toLock.Sort(CompareLockOrder);

        // pre-gates run with NO location locks held (user hooks can
        // move things and take other locks, so they must not run under the
        // sort_locks order established below).
        // Unified gate arms: null and non-null oldLoc took the same
        // (oldLoc, null) receive arguments, so one guarded call covers both.
        // The re-verify guard below keeps its shape (simplify.md 8.4 covers
        // that staging, not these arms).
        if (oldLoc is not null && oldLoc.IsNode)
        {
            if (!oldLoc.AtPreObjectLeave(destObj, toExit)) return false;
        }
        if (destObj.IsNode)
        {
            if (!destObj.AtPreObjectReceive(oldLoc, null)) return false;
        }

        // Snapshot the live location BEFORE the re-verify below: the
        // under-lock check compares live _location against this snapshot,
        // so the two must observe the same era. (Snapshotting after the
        // re-verify would let a move landing between them pair a fresh
        // snapshot with a stale oldLoc and pass vacuously.) Every window
        // is then covered: resolve->snapshot by the re-verify, snapshot->
        // check by the under-lock compare. No locks held here, so the
        // property read is order-safe.
        var locSnapshot = Location;
        // The pre-gates above run with no location locks held and hooks can move
        // things (see the comment above). If `this` is no longer where the gates
        // ran, abort instead of removing from a stale room and double-inserting
        // into the destination. Compare by id, not instance — a load-graft
        // may swap the location object for a fresh instance with the same id,
        // which is still the same location, not a concurrent move.
        {
            var curLoc = ResolveLocationObject();
            bool sameLoc = (curLoc is null && oldLoc is null)
                || (curLoc is not null && oldLoc is not null && curLoc.Id == oldLoc.Id);
            if (!sameLoc) return false;
        }

        int acquired = 0;
        try
        {
            foreach (var participant in toLock)
            {
                participant.SyncRoot.EnterWriteLock();
                acquired++;
            }
            // A deleted mover must not re-home into room contents:
            // AtPostPuppet re-MoveTo(force:true) and any racing thread
            // would otherwise plant a ghost member in a live room.
            if (destObj.IsDeleted || IsDeleted) return false;
            // Hooks can edit either endpoint after dispatch. Both rooms are
            // locked here, so validation and the membership change are atomic.
            if (exit is not null && (oldLoc is not Node origin || origin.Coord != exit.Location
                || destObj is not Node target || target.Coord != exit.Destination
                || !origin.HasExit(exit.ExitName, exit.Destination))) return false;
            if (parents is not null)
                foreach (var (obj, location) in parents)
                    if (obj._location != location || obj._flags.IsDeleted) return false;
            if (descendants is not null)
                foreach (var (container, contents) in descendants)
                    if (!container._contents.SetEquals(contents)) return false;
            if (!Equals(_location, locSnapshot)) return false;
            // Same-id grafts stay id-compared, never instance-compared: a
            // hook may swap the location object for a fresh instance with
            // the same id mid-move (hot-reload shape), which is still the
            // same location, not a concurrent move (pinned by
            // MoveToGraftedOriginTests). Mutating the resolved instance is
            // safe there — the unregistered stale copy has no other holders.
            if (oldLoc is not null && !ReferenceEquals(destObj, oldLoc))
            {
                oldLoc.RemoveChild(this.Id);
                destObj.AddLocatedChild(this.Id);
                oldLoc.IsModified = true;
                destObj.IsModified = true;
                changed = true;
            }
            else if (oldLoc is null)
            {
                // No old loc — just add to destination
                destObj.AddLocatedChild(this.Id);
                destObj.IsModified = true;
                changed = true;
            }

            LocationRef newLocRef;
            if (destObj.IsNode && destObj is Node destNode2)
                newLocRef = LocationRef.FromCoord(destNode2.Coord);
            else
                newLocRef = new LocationRef.ObjectLocation(destObj.Id);

            // Need to update own fields without deadlock (we already hold dest/old locks, need own lock)
            // Own SyncRoot is already held (it joined the ordered toLock
            // set above), so assign directly — no nested acquire.
            _location = newLocRef;
            _lastTouchedBy = destObj.Id;
            _flags.IsModified = true;

        }
        finally
        {
            for (int i = acquired - 1; i >= 0; i--)
                toLock[i].SyncRoot.ExitWriteLock();
        }

        if (destObj is Node exitNode)
        {
            try { exitNode.AddExitsForObject(this); } catch (Exception logEx) { AtherizLogger.LogDebug($"Suppressed GameObject.MoveTo: {logEx.Message}", "GameObject"); }
        }

        // advisory leave/receive hooks run AFTER location locks are
        // released (oldLoc/destObj locals stay valid). No locks held here.
        // Same fold as the pre-gates above: null oldLoc passes through as
        // the null receive source, matching both prior branches.
        if (oldLoc is not null && oldLoc.IsNode)
            oldLoc.AtObjectLeave(destObj, toExit);
        if (destObj.IsNode)
            destObj.AtObjectReceive(oldLoc, null);

        AtPostMove(new(oldLoc, destObj, toExit, force));

        if (announce && oldLoc is not null && oldLoc.IsNode && destObj.IsNode)
        {
            // cross-node announce: compute reverse_link (get_reverse_link) and call announce_move_to/from
            string? reverseName = null;
            if (oldLoc is Node oldN && destObj is Node destN)
            {
                reverseName = GetReverseLinkName(oldN, destN);
            }
            // One exclusion list serves both announces (read-only downstream);
            // each call still builds its own mapping (MsgContents mutates it).
            List<GameObject> moveExclude = [this];
            AnnounceMoveTo(oldLoc, toExit, moveExclude);
            AnnounceMoveFrom(destObj, reverseName, moveExclude);
        }
        else if (announce && destObj.IsNode)
        {
            // Reverse-link lookup is dead here: this branch runs only when NOT
            // (oldLoc is Node && destObj is Node), so with destObj.IsNode true
            // oldLoc is never a Node and the pattern test cannot match.
            string? reverseName = null;
            AnnounceMoveFrom(destObj, reverseName);
        }

        if (destObj.IsNode && destObj is Node destNodeForMap)
        {
            try
            {
                var mapHandler = GlobalServices.GetMapHandlerOrDefault(); // best-effort global singleton if exists
                if (mapHandler is not null)
                {
                    Coord? oldCoord = null;
                    if (oldLoc is Node oldN2) oldCoord = oldN2.Coord;
                    // oldCoord null if from object inventory or none
                    // Fix double-map: IsPc+IsMapable PCs previously sent two maps for same toMap
                    // (MoveListener.Render(true)+MoveMapable.Render(true)); second map overwrote first's
                    // pendingBackground merge, losing highlight when background arrived before maps.
                    // Use combined single render for both roles.
                    if (this.IsPc && this.IsMapable) mapHandler.MoveListenerAndMapable(this, destNodeForMap.Coord, oldCoord);
                    else
                    {
                        if (this.IsPc) mapHandler.MoveListener(this, destNodeForMap.Coord, oldCoord);
                        if (this.IsMapable) mapHandler.MoveMapable(this, destNodeForMap.Coord, oldCoord);
                    }
                }
            }
            catch (Exception logEx) { AtherizLogger.LogDebug($"Suppressed GameObject.MoveTo: {logEx.Message}", "GameObject"); }
        }

        // Follow/wander invalidation — Port spec: clear followers if needed
        // In Python, FollowScript handles follower movement; here we just keep spec stub: if NoFollow set, clear followers that are not builders (mirrors follow.py NoFollow)
        // For MoveTo, the spec says follow/wander invalidation (clear followers if needed) — we treat as no-op but document.
        // If this object is being followed, followers will be moved via FollowScript's at_post_move hook (already triggered above).
        // No additional handling required for faithful port; leaving as stub.

        if (IsPc && destObj.IsNode)
        {
            try
            {
                var appearance = AtLook(destObj);
                if (!string.IsNullOrEmpty(appearance)) Msg(appearance);
            }
            catch (Exception logEx) { AtherizLogger.LogDebug($"Suppressed GameObject.MoveTo: {logEx.Message}", "GameObject"); }
        }

        return true;
    }

    // Coordinates change during room edits. Order nodes by stable identity.
    internal static int CompareLockOrder(GameObject a, GameObject b)
    {
        int kind = b.IsNode.CompareTo(a.IsNode);
        return kind != 0 ? kind : a.Id.CompareTo(b.Id);
    }

    private string? GetReverseLinkName(Node from, Node to)
    {
        // Simplified: check if 'to' has a link back to 'from'
        try
        {
            var links = to.GetLinks();
            foreach (var l in links)
            {
                if (l.Coord.Equals(from.Coord)) return l.Name;
            }
        }
        catch (Exception logEx) { AtherizLogger.LogDebug($"Suppressed GameObject.GetReverseLinkName: {logEx.Message}", "GameObject"); }
        return null;
    }

    public void AnnounceMoveFrom(GameObject destination, string? fromExit, List<GameObject>? exclude = null)
    {
        if (destination is null) return;
        // Hoisted: an inline index-initializer mapping followed by further
        // named args misparses (Roslyn reads `{ ["mover"]` as a collection
        // element); a local avoids it. Announces carry type="move"
        // (base_obj.py:1572-1579). The mapping stays per-call (MsgContents
        // TryAdds into it); the exclusion list is read-only downstream, so a
        // caller may share one across both announces of a single move.
        var moveMapping = new Dictionary<string, object?> { ["mover"] = this };
        List<GameObject> moveExclude = exclude ?? [this];
        // Need destination's msg_contents
        if (destination is Node destNode)
        {
            if (string.IsNullOrEmpty(fromExit))
                destNode.MsgContents($"$You(mover) $conj({MoveVerb}) in.", fromObj: this, mapping: moveMapping, exclude: moveExclude, msgType: "move");
            else
            {
                string fromStr = fromExit == "up" ? "from above" : fromExit == "down" ? "from below" : $"from the {fromExit}";
                destNode.MsgContents($"$You(mover) $conj({MoveVerb}) in {fromStr}.", fromObj: this, mapping: moveMapping, exclude: moveExclude, msgType: "move");
            }
        }
        else
        {
            // Generic object destination: just msg_contents if container
            if (destination.IsContainer)
                destination.MsgContents($"$You(mover) $conj({MoveVerb}) in.", fromObj: this, mapping: moveMapping, exclude: moveExclude, msgType: "move");
        }
    }

    public void AnnounceMoveTo(GameObject sourceLocation, string? toExit, List<GameObject>? exclude = null)
    {
        if (sourceLocation is null) return;
        var moveMapping = new Dictionary<string, object?> { ["mover"] = this };
        List<GameObject> moveExclude = exclude ?? [this];
        if (sourceLocation is Node srcNode)
        {
            if (string.IsNullOrEmpty(toExit))
                srcNode.MsgContents($"$You(mover) $conj({MoveVerb}) away.", fromObj: this, mapping: moveMapping, exclude: moveExclude, msgType: "move");
            else
            {
                string toStr = toExit == "up" ? "upwards" : toExit == "down" ? "downwards" : $"to the {toExit}";
                srcNode.MsgContents($"$You(mover) $conj({MoveVerb}) {toStr}.", fromObj: this, mapping: moveMapping, exclude: moveExclude, msgType: "move");
            }
        }
        else
        {
            if (sourceLocation.IsContainer)
                sourceLocation.MsgContents($"$You(mover) $conj({MoveVerb}) away.", fromObj: this, mapping: moveMapping, exclude: moveExclude, msgType: "move");
        }
    }


    // Helper for Node AddExits
    internal void AddExitsForObject(GameObject obj)
    {
        // This will be handled by Node.AddExits; stub for GameObject container
    }
}
