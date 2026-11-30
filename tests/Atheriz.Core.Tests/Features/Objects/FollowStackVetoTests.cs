using Atheriz.Core.Globals;
using Atheriz.Core.Objects;
using Atheriz.Core.Persistence.Dto;

namespace Atheriz.Core.Tests.Features.Objects;

// The follow pre-move push / post-move pop pairing must stay balanced across
// vetoed and forced moves, so later moves pair correctly.
[Collection("Ported")]
public class FollowStackVetoTests
{
    private static GameObject MakePc(string name, Node at)
    {
        var o = GameObject.Create(name, isPc: true);
        ObjectRegistry.AddObject(o);
        o.IsConnected = true;
        o.Location = new LocationRef.CoordLocation(at.Coord);
        at.AddObject(o);
        o.ClearMessages();
        return o;
    }

    private static FollowScript InstallFollowScript(GameObject follower, GameObject leader)
    {
        follower.Following = leader.Id;
        leader.AddFollower(follower.Id);
        if (!leader.GetScriptsByType("FollowScript").Any())
        {
            var s = new FollowScript
            {
                Id = IdGenerator.GetUniqueId(),
                Name = $"FollowScript_for_{follower.Id}",
                IsModified = true,
            };
            ObjectRegistry.AddObject(s);
            leader.AddScript(s);
        }
        return (FollowScript)leader.GetScriptsByType("FollowScript").First();
    }

    [Fact]
    public void VetoedMove_DoesNotLeakFollowStack()
    {
        // A vetoed move pushed a pre-move entry with no post-move pop; the
        // pairing must be cancelled so later moves pair correctly.
        using var env = GlobalTestEnv.Enter();
        var n1 = new Node(new Coord("FollowVeto", 0, 0, 0));
        ObjectRegistry.AddObject(n1);
        var leader = MakePc("Leader", n1);
        var follower = MakePc("Follower", n1);
        var script = InstallFollowScript(follower, leader);

        Assert.False(leader.MoveTo(leader));
        Assert.Null(script.OldLoc);
    }

    [Fact]
    public void ForceMove_DoesNotConsumeFollowStack()
    {
        // A force move skips pre-move (no push), so its post-move must leave
        // an empty stack alone instead of eating a partner entry.
        using var env = GlobalTestEnv.Enter();
        var n1 = new Node(new Coord("FollowForce", 0, 0, 0));
        var n2 = new Node(new Coord("FollowForce", 0, 1, 0));
        ObjectRegistry.AddObject(n1);
        ObjectRegistry.AddObject(n2);
        var leader = MakePc("Leader", n1);
        var follower = MakePc("Follower", n1);
        var script = InstallFollowScript(follower, leader);

        Assert.True(leader.MoveTo(n2, force: true));
        Assert.Null(script.OldLoc);
        Assert.Equal(leader.Id, follower.Following);
    }

    [Fact]
    public void MoveTo_ThrowingReceiveGate_DiscardsPendingFollow()
    {
        using var env = GlobalTestEnv.Enter();
        var source = new Node(new Coord("FollowThrow", 0, 0, 0));
        var dest = new Node(new Coord("FollowThrow", 1, 0, 0));
        ObjectRegistry.AddObject(source);
        ObjectRegistry.AddObject(dest);
        var leader = MakePc("Leader", source);
        var follower = MakePc("Follower", source);
        var script = InstallFollowScript(follower, leader);
        var failure = new InvalidOperationException("receive gate");
        dest.InstallHook(HookName.AtPreObjectReceive, HookBinding.Replace("at_pre_object_receive",
            (Func<GameObject?, string?, bool>)((_, _) => throw failure)));

        Assert.Same(failure, Assert.Throws<InvalidOperationException>(() => leader.MoveTo(dest)));
        Assert.Same(source, leader.ResolveLocationObject());
        Assert.Same(source, follower.ResolveLocationObject());
        Assert.Null(script.OldLoc);
    }

