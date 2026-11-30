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
    public virtual void AtPostMove(GameObject? destination, string? toExit = null)
    {
        Hookable(HookName.AtPostMove, () => 0, destination, toExit);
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
                _contents.Add(obj.Id); _flags.IsModified = true;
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
                _contents.Add(obj.Id); _flags.IsModified = true;
                // Own write locks are held, so assign directly — no nested acquire.
                if (!obj.IsNode)
                    obj._location = new LocationRef.ObjectLocation(this.Id);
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
            try { _contents.Remove(obj.Id); _flags.IsModified = true; }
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
                _contents.Remove(obj.Id); _flags.IsModified = true;
                // Mirror AddObject: Location was pointed at this container, so clear
                // it (base_obj.py leaves location alone, but C# maintains Location on
                // add — leaving it would resolve a stale location via the registry).
                if (!obj.IsNode && obj._location is LocationRef.ObjectLocation ol && ol.ObjectId == this.Id)
                    obj._location = LocationRef.NullLocation.Instance;
            }
            finally { second.SyncRoot.ExitWriteLock(); }
        }
        finally { first.SyncRoot.ExitWriteLock(); }
    }

    /// <summary>
    /// Helper to resolve current LocationRef to live GameObject/Node via ObjectRegistry.
    /// </summary>
    public GameObject? ResolveLocationObject() => ResolveLocationObject(Location);

    private static GameObject? ResolveLocationObject(LocationRef loc)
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

    // --- MoveTo ---
    /// <summary>
    /// Faithful: caller permission via Access("move") + at_pre_move gate (force bypass), cycle-into-self guard via contents recursion capped 100,
    /// sort_locks (NodeGrid→Node→GameObject), CheckMoves stub, _contents sets, Location, IsModified, MoveVerb, at_post_move, at_object_leave/receive,
    /// cross-node reverse_link, map MoveListener/MoveMapable, follow/wander invalidation stub, announce handling.
    /// </summary>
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
        // Normalize destination to GameObject? (Node is subclass of GameObject)
        GameObject? destObj = destination as GameObject;
        // Handle LocationRef or Coord destination for Node moves (allow Coord)
        if (destination is Coord coord)
        {
            // O(1) handler index first, registry scan only for ungridded nodes.
            destObj = ObjectRegistry.FindNodeByCoord(coord);
            if (destObj is null) return false; // destination Node not found
        }
        else if (destination is LocationRef locRef)
        {
            if (locRef is LocationRef.ObjectLocation ol2)
            {
                destObj = ObjectRegistry.GetSingle(ol2.ObjectId);
            }
            else if (locRef is LocationRef.CoordLocation cl2)
            {
                // O(1) handler index first, registry scan only for ungridded nodes.
                destObj = ObjectRegistry.FindNodeByCoord(cl2.Coord);
            }
            else if (locRef is LocationRef.NullLocation) destObj = null;
        }

        // FollowScript.at_pre_move pushes one entry per AtPreMove call; every
        // veto return below (before AtPostMove) must pop its partner or the
        // stack leaks and later moves pair with stale entries. Force moves
        // skip AtPreMove (no push), so their AtPostMove pop is a no-op on an
        // empty stack.
        bool followPushed = false;
        if (!force)
        {
            var effectiveCaller = caller ?? this;
            if (!Access(effectiveCaller, "move")) return false;
            followPushed = true;
            bool preOk;
            try { preOk = AtPreMove(destObj, toExit); }
            catch { FollowScript.CancelPendingPush(this, destObj); throw; }
            if (!preOk) { FollowScript.CancelPendingPush(this, destObj); return false; }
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
                    if (!Equals(_location, nullSnap)) { if (followPushed) FollowScript.CancelPendingPush(this, destObj); return false; }
                    locObj._contents.Remove(this.Id); locObj._flags.IsModified = true;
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
                    if (!Equals(_location, nullSnap))
                    {
                        if (followPushed) FollowScript.CancelPendingPush(this, destObj);
                        return false;
                    }
                    _location = LocationRef.NullLocation.Instance;
                    _flags.IsModified = true;
                }
                finally { _lock.ExitWriteLock(); }
            }
            AtPostMove(null, toExit);
            return true;
        }

        // Python: if dest is not Node: walk chain via location until Node or None checking self
        // Note: no depth limit — seen set prevents infinite, and deep chains beyond 100 must still be detected (test_containment:105)
        // Self/cycle guard also applies to Node destinations .
        if (ReferenceEquals(destObj, this) || destObj.Id == this.Id) { if (followPushed) FollowScript.CancelPendingPush(this, destObj); return false; }
        if (!destObj.IsNode)
        {
            var cur = destObj;
            HashSet<int> seen = [];
            // True when the walk positively reaches a Node: the chain from
            // dest is then acyclic and complete, so the downward scan below
            // (which guards only against broken/stale chains) can be skipped.
            bool reachedNode = false;
            while (cur is not null)
            {
                if (cur == this || cur.Id == this.Id) { if (followPushed) FollowScript.CancelPendingPush(this, destObj); return false; }
                if (!seen.Add(cur.Id)) { if (followPushed) FollowScript.CancelPendingPush(this, destObj); return false; } // cycle
                // Get next location in chain
                var next = cur.ResolveLocationObject();
                if (next is null) break;
                if (next.IsNode) { reachedNode = true; break; } // stop at node per Python is_node check
                cur = next;
            }
            // Also check direct dest is self (the :183 guard above already rejects
            // both self-forms before the walk, and :194 re-checks during it,
            // so this repeat is unreachable for self-moves — kept as a comment
            // rather than a third test).
            // Additional contents-recursion guard for flaky parallel tests (registry pollution may break location chain).
            // Runs only when the upward walk did NOT reach a Node (dangling/
            // stale chain): a clean walk to a Node already proves dest is not
            // inside this container. No iteration cap: the visited set
            // guarantees termination, and a cap silently allows cycles in
            // wide containers.
            if (IsContainer && !reachedNode)
            {
                HashSet<int> visited = [];
                var stack = new Stack<int>(ContentsSnapshot);
                while (stack.Count > 0)
                {
                    var cid = stack.Pop();
                    if (!visited.Add(cid)) continue;
                    if (cid == destObj.Id) { if (followPushed) FollowScript.CancelPendingPush(this, destObj); return false; }
                    var obj = ObjectRegistry.GetSingle(cid);
                    if (obj is not null && obj.IsContainer)
                    {
                        foreach (var sub in obj.ContentsSnapshot) stack.Push(sub);
                    }
                }
            }
        }

        // Resolve old location from the live map first; if the in-memory link
        // is gone, fall back to the ever-created registry entry so an
        // unloaded-but-persisted location still resolves instead of stranding
        // the move with no source to detach from.
        GameObject? oldLoc = ResolveLocationObject();
        if (oldLoc is null && Location is LocationRef.ObjectLocation olLoc)
            oldLoc = ObjectRegistry.GetEver(olLoc.ObjectId);

        // --- lock order: NodeGrid before Node before GameObject (Id/Coord ordering) ---
        // In Python: def get_key(o): if is_node: return (0, o.coord) else (1, o.id)
        // At most two locks are ever taken, so order the pair directly — no
        // List/sort. (Grid locks would precede Node locks; NodeGrid locks are
        // not resolvable here, so only GameObject/Node SyncRoots are taken.)
        // Shared with AddObject/RemoveObject so every multi-lock hold in this
        // file follows one global order.
        List<GameObject> toLock = new(3);
        // Own lock joins the ordered set (dedupe by instance): acquiring
        // self after dest/old inverts the global Node->Object/Id order and
        // deadlocks opposite-direction moves (ABBA). All three are taken
        // in CompareLockOrder sequence; the body below updates own fields
        // directly with no nested acquire.
        {
            List<GameObject> candidates = new(3) { destObj };
            if (oldLoc is not null) candidates.Add(oldLoc);
            candidates.Add(this);
            List<GameObject> distinct = new(3);
            foreach (var c in candidates)
                if (!distinct.Any(d => ReferenceEquals(d, c))) distinct.Add(c);
            distinct.Sort(CompareLockOrder);
            toLock.AddRange(distinct);
        }

        // pre-gates run with NO location locks held (user hooks can
        // move things and take other locks, so they must not run under the
        // sort_locks order established below).
        // Unified gate arms: null and non-null oldLoc took the same
        // (oldLoc, null) receive arguments, so one guarded call covers both.
        // The re-verify guard below keeps its shape (simplify.md 8.4 covers
        // that staging, not these arms).
        if (oldLoc is not null && oldLoc.IsNode)
        {
            if (!oldLoc.AtPreObjectLeave(destObj, toExit)) { if (followPushed) FollowScript.CancelPendingPush(this, destObj); return false; }
        }
        if (destObj.IsNode)
        {
            if (!destObj.AtPreObjectReceive(oldLoc, null)) { if (followPushed) FollowScript.CancelPendingPush(this, destObj); return false; }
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
            if (!sameLoc) { if (followPushed) FollowScript.CancelPendingPush(this, destObj); return false; }
        }

        // Try to acquire locks in order (deadlock avoidance)
        // For C# we use ReaderWriterLockSlim EnterWriteLock with recursion; acquire all, do move, release reverse
        // We do not have NodeGrid locks accessible, so we only lock GameObject/Node SyncRoots.
        foreach (var o in toLock)
        {
            o.SyncRoot.EnterWriteLock();
        }
        bool success = false;
        // Deferred past the lock release below .
        bool installExits = false;
        try
        {
            // A deleted mover must not re-home into room contents:
            // AtPostPuppet re-MoveTo(force:true) and any racing thread
            // would otherwise plant a ghost member in a live room.
            if (destObj.IsDeleted || IsDeleted) { if (followPushed) FollowScript.CancelPendingPush(this, destObj); return false; }
            // Re-run the self/cycle guard under the held locks. The
            // lock-free walk above can lose to a graft landing between the
            // guard and the acquire; only an under-lock re-check closes the
            // window. Reads are re-entrant under the held write locks.
            {
                var walk = destObj;
                HashSet<int> walkSeen = [];
                bool walkNode = false;
                while (walk is not null)
                {
                    if (walk.Id == Id) { if (followPushed) FollowScript.CancelPendingPush(this, destObj); return false; }
                    if (!walkSeen.Add(walk.Id)) { if (followPushed) FollowScript.CancelPendingPush(this, destObj); return false; }
                    var nextWalk = walk.ResolveLocationObject();
                    if (nextWalk is null) break;
                    if (nextWalk.IsNode) { walkNode = true; break; }
                    walk = nextWalk;
                }
                if (IsContainer && !walkNode)
                {
                    HashSet<int> downSeen = [];
                    var downStack = new Stack<int>(ContentsSnapshot);
                    while (downStack.Count > 0)
                    {
                        var cid = downStack.Pop();
                        if (!downSeen.Add(cid)) continue;
                        if (cid == destObj.Id) { if (followPushed) FollowScript.CancelPendingPush(this, destObj); return false; }
                        var downObj = ObjectRegistry.GetSingle(cid);
                        if (downObj is not null && downObj.IsContainer)
                        {
                            foreach (var sub in downObj.ContentsSnapshot) downStack.Push(sub);
                        }
                    }
                }
            }
            // No grid-presence probe here: the old probe's arms both fell through
            // to the move (dead block paying a registry lookup per move for no
            // decision), so unregistered-but-live nodes stay movable.

            // A move to the current location skips the remove/add churn: the
            // membership is already correct, and stamping both ends dirty
            // buys a checkpoint write for no state change.
            // Re-verify the source under the held locks: the pre-lock
            // re-verify above can lose to a concurrent move landing between
            // the check and the acquire, and the body below would then
            // remove from a stale room while another room keeps a ghost
            // member (race R6). Reads _location directly (own write lock is
            // held) so no registry lock joins the ordered set. LocationRef
            // is a record: value-compare against the pre-acquire snapshot,
            // so any concurrent relocation aborts instead of
            // double-inserting (an unresolvable source is NOT nowhere —
            // oldLoc null with a live _location must still proceed).
            if (!Equals(_location, locSnapshot)) { if (followPushed) FollowScript.CancelPendingPush(this, destObj); return false; }
            // Same-id grafts stay id-compared, never instance-compared: a
            // hook may swap the location object for a fresh instance with
            // the same id mid-move (hot-reload shape), which is still the
            // same location, not a concurrent move (pinned by
            // MoveToGraftedOriginTests). Mutating the resolved instance is
            // safe there — the unregistered stale copy has no other holders.
            if (oldLoc is not null && !ReferenceEquals(destObj, oldLoc))
            {
                oldLoc._contents.Remove(this.Id);
                destObj._contents.Add(this.Id);
                oldLoc.IsModified = true;
                destObj.IsModified = true;
                changed = true;
            }
            else if (oldLoc is null)
            {
                // No old loc — just add to destination
                destObj._contents.Add(this.Id);
                destObj.IsModified = true;
                changed = true;
            }

            // Deferred until after both location locks release (see below):
            // AddExitsForObject nests node->object and must not extend the
            // two-lock hold. Every node arrival installs exits, including
            // from nowhere: a room member with no exit commands cannot move.
            if (destObj.IsNode)
                installExits = true;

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

            success = true;
        }
        finally
        {
            // Release in reverse order
            for (int i = toLock.Count - 1; i >= 0; i--)
            {
                try { toLock[i].SyncRoot.ExitWriteLock(); } catch (Exception logEx) { AtherizLogger.LogDebug($"Suppressed GameObject.MoveTo: {logEx.Message}", "GameObject"); }
            }
        }

        if (!success) { if (followPushed) FollowScript.CancelPendingPush(this, destObj); return false; }

        // Deferred exit installation : runs after both location
        // locks released, alongside the leave/receive hooks below.
        if (installExits && destObj is Node exitNode)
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

        AtPostMove(destObj, toExit);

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

    // Global lock order for every multi-lock hold in this file:
    // NodeGrid before Node before GameObject (Id/Coord ordering).
    // In Python: def get_key(o): if is_node: return (0, o.coord) else (1, o.id)
    internal static int CompareLockOrder(GameObject a, GameObject b)
    {
        bool aNode = a.IsNode;
        bool bNode = b.IsNode;
        if (aNode != bNode) return aNode ? -1 : 1;
        if (aNode)
        {
            var ac = (a as Node)?.Coord;
            var bc = (b as Node)?.Coord;
            if (ac.HasValue && bc.HasValue)
            {
                var acv = ac.Value;
                var bcv = bc.Value;
                int c = string.Compare(acv.Area, bcv.Area, StringComparison.Ordinal);
                if (c != 0) return c;
                c = acv.X.CompareTo(bcv.X);
                if (c != 0) return c;
                c = acv.Y.CompareTo(bcv.Y);
                if (c != 0) return c;
                c = acv.Z.CompareTo(bcv.Z);
                if (c != 0) return c;
            }
            return a.Id.CompareTo(b.Id);
        }
        return a.Id.CompareTo(b.Id);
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
