using Atheriz.Core.Commands.LoggedIn;
using Atheriz.Core.Persistence.Dto;

namespace Atheriz.Core.Objects;

// Partial for deletion lifecycle — split from GameObject.Puppet.cs per file-organization hygiene.
public partial class GameObject
{
    // Atomic delete claim. The IsDeleted probe below runs under a read lock and
    // the claiming write comes far too late, so two racing Deletes both walked,
    // both emitted delete ops, both tore down. The loser of this claim returns
    // null (already-gone) instead.
    private int _deleteClaimed;

// caller optional for Account parity
    public virtual (int Count, List<DeleteOperation> Operations)? Delete(GameObject? caller = null, bool recursive = false, int maxDepth = ContentUtils.DefaultMaxSearchDepth)
    {
        // A throwing AtDelete on the entry object is a veto (fail-closed),
        // matching the child-probe contract below: a buggy hook must not
        // escape mid-delete and strand partially processed children.
        if (caller is not null)
        {
            bool vetoed;
            try { vetoed = !AtDelete(caller); }
            catch (Exception logEx) { vetoed = true; AtherizLogger.LogWarning($"GameObject.Delete AtDelete threw (treated as vetoed): {logEx.Message}", "GameObject"); }
            if (vetoed) return null;
        }
        // quick check already deleted
        _lock.EnterReadLock();
        try { if (_flags.IsDeleted) return null; }
        finally { _lock.ExitReadLock(); }
        if (System.Threading.Interlocked.Exchange(ref _deleteClaimed, 1) != 0) return null;
        try { return DeleteCore(caller, recursive, maxDepth); }
        catch
        {
            // A failed delete must stay deletable: release the claim so a later
            // attempt can retry instead of meeting a claimed-but-live object.
            System.Threading.Interlocked.Exchange(ref _deleteClaimed, 0);
            throw;
        }
    }