    [Fact]
    public void MoveTo_ForcedNestedMoveToSameRoom_DoesNotTakeOuterFollow()
    {
        using var env = GlobalTestEnv.Enter();
        var source = new Node(new Coord("FollowNested", 0, 0, 0));
        var dest = new Node(new Coord("FollowNested", 1, 0, 0));
        ObjectRegistry.AddObject(source);
        ObjectRegistry.AddObject(dest);
        var leader = MakePc("Leader", source);
        var follower = MakePc("Follower", source);
        var script = InstallFollowScript(follower, leader);
        leader.InstallHook(HookName.AtPreMove, HookBinding.Before("at_pre_move",
            (Action<GameObject?, string?>)((_, _) =>
            {
                Assert.True(leader.MoveTo(dest, force: true));
                Assert.Same(source, follower.ResolveLocationObject());
                Assert.Same(source, script.OldLoc);
            })));

        Assert.True(leader.MoveTo(dest));
        Assert.Same(dest, leader.ResolveLocationObject());
        Assert.Same(dest, follower.ResolveLocationObject());
        Assert.Null(script.OldLoc);
    }

    private sealed class ThrowingPostMove(bool runBase) : GameObject
    {
        public InvalidOperationException Failure { get; } = new("post-move failed");
        public override void AtPostMove(GameObject? destination, string? toExit = null)
        {
            if (runBase) base.AtPostMove(destination, toExit);
            throw Failure;
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void MoveTo_ThrowingPostMove_PreservesRelocationAndClearsPendingFollow(bool runBase)
    {
        using var env = GlobalTestEnv.Enter();
        var source = new Node(new Coord("FollowPost", 0, 0, 0));
        var dest = new Node(new Coord("FollowPost", 1, 0, 0));
        ObjectRegistry.AddObject(source);
        ObjectRegistry.AddObject(dest);
        var leader = new ThrowingPostMove(runBase) { Name = "Leader", Location = LocationRef.FromCoord(source.Coord) };
        ObjectRegistry.AddObject(leader);
        source.AddObject(leader);
        var follower = MakePc("Follower", source);
        var script = InstallFollowScript(follower, leader);

        Assert.Same(leader.Failure, Assert.Throws<InvalidOperationException>(() => leader.MoveTo(dest)));
        Assert.Same(dest, leader.ResolveLocationObject());
        Assert.Same(runBase ? dest : source, follower.ResolveLocationObject());
        Assert.Null(script.OldLoc);
    }

    private sealed class VetoingLeader(ManualResetEventSlim pushed, ManualResetEventSlim release) : GameObject
    {
        public override bool AtPreMove(GameObject? destination, string? toExit = null)
        {
            if (toExit == "veto") return false;
            bool allowed = base.AtPreMove(destination, toExit);
            pushed.Set();
            Assert.True(release.Wait(TimeSpan.FromSeconds(8)));
            return allowed;
        }
    }

    [Fact]
    public async Task MoveTo_ConcurrentVetoBeforePush_LeavesPendingFollowForSuccessfulMove()
    {
        using var env = GlobalTestEnv.Enter();
        using var pushed = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var source = new Node(new Coord("FollowConcurrent", 0, 0, 0));
        var dest = new Node(new Coord("FollowConcurrent", 1, 0, 0));
        ObjectRegistry.AddObject(source);
        ObjectRegistry.AddObject(dest);
        var leader = new VetoingLeader(pushed, release) { Name = "Leader", Location = LocationRef.FromCoord(source.Coord) };
        ObjectRegistry.AddObject(leader);
        source.AddObject(leader);
        var follower = MakePc("Follower", source);
        var script = InstallFollowScript(follower, leader);

        var moving = Task.Run(() => leader.MoveTo(dest, announce: false));
        try
        {
            Assert.True(pushed.Wait(TimeSpan.FromSeconds(5)));
            Assert.False(leader.MoveTo(dest, announce: false, toExit: "veto"));
            Assert.Same(source, script.OldLoc);
        }
        finally
        {
            release.Set();
            await moving.WaitAsync(TimeSpan.FromSeconds(8));
        }

        Assert.Same(dest, leader.ResolveLocationObject());
        Assert.Same(dest, follower.ResolveLocationObject());
        Assert.Null(script.OldLoc);
    }
}
