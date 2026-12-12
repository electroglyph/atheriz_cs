// Pins for the §1 value-site sweep (ObjectRegistry.GetSingle): move-to-container
// resolution, the contents-cycle guard walk, node-delete home moves, and the
// single-pass content filter keep their established outcomes.
using Atheriz.Core.Globals;
using Atheriz.Core.Objects;
using Atheriz.Core.Persistence.Dto;

namespace Atheriz.Core.Tests.Features.Objects;

[Collection("Ported")]
public sealed class MoveToSingleFetchTests
{
    [Fact]
    public async Task MoveToNowhere_ConcurrentRelocation_KeepsContentsConsistent()
    {
        using var env = GlobalTestEnv.Enter();
        var first = GameObject.Create("first", isContainer: true);
        var second = GameObject.Create("second", isContainer: true);
        var item = GameObject.Create("item");
        ObjectRegistry.AddObject(first);
        ObjectRegistry.AddObject(second);
        ObjectRegistry.AddObject(item);
        for (int attempt = 0; attempt < 100; attempt++)
        {
            Assert.True(item.MoveTo(first, force: true));
            await Task.WhenAll(Task.Run(() => item.MoveToNowhere(force: true)),
                Task.Run(() => item.MoveTo(second, force: true)));
            Assert.DoesNotContain(item.Id, first.ContentsSnapshot);
            Assert.Equal(item.ResolveLocationObject() == second, second.ContentsSnapshot.Contains(item.Id));
        }
    }

    [Fact]
    public void MoveTo_ObjectLocationContainer_MovesIntoContainer()
    {
        using var env = GlobalTestEnv.Enter();
        var bag = GameObject.Create("bag", isContainer: true);
        ObjectRegistry.AddObject(bag);
        var coin = GameObject.Create("coin", isItem: true);
        ObjectRegistry.AddObject(coin);

        Assert.True(coin.MoveTo(new LocationRef.ObjectLocation(bag.Id)));
        Assert.Contains(coin.Id, bag.ContentsSnapshot);
        Assert.IsType<LocationRef.ObjectLocation>(coin.Location);
    }

    [Fact]
    public void MoveTo_BogusObjectLocation_PreservesMembership()
    {
        using var env = GlobalTestEnv.Enter();
        var bag = GameObject.Create("bag", isContainer: true);
        ObjectRegistry.AddObject(bag);
        var coin = GameObject.Create("coin", isItem: true);
        ObjectRegistry.AddObject(coin);
        coin.MoveTo(bag);

        Assert.False(coin.MoveTo(new LocationRef.ObjectLocation(-999)));
        Assert.Same(bag, coin.ResolveLocationObject());
        Assert.Contains(coin.Id, bag.ContentsSnapshot);
    }

    [Fact]
    public void MoveTo_StaleMemberCycle_ReturnsFalse()
    {
        using var env = GlobalTestEnv.Enter();
        var chest = GameObject.Create("chest", isContainer: true);
        ObjectRegistry.AddObject(chest);
        var pouch = GameObject.Create("pouch", isContainer: true);
        ObjectRegistry.AddObject(pouch);
        chest.AddObject(pouch);
        // Dangling chain with stale membership: the upward walk from the pouch
        // reaches no node, so the contents guard must still refuse the cycle.
        pouch.Location = LocationRef.NullLocation.Instance;

        Assert.False(chest.MoveTo(pouch));
        Assert.IsType<LocationRef.NullLocation>(chest.Location);
    }

    [Fact]
    public void NodeDelete_ObjectLocationHome_MovesChildHome()
    {
        using var env = GlobalTestEnv.Enter();
        var nodeA = new Node(new Coord("limbo", 0, 0, 0));
        ObjectRegistry.AddObject(nodeA);
        var admin = GameObject.Create("admin", privilege: Privilege.Admin);
        ObjectRegistry.AddObject(admin);
        var box = GameObject.Create("box", isContainer: true);
        ObjectRegistry.AddObject(box);
        var kid = GameObject.Create("kid");
        ObjectRegistry.AddObject(kid);
        kid.Home = new LocationRef.ObjectLocation(box.Id);
        nodeA.AddObject(kid);

        Assert.NotNull(nodeA.Delete(admin, recursive: false));
        Assert.Contains(kid.Id, box.ContentsSnapshot);
        Assert.DoesNotContain(kid.Id, nodeA.ContentsSnapshot);
    }

