namespace Atheriz.Core.Objects;

/// <summary>Moves colocated followers when their leader travels.</summary>
public sealed partial class FollowScript : Script
{
    public FollowScript() => IsTemporary = true;

    [After(HookNames.AtPostMove)]
    private void MoveFollowers(MoveDetails move)
    {
        if (move.Destination is not { } destination) return;
        if (Child is not { } child)
        {
            Delete();
            return;
        }
        var followers = child.FollowersSnapshot;
        if (followers.Count == 0)
        {
            Delete();
            return;
        }
        if (move.Forced || move.Origin is not { } origin || origin == destination) return;
        foreach (var id in followers)
        {
            var follower = ObjectRegistry.GetSingle(id);
            if (follower?.ResolveLocationObject() != origin) continue;
            if (!follower.MoveTo(destination, toExit: move.Exit))
                follower.Msg($"You can't follow {child.Name} there!");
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