    private (int Count, List<DeleteOperation> Operations)? DeleteCore(GameObject? caller, bool recursive, int maxDepth)
    {
        List<DeleteOperation> ops = [];
        List<GameObject> toDelete = [];
        int extraCount = 0;

        if (recursive)
        {
            HashSet<int> seen = [];
            var stack = new Stack<(GameObject obj, int depth)>();
            stack.Push((this, 0));
            List<GameObject> order = [];
            List<GameObject> truncated = [];
            // Companion set for the depth-capped list below: `truncated` is NOT
            // subsumed by `seen` (capped children are recorded without ever being
            // popped), so the membership test is load-bearing — only the linear
            // scan is replaced.
            HashSet<int> truncatedIds = [];
            while (stack.Count > 0)
            {
                var (obj, depth) = stack.Pop();
                if (!seen.Add(obj.Id)) continue;
                order.Add(obj);
                // snapshot contents safely
                List<int> contentIds;
                obj._lock.EnterReadLock();
                try { contentIds = new(obj._contents); }
                finally { obj._lock.ExitReadLock(); }
                foreach (var cid in contentIds)
                {
                    var content = ObjectRegistry.GetSingle(cid);
                    if (content is null) continue;
                    if (seen.Contains(content.Id)) continue;
                    if (truncatedIds.Contains(content.Id)) continue;
                    // Honor each child's delete veto: a vetoed subtree is skipped,
                    // not force-deleted. A throwing AtDelete is treated as a veto
                    // (fail-closed): a buggy hook must not force deletion.
                    // The throw is still logged loudly (pinned by
                    // ThrowingAtDeleteChild_IsLogged).
                    if (caller is not null)
                    {
                        bool vetoed = false;
                        // a throwing AtDelete must not vanish silently —
                        // log the failure and treat it as "vetoed".
                        try { vetoed = !content.AtDelete(caller); } catch (Exception logEx) { vetoed = true; AtherizLogger.LogWarning($"GameObject.Delete AtDelete threw (treated as vetoed): {logEx.Message}", "GameObject"); }
                        if (vetoed) continue;
                    }
                    if (depth + 1 >= maxDepth)
                    {
                        truncated.Add(content);
                        truncatedIds.Add(content.Id);
                        continue;
                    }
                    stack.Push((content, depth + 1));
                }
            }
            // reversed order for deletion (children first)
            order.Reverse();
            // Actually Python's order is collected then reversed: order is DFS pre-order, reversed gives children before parent.
            // Our order currently is pop order (which is DFS). Reversing gives leaves first? Let's mimic Python: it appends in visit order, then reversed iteration adds to to_delete.
            // We've added in pop order; reversing will give appropriate.
            foreach (var obj in order)
            {
                toDelete.Add(obj);
                bool isTemp;
                obj._lock.EnterReadLock();
                try { isTemp = obj._flags.IsTemporary; }
                finally { obj._lock.ExitReadLock(); }
                if (!isTemp)
                {
                    ops.Add(obj.GetDeleteOperation());
                    // Journal the row death: the checkpoint drain executes it
                    // (DeleteCommand discards the returned ops, and SaveObjects
                    // only upserts live members).
                    ObjectRegistry.NoteDeleted(obj.Id);
                }
            }
            // handle truncated survivors: if survivor location's id is in seen, detach
            foreach (var survivor in truncated)
            {
                if (seen.Contains(survivor.Id)) continue;
                // get survivor's location ref
                LocationRef locRef;
                survivor._lock.EnterReadLock();
                try { locRef = survivor._location; }
                finally { survivor._lock.ExitReadLock(); }
                int? locId = null;
                GameObject? locObj = null;
                if (locRef is LocationRef.ObjectLocation ol) { locId = ol.ObjectId; locObj = ObjectRegistry.Get(ol.ObjectId).FirstOrDefault(); }
                else if (locRef is LocationRef.CoordLocation) { /* node case - not needed for container chain test */ }
                else { continue; }
                if (locId.HasValue && seen.Contains(locId.Value))
                {
                    try { locObj?.RemoveContent(survivor.Id); } catch (Exception logEx) { AtherizLogger.LogDebug($"Suppressed GameObject.Delete: {logEx.Message}", "GameObject"); }
                    try
                    {
                        survivor._lock.EnterWriteLock();
                        try { survivor._location = LocationRef.NullLocation.Instance; survivor._flags.IsModified = true; }
                        finally { survivor._lock.ExitWriteLock(); }
                    }
                    catch { try { survivor.Location = LocationRef.NullLocation.Instance; } catch (Exception logEx) { AtherizLogger.LogDebug($"Suppressed GameObject.Delete: {logEx.Message}", "GameObject"); } }
                }
            }
            // actually need to ensure toDelete contains order reversed already; truncated survivors stay alive
            // Now physically delete each in toDelete
            foreach (var obj in toDelete)
            {
                // mimic _delete_object minimal: remove from location, clear followers/channels, mark deleted, remove registry
                // detach from location if any
                try
                {
                    var loc = obj.ResolveLocationObject();
                    if (loc is not null)
                    {
                        try { loc.RemoveContent(obj.Id); } catch (Exception logEx) { AtherizLogger.LogDebug($"Suppressed GameObject.Delete: {logEx.Message}", "GameObject"); }
                    }
                } catch (Exception logEx) { AtherizLogger.LogDebug($"Suppressed GameObject.Delete: {logEx.Message}", "GameObject"); }
                // Only the thread that flips the flag tears down. A sibling delete
                // (overlapping roots) that arrives late skips the physical section
                // instead of double-closing sessions / removing tickers.
                bool mine = false;
                try
                {
                    obj._lock.EnterWriteLock();
                    try
                    {
                        if (!obj._flags.IsDeleted)
                        {
                            obj._flags.IsDeleted = true;
                            obj._flags.IsModified = true;
                            mine = true;
                        }
                        // clear location
                        // keep location as Null for survivors? For deleted ones, set to null as well but they are deleted anyway
                        // Don't override truncated handling for toDelete objects
                    }
                    finally { obj._lock.ExitWriteLock(); }
                } catch (Exception logEx) { AtherizLogger.LogDebug($"Suppressed GameObject.Delete: {logEx.Message}", "GameObject"); }
                if (mine)
                {
                    ObjectRegistry.RemoveObject(obj);
                    TeardownDeleted(obj);
                    // Straggler sweep: contents that landed after this object's walk
                    // snapshot but before its deleted flip above. The AddObject
                    // refusal makes this post-flip snapshot complete — nothing can
                    // land after the flip — so everything still located here is
                    // deleted now instead of escaping with a dangling location at
                    // a deleted parent.
                    List<int> fresh;
                    obj._lock.EnterReadLock();
                    try { fresh = new(obj._contents); }
                    finally { obj._lock.ExitReadLock(); }
                    foreach (var cid in fresh)
                    {
                        if (!seen.Add(cid)) continue;
                        var straggler = ObjectRegistry.Get(cid).FirstOrDefault();
                        if (straggler is null) continue;
                        bool stillHere = false;
                        straggler._lock.EnterReadLock();
                        try { stillHere = straggler._location is LocationRef.ObjectLocation ol && ol.ObjectId == obj.Id; }
                        finally { straggler._lock.ExitReadLock(); }
                        if (!stillHere) continue;
                        // Same veto contract as the walk above: a throwing
                        // AtDelete is a veto (fail-closed), never a propagation.
                        // A vetoed straggler survives in place — the walk's
                        // decision stands even at a deleted parent.
                        (int Count, List<DeleteOperation> Operations)? r = null;
                        try { r = straggler.Delete(caller, true, maxDepth); }
                        catch (Exception logEx)
                        {
                            AtherizLogger.LogWarning($"GameObject.Delete AtDelete threw (treated as vetoed): {logEx.Message}", "GameObject");
                            continue;
                        }
                        if (r is not null) { ops.AddRange(r.Value.Operations); extraCount += r.Value.Count; }
                        else if (straggler._flags.IsDeleted) continue;
                        else
                        {
                            // Live, still here, untaken: veto or sibling race.
                            // Probe once (like the walk) to honor a veto with
                            // survival; only a passing probe falls through to
                            // the detach a racy sibling left behind.
                            bool vetoed = false;
                            try { vetoed = caller is not null && !straggler.AtDelete(caller); }
                            catch (Exception logEx) { vetoed = true; AtherizLogger.LogWarning($"GameObject.Delete AtDelete threw (treated as vetoed): {logEx.Message}", "GameObject"); }
                            if (vetoed) continue;
                            try { obj.RemoveContent(straggler.Id); } catch (Exception logEx) { AtherizLogger.LogDebug($"Suppressed GameObject.Delete: {logEx.Message}", "GameObject"); }
                            try
                            {
                                straggler._lock.EnterWriteLock();
                                try { straggler._location = LocationRef.NullLocation.Instance; straggler._flags.IsModified = true; }
                                finally { straggler._lock.ExitWriteLock(); }
                            }
                            catch (Exception logEx) { AtherizLogger.LogDebug($"Suppressed GameObject.Delete: {logEx.Message}", "GameObject"); }
                        }
                    }
                }
            }
            // ops already collected; return
            return (toDelete.Count + extraCount, ops);
        }
        else
        {
            // non-recursive: move contents to self's location (Python _move_contents)
            GameObject? loc = null;
            try { loc = this.ResolveLocationObject(); } catch (Exception logEx) { AtherizLogger.LogDebug($"Suppressed GameObject.Delete: {logEx.Message}", "GameObject"); }
            List<int> contentIds;
            _lock.EnterReadLock();
            try { contentIds = new(_contents); }
            finally { _lock.ExitReadLock(); }
            var contentObjs = contentIds.Select(id => ObjectRegistry.Get(id).FirstOrDefault()).OfType<GameObject>().ToList();
            int deletedKids = 0;
            HashSet<int> processed = [];
            // Factored as a local so the post-flip straggler pass below shares
            // the exact move-or-delete path.
            void MoveOrDelete(GameObject content)
            {
                // Delete-veto probe BEFORE containment is touched: the
                // recursive walk treats a throwing AtDelete as a veto
                // (fail-closed), and this path must honor the same contract.
                // Probing only inside content.Delete below lets the answer
                // escape after the child is already detached to NullLocation,
                // stranding it at nowhere with the parent delete aborted.
                if (caller is not null)
                {
                    bool vetoed = false;
                    try { vetoed = !content.AtDelete(caller); }
                    catch (Exception logEx) { vetoed = true; AtherizLogger.LogWarning($"GameObject.Delete AtDelete threw (treated as vetoed): {logEx.Message}", "GameObject"); }
                    if (vetoed)
                    {
                        // A vetoed child survives (walk semantics): detach it
                        // to nowhere without deleting.
                        try { this.RemoveContent(content.Id); } catch (Exception logEx) { AtherizLogger.LogDebug($"Suppressed GameObject.Delete: {logEx.Message}", "GameObject"); }
                        try
                        {
                            content._lock.EnterWriteLock();
                            try { content._location = LocationRef.NullLocation.Instance; content._flags.IsModified = true; }
                            finally { content._lock.ExitWriteLock(); }
                        } catch (Exception logEx) { AtherizLogger.LogDebug($"Suppressed GameObject.Delete: {logEx.Message}", "GameObject"); }
                        return;
                    }
                }
                bool moved = false;
                try { moved = content.MoveTo(loc, force: false, announce: false); } catch { moved = false; }
                if (!moved)
                {
                    // if still located at this, detach
                    bool stillAtThis = false;
                    content._lock.EnterReadLock();
                    try
                    {
                        if (content._location is LocationRef.ObjectLocation ol2 && ol2.ObjectId == this.Id) stillAtThis = true;
                    }
                    finally { content._lock.ExitReadLock(); }
                    if (stillAtThis)
                    {
                        try { this.RemoveContent(content.Id); } catch (Exception logEx) { AtherizLogger.LogDebug($"Suppressed GameObject.Delete: {logEx.Message}", "GameObject"); }
                        try
                        {
                            content._lock.EnterWriteLock();
                            try { content._location = LocationRef.NullLocation.Instance; content._flags.IsModified = true; }
                            finally { content._lock.ExitWriteLock(); }
                        } catch (Exception logEx) { AtherizLogger.LogDebug($"Suppressed GameObject.Delete: {logEx.Message}", "GameObject"); }
                    }
                    // then collect recursively (delete content and its children).
                    // Guarded: the pre-detach probe above already passed, but a
                    // non-idempotent hook can throw on the second call inside
                    // Delete (now a veto returning null). An escape here must
                    // not abort the sibling loop with the parent half-processed.
                    (int Count, List<DeleteOperation> Operations)? r = null;
                    try { r = content.Delete(caller, true, maxDepth); }
                    catch (Exception logEx) { AtherizLogger.LogWarning($"GameObject.Delete re-delete threw (treated as vetoed): {logEx.Message}", "GameObject"); }
                    if (r is not null) { ops.AddRange(r.Value.Operations); deletedKids += r.Value.Count; }
                }
                else
                {
                    // moved successfully, ensure removed from this._contents (MoveTo already handled via destination add, but old loc removal already done)
                    // No delete
                }
            }
            foreach (var content in contentObjs)
            {
                processed.Add(content.Id);
                MoveOrDelete(content);
            }
            // now delete self
            _lock.EnterWriteLock();
            try
            {
                if (_flags.IsDeleted) return null;
                _flags.IsDeleted = true;
                _flags.IsModified = true;
            }
            finally { _lock.ExitWriteLock(); }
            // Straggler pass: the AddObject refusal makes this post-flip snapshot
            // complete — anything here landed before the flip but after the
            // pre-move snapshot, so it is moved or deleted now instead of
            // escaping with a dangling location.
            List<int> freshIds;
            _lock.EnterReadLock();
            try { freshIds = new(_contents); }
            finally { _lock.ExitReadLock(); }
            foreach (var fid in freshIds)
            {
                if (!processed.Add(fid)) continue;
                var late = ObjectRegistry.Get(fid).FirstOrDefault();
                if (late is null) continue;
                // Only handle what is still here: a straggler that already moved
                // away on its own must not be yanked back.
                bool stillHere = false;
                late._lock.EnterReadLock();
                try { stillHere = late._location is LocationRef.ObjectLocation ol3 && ol3.ObjectId == this.Id; }
                finally { late._lock.ExitReadLock(); }
                if (!stillHere) continue;
                MoveOrDelete(late);
            }
            // detach from location
            try
            {
                var loc2 = this.ResolveLocationObject();
                if (loc2 is not null) loc2.RemoveContent(this.Id);
            } catch (Exception logEx) { AtherizLogger.LogDebug($"Suppressed GameObject.Delete: {logEx.Message}", "GameObject"); }
            if (!this.IsTemporary)
            {
                ops.Add(this.GetDeleteOperation());
                // Journal the row death (see the recursive path above).
                ObjectRegistry.NoteDeleted(this.Id);
            }
            // include self in count
            ObjectRegistry.RemoveObject(this);
            TeardownDeleted(this);
            // toDelete includes self plus any recursively deleted via Move failure path already added to ops
            // count is 1 plus the recursively deleted children above.
            // single RemoveObject — a second call here could delete
            // a live re-add of this Id.)
            return (1 + deletedKids, ops);
        }
    }

