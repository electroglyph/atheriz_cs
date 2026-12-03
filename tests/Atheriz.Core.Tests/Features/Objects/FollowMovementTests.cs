using Atheriz.Core.Globals;
using Atheriz.Core.Objects;
using Atheriz.Core.Persistence.Dto;

namespace Atheriz.Core.Tests.Features.Objects;

[Collection("Ported")]
public class FollowMovementTests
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

    private static void InstallFollowScript(GameObject follower, GameObject leader)
    {
        follower.Following = leader.Id;
        leader.AddFollower(follower.Id);
        var script = new FollowScript();
        ObjectRegistry.AddObject(script);
        leader.AddScript(script);
    }

    [Fact]
    public void VetoedMoveLeavesFollowerAtOrigin()
    {
        using var env = GlobalTestEnv.Enter();
        var n1 = new Node(new Coord("FollowVeto", 0, 0, 0));
        ObjectRegistry.AddObject(n1);
        var leader = MakePc("Leader", n1);
        var follower = MakePc("Follower", n1);
        InstallFollowScript(follower, leader);

        Assert.False(leader.MoveTo(leader));
        Assert.Same(n1, follower.ResolveLocationObject());
    }

    [Fact]
    public void ForcedMoveLeavesFollowerAtOrigin()
    {
        using var env = GlobalTestEnv.Enter();
        var n1 = new Node(new Coord("FollowForce", 0, 0, 0));
        var n2 = new Node(new Coord("FollowForce", 0, 1, 0));
        ObjectRegistry.AddObject(n1);
        ObjectRegistry.AddObject(n2);
        var leader = MakePc("Leader", n1);
        var follower = MakePc("Follower", n1);
        InstallFollowScript(follower, leader);

        Assert.True(leader.MoveTo(n2, force: true));
        Assert.Same(n1, follower.ResolveLocationObject());
        Assert.Equal(leader.Id, follower.Following);
    }

    [Fact]
    public void ThrowingReceiveGateLeavesLeaderAndFollowerAtOrigin()
    {
        using var env = GlobalTestEnv.Enter();
        var source = new Node(new Coord("FollowThrow", 0, 0, 0));
        var dest = new Node(new Coord("FollowThrow", 1, 0, 0));
        ObjectRegistry.AddObject(source);
        ObjectRegistry.AddObject(dest);
        var leader = MakePc("Leader", source);
        var follower = MakePc("Follower", source);
        InstallFollowScript(follower, leader);
        var failure = new InvalidOperationException("receive gate");
        dest.InstallHook(HookName.AtPreObjectReceive, HookBinding.Replace("at_pre_object_receive",
            (Func<GameObject?, string?, bool>)((_, _) => throw failure)));

        Assert.Same(failure, Assert.Throws<InvalidOperationException>(() => leader.MoveTo(dest)));
        Assert.Same(source, leader.ResolveLocationObject());
        Assert.Same(source, follower.ResolveLocationObject());
    }

    [Fact]
    public void NestedForcedMoveDoesNotCollectFollowersOnSameRoomMove()
    {
        using var env = GlobalTestEnv.Enter();
        var source = new Node(new Coord("FollowNested", 0, 0, 0));
        var dest = new Node(new Coord("FollowNested", 1, 0, 0));
        ObjectRegistry.AddObject(source);
        ObjectRegistry.AddObject(dest);
        var leader = MakePc("Leader", source);
        var follower = MakePc("Follower", source);
        InstallFollowScript(follower, leader);
        leader.InstallHook(HookName.AtPreMove, HookBinding.Before("at_pre_move",
            (Action<GameObject?, string?>)((_, _) =>
            {
                Assert.True(leader.MoveTo(dest, force: true));
                Assert.Same(source, follower.ResolveLocationObject());
            })));

        Assert.True(leader.MoveTo(dest));
        Assert.Same(dest, leader.ResolveLocationObject());
        Assert.Same(source, follower.ResolveLocationObject());
    }

    [Fact]
    public void NestedPostMovePreservesEachCommittedOrigin()
    {
        using var env = GlobalTestEnv.Enter();
        var first = GameObject.Create("first room", isContainer: true);
        var second = GameObject.Create("second room", isContainer: true);
        var third = GameObject.Create("third room", isContainer: true);
        var mover = GameObject.Create("traveler");
        foreach (var obj in new[] { first, second, third, mover }) ObjectRegistry.AddObject(obj);
        Assert.True(mover.MoveTo(first));
        List<MoveDetails> observed = [];
        void MoveAgain(MoveDetails move)
        {
            if (move.Destination == second) Assert.True(mover.MoveTo(third, toExit: "east"));
            observed.Add(move);
        }
        mover.InstallHook(HookName.AtPostMove, HookBinding.After(HookNames.AtPostMove, (Action<MoveDetails>)MoveAgain));
        Assert.True(mover.MoveTo(second, toExit: "north"));
        Assert.Equal([new(second, third, "east", false), new(first, second, "north", false)], observed);
    }

    private sealed class ThrowingPostMove(bool runBase) : GameObject
    {
        public InvalidOperationException Failure { get; } = new("post-move failed");
        public override void AtPostMove(MoveDetails move)
        {
            if (runBase) base.AtPostMove(move);
            throw Failure;
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ThrowingPostMoveKeepsCommittedLocation(bool runBase)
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
        InstallFollowScript(follower, leader);

        Assert.Same(leader.Failure, Assert.Throws<InvalidOperationException>(() => leader.MoveTo(dest)));
        Assert.Same(dest, leader.ResolveLocationObject());
        Assert.Same(runBase ? dest : source, follower.ResolveLocationObject());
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
    public async Task ConcurrentVetoAllowsFollowerToTakeSuccessfulMove()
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
        InstallFollowScript(follower, leader);

        var moving = Task.Run(() => leader.MoveTo(dest, announce: false));
        try
        {
            Assert.True(pushed.Wait(TimeSpan.FromSeconds(5)));
            Assert.False(leader.MoveTo(dest, announce: false, toExit: "veto"));
        }
        finally
        {
            release.Set();
            await moving.WaitAsync(TimeSpan.FromSeconds(8));
        }

        Assert.Same(dest, leader.ResolveLocationObject());
        Assert.Same(dest, follower.ResolveLocationObject());
    }
}
