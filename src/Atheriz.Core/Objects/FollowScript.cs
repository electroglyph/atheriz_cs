
namespace Atheriz.Core.Objects;

/// <summary>
/// </summary>
public sealed partial class FollowScript : Script
{
    private readonly Lock _movesLock = new();
    private readonly List<(MoveFrame? Frame, int? DestId, GameObject? OldLoc)> _pendingMoves = [];

    [ThreadStatic]
    private static MoveFrame? _currentMove;

    // A synchronous move owns the frame through pre/post dispatch and any
    // early return. Nested moves restore their enclosing frame on disposal.
    private sealed class MoveFrame(GameObject mover, GameObject? destination, MoveFrame? previous) : IDisposable
    {
        private List<FollowScript>? _scripts;

        public bool Matches(GameObject? candidate, GameObject? target)
            => ReferenceEquals(mover, candidate) && ReferenceEquals(destination, target);

        public void AddScript(FollowScript script) => (_scripts ??= []).Add(script);

        public void Dispose()
        {
            try
            {
                if (_scripts is not null)
                    foreach (var script in _scripts) script.RemovePendingMoves(this);
            }
            finally { _currentMove = previous; }
        }
    }

    internal static IDisposable BeginMove(GameObject mover, GameObject? destination)
        => _currentMove = new MoveFrame(mover, destination, _currentMove);

    private static MoveFrame? FindMoveFrame(GameObject? mover, GameObject? destination)
        => _currentMove is { } frame && frame.Matches(mover, destination) ? frame : null;

    public FollowScript()
    {
        IsTemporary = true;
    }

    public GameObject? OldLoc
    {
        get { lock (_movesLock) return _pendingMoves.Count == 0 ? null : _pendingMoves[^1].OldLoc; }
    }

    internal void CancelPush(int? destId) => TakePendingMove(null, destId);

    private void RemovePendingMoves(MoveFrame frame)
    {
        lock (_movesLock)
        {
            for (int i = _pendingMoves.Count - 1; i >= 0; i--)
                if (ReferenceEquals(_pendingMoves[i].Frame, frame)) _pendingMoves.RemoveAt(i);
        }
    }

    internal static void CancelPendingPush(GameObject owner, GameObject? dest)
    {
        try
        {
            foreach (var s in owner.GetScriptsByType("FollowScript"))
            {
                try { if (s is FollowScript fs) fs.CancelPush(dest?.Id); } catch (Exception logEx) { AtherizLogger.LogDebug($"Suppressed FollowScript.CancelPendingPush: {logEx.Message}", "FollowScript"); }
            }
        }
        catch (Exception logEx) { AtherizLogger.LogDebug($"Suppressed FollowScript.CancelPendingPush: {logEx.Message}", "FollowScript"); }
    }

    private GameObject? TakePendingMove(MoveFrame? frame, int? destId)
    {
        lock (_movesLock)
        {
            for (int i = _pendingMoves.Count - 1; i >= 0; i--)
            {
                var entry = _pendingMoves[i];
                if (!ReferenceEquals(entry.Frame, frame) || entry.DestId != destId) continue;
                _pendingMoves.RemoveAt(i);
                return entry.OldLoc;
            }
        }
        return null;
    }

    [Before]
    public void at_pre_move(GameObject? destination, string? toExit = null)
    {
        var child = Child;
        var frame = FindMoveFrame(child, destination);
        GameObject? loc;
        try { loc = child?.ResolveLocationObject(); }
        catch { loc = null; }
        frame?.AddScript(this);
        lock (_movesLock) _pendingMoves.Add((frame, destination?.Id, loc));
    }

    [After]
    public void at_post_move(GameObject? destination, string? toExit = null)
    {
        var oldLoc = TakePendingMove(FindMoveFrame(Child, destination), destination?.Id);
        if (destination is null) return;
        var child = Child;
        if (child is null) { Delete(); return; }
        if (child.FollowersSnapshot.Count == 0) { Delete(); return; }
        if (oldLoc is null) return;
        // FollowersSnapshot is already a fresh snapshot collection, so iterate
        // it directly instead of copying it again with ToList().
        foreach (var id in child.FollowersSnapshot)
        {
            // Single lookup with no list alloc: a missing id is a gone
            // follower, skipped exactly like the old empty-list branch.
            var follower = ObjectRegistry.GetSingle(id);
            if (follower is null) continue;
            if (follower.ResolveLocationObject() != oldLoc) continue;
            bool success = follower.MoveTo(destination, toExit: toExit);
            if (!success)
            {
                follower.Msg($"You can't follow {child.Name} there!");
            }
        }
    }

    // Convenience overload (not an override — the base Delete takes
    // (caller, recursive) and returns ops). Direct teardown for a drained
    // script: unregisters and unwires hooks without the veto round-trip.
    public bool Delete()
    {
        IsDeleted = true;
        ObjectRegistry.RemoveObject(this);
        var child = Child;
        if (child is not null)
        {
            RemoveHooks(child);
        }
        return true;
    }
}