    // follows, channel memberships, sessions, or tick slots. Shared by the
    // recursive walk above and the non-recursive self-delete tail, plus
    // Node.Delete's self teardown .
    internal static void TeardownDeleted(GameObject obj)
    {
        try
        {
            var leaderId = obj.Following;
            if (leaderId.HasValue)
            {
                try { obj.Following = null; } catch (Exception logEx) { AtherizLogger.LogDebug($"Suppressed GameObject.TeardownDeleted: {logEx.Message}", "GameObject"); }
                try
                {
                    var leader = ObjectRegistry.Get(leaderId.Value).FirstOrDefault();
                    try { leader?.RemoveFollower(obj.Id); } catch (Exception logEx) { AtherizLogger.LogDebug($"Suppressed GameObject.TeardownDeleted: {logEx.Message}", "GameObject"); }
                }
                catch (Exception logEx) { AtherizLogger.LogDebug($"Suppressed GameObject.TeardownDeleted: {logEx.Message}", "GameObject"); }
            }
        }
        catch (Exception logEx) { AtherizLogger.LogDebug($"Suppressed GameObject.TeardownDeleted: {logEx.Message}", "GameObject"); }
        try
        {
            foreach (var fid in obj.FollowersSnapshot)
            {
                try
                {
                    var follower = ObjectRegistry.Get(fid).FirstOrDefault();
                    if (follower is not null && follower.Following == obj.Id)
                        try { follower.Following = null; } catch (Exception logEx) { AtherizLogger.LogDebug($"Suppressed GameObject.TeardownDeleted: {logEx.Message}", "GameObject"); }
                }
                catch (Exception logEx) { AtherizLogger.LogDebug($"Suppressed GameObject.TeardownDeleted: {logEx.Message}", "GameObject"); }
            }
        }
        catch (Exception logEx) { AtherizLogger.LogDebug($"Suppressed GameObject.TeardownDeleted: {logEx.Message}", "GameObject"); }
        try
        {
            foreach (var chId in obj.ChannelsSnapshot)
            {
                try
                {
                    var ch = ObjectRegistry.Get(chId).FirstOrDefault();
                    if (ch is not null) try { ch.RemoveListener(obj); } catch (Exception logEx) { AtherizLogger.LogDebug($"Suppressed GameObject.TeardownDeleted: {logEx.Message}", "GameObject"); }
                }
                catch (Exception logEx) { AtherizLogger.LogDebug($"Suppressed GameObject.TeardownDeleted: {logEx.Message}", "GameObject"); }
                try { obj.UnsubscribeById(chId); } catch (Exception logEx) { AtherizLogger.LogDebug($"Suppressed GameObject.TeardownDeleted: {logEx.Message}", "GameObject"); }
            }
        }
        catch (Exception logEx) { AtherizLogger.LogDebug($"Suppressed GameObject.TeardownDeleted: {logEx.Message}", "GameObject"); }
        try
        {
            // Map presence is tracked outside the registry (MapHandler keeps
            // separate listener/mapable dicts), so the registry delete above
            // does not clear it: a deleted id would stay rendered. Sweep every
            // live map; a missing handler or map simply skips.
            var mh = Globals.GlobalServices.TryGetMapHandler();
            if (mh is not null)
            {
                List<Globals.MapInfo> infos;
                try { infos = new List<Globals.MapInfo>(mh.Snapshot().Values); }
                catch (Exception logEx) { AtherizLogger.LogDebug($"Suppressed GameObject.TeardownDeleted: {logEx.Message}", "GameObject"); infos = []; }
                foreach (var mi in infos)
                {
                    try { mi.RemoveListener(obj); } catch (Exception logEx) { AtherizLogger.LogDebug($"Suppressed GameObject.TeardownDeleted: {logEx.Message}", "GameObject"); }
                    try { mi.RemoveMapable(obj); } catch (Exception logEx) { AtherizLogger.LogDebug($"Suppressed GameObject.TeardownDeleted: {logEx.Message}", "GameObject"); }
                }
            }
        }
        catch (Exception logEx) { AtherizLogger.LogDebug($"Suppressed GameObject.TeardownDeleted: {logEx.Message}", "GameObject"); }
        try
        {
            // Captured before AtDisconnect: the hook nulls obj.Session, so
            // the puppet unwind below must use this handle, not re-read it.
            var sess = obj.Session;
            if (sess is not null)
            {
                try { obj.AtDisconnect(); } catch (Exception logEx) { AtherizLogger.LogDebug($"Suppressed GameObject.TeardownDeleted: {logEx.Message}", "GameObject"); }
                try { sess.Connection?.Close(); } catch (Exception logEx) { AtherizLogger.LogDebug($"Suppressed GameObject.TeardownDeleted: {logEx.Message}", "GameObject"); }
                // A deleted id must not linger in the puppet stack or as the
                // session's live puppet — Unpuppet would otherwise pop it and
                // rewire the session onto a deleted object.
                try { lock (sess.Lock) { sess.RemovePuppetEntriesFor(obj); } } catch (Exception logEx) { AtherizLogger.LogDebug($"Suppressed GameObject.TeardownDeleted: {logEx.Message}", "GameObject"); }
                try { lock (sess.Lock) { if (ReferenceEquals(sess.Puppet, obj)) sess.Puppet = null; if (ReferenceEquals(sess.LastPuppet, obj)) sess.LastPuppet = null; } } catch (Exception logEx) { AtherizLogger.LogDebug($"Suppressed GameObject.TeardownDeleted: {logEx.Message}", "GameObject"); }
                // A deleted PC must free its account character slot, or the
                // cap keeps rejecting new characters for a PC that is gone.
                // RemoveCharacter is a no-op when the id is not listed, so
                // non-character deletions pass through unchanged.
                try { sess.Account?.RemoveCharacter(obj); } catch (Exception logEx) { AtherizLogger.LogDebug($"Suppressed GameObject.TeardownDeleted: {logEx.Message}", "GameObject"); }
            }
            // Offline fallback: a PC deleted while unpuppeted (Session null)
            // or whose session carries no account never entered the block
            // above, leaking its slot against the cap. Scan for the owning
            // account and free it. FilterBy snapshots under AllLock and runs
            // the predicate outside it, so no registry/object nesting.
            try
            {
                if (sess?.Account is null && obj.IsPc)
                {
                    List<Account> owners;
                    try { owners = ObjectRegistry.FilterBy(o => o is Account a && a.Characters.Contains(obj.Id)).OfType<Account>().ToList(); }
                    catch { owners = []; }
                    foreach (var owner in owners)
                        try { owner.RemoveCharacter(obj); } catch (Exception logEx) { AtherizLogger.LogDebug($"Suppressed GameObject.TeardownDeleted: {logEx.Message}", "GameObject"); }
                }
            }
            catch (Exception logEx) { AtherizLogger.LogDebug($"Suppressed GameObject.TeardownDeleted: {logEx.Message}", "GameObject"); }
        }
        catch (Exception logEx) { AtherizLogger.LogDebug($"Suppressed GameObject.TeardownDeleted: {logEx.Message}", "GameObject"); }
        try { Globals.GlobalServices.TryGetTicker()?.RemoveCoro(obj.AtTick, obj.TickSeconds); } catch (Exception logEx) { AtherizLogger.LogDebug($"Suppressed GameObject.TeardownDeleted: {logEx.Message}", "GameObject"); }
        // leave no dangling residue — a deleted id must not stay
        // readable via PeekMessages/scans or keep installed hooks alive.
        try { obj.Write(() => { obj._msgLog.Clear(); obj._hookRegistry.Clear(); }); } catch (Exception logEx) { AtherizLogger.LogDebug($"Suppressed GameObject.TeardownDeleted: {logEx.Message}", "GameObject"); }
    }
}