    [Fact]
    public void NodeDelete_MissingObjectHome_FallsBackToCallerLocation()
    {
        using var env = GlobalTestEnv.Enter();
        var nodeA = new Node(new Coord("limbo", 0, 0, 0));
        ObjectRegistry.AddObject(nodeA);
        var nodeB = new Node(new Coord("limbo", 5, 5, 0));
        ObjectRegistry.AddObject(nodeB);
        var admin = GameObject.Create("admin", privilege: Privilege.Admin);
        ObjectRegistry.AddObject(admin);
        nodeB.AddObject(admin);
        var kid = GameObject.Create("kid");
        ObjectRegistry.AddObject(kid);
        kid.Home = new LocationRef.ObjectLocation(-999);
        nodeA.AddObject(kid);

        Assert.NotNull(nodeA.Delete(admin, recursive: false));
        Assert.Contains(kid.Id, nodeB.ContentsSnapshot);
    }

    [Fact]
    public void FilterContents_PredicateAppliesToResolvedContents()
    {
        using var env = GlobalTestEnv.Enter();
        var bag = GameObject.Create("bag", isContainer: true);
        ObjectRegistry.AddObject(bag);
        var sword = GameObject.Create("sword", isItem: true);
        ObjectRegistry.AddObject(sword);
        bag.AddObject(sword);
        var shield = GameObject.Create("shield", isItem: true);
        ObjectRegistry.AddObject(shield);
        bag.AddObject(shield);

        var got = ContentUtils.FilterContents(bag, o => o.Name == "sword");
        Assert.Single(got);
        Assert.Same(sword, got[0]);
        Assert.Empty(ContentUtils.FilterContents(bag, o => o.Name == "nope"));
    }

    [Fact]
    public void FilterContents_SkipsUnregisteredIds()
    {
        using var env = GlobalTestEnv.Enter();
        var bag = GameObject.Create("bag", isContainer: true);
        ObjectRegistry.AddObject(bag);
        var rock = GameObject.Create("rock", isItem: true);
        ObjectRegistry.AddObject(rock);
        bag.AddObject(rock);
        var gem = GameObject.Create("gem", isItem: true);
        ObjectRegistry.AddObject(gem);
        bag.AddObject(gem);
        // The id stays in the container snapshot while the registry entry is
        // gone; the fused pass must skip it instead of surfacing a null.
        ObjectRegistry.RemoveObject(rock);

        var got = ContentUtils.FilterContents(bag, _ => true);
        Assert.Single(got);
        Assert.Same(gem, got[0]);
    }

    [Fact]
    public void MissingDestinationsPreserveTheCurrentContainer()
    {
        using var env = GlobalTestEnv.Enter();
        var bag = GameObject.Create("bag", isContainer: true);
        var item = GameObject.Create("item");
        ObjectRegistry.AddObject(bag);
        ObjectRegistry.AddObject(item);
        Assert.True(item.MoveTo(bag, force: true));
        Assert.False(item.MoveToLocation(LocationRef.FromCoord(new Coord("missing", 0, 0, 0)), force: true));
        Assert.False(item.MoveToLocation(new LocationRef.ObjectLocation(int.MaxValue), force: true));
        Assert.False(item.MoveTo(new object(), force: true));
        Assert.Same(bag, item.ResolveLocationObject());
        Assert.Contains(item.Id, bag.ContentsSnapshot);
        Assert.True(item.MoveToLocation(LocationRef.NullLocation.Instance, force: true));
        Assert.DoesNotContain(item.Id, bag.ContentsSnapshot);
    }

    [Fact]
    public async Task MovingIntoARoomContainerDoesNotNeedItsGridLock()
    {
        using var env = GlobalTestEnv.Enter();
        var world = new NodeHandler(autoLoad: false);
        NodeHandler.SetCurrent(world);
        var room = new Node(new Coord("market", 0, 0, 0));
        world.AddNode(room);
        var bag = GameObject.Create("bag", isContainer: true);
        var item = GameObject.Create("coin");
        ObjectRegistry.AddObject(bag);
        ObjectRegistry.AddObject(item);
        room.AddObject(bag);
        var grid = room.Grid;
        Assert.NotNull(grid);
        using var held = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var editor = Task.Run(() =>
        {
            grid.Lock.EnterWriteLock();
            try
            {
                held.Set();
                release.Wait(TimeSpan.FromSeconds(15));
            }
            finally { grid.Lock.ExitWriteLock(); }
        });
        try
        {
            Assert.True(held.Wait(TimeSpan.FromSeconds(5)));
            Assert.True(await Task.Run(() => item.MoveTo(bag, force: true)).WaitAsync(TimeSpan.FromSeconds(5)));
        }
        finally
        {
            release.Set();
            await editor;
            NodeHandler.SetCurrent(null);
        }
    }
}
