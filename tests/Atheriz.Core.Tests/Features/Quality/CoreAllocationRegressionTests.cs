using Atheriz.Core.Commands;
using Atheriz.Core.Commands.LoggedIn;
using Atheriz.Core.Globals;
using Atheriz.Core.Objects;

namespace Atheriz.Core.Tests.Features.Quality;

[Collection("Ported")]
public sealed class CoreAllocationRegressionTests
{
    [Fact]
    public void GameObject_ScalarReadsAndUnchangedFlagWrites_DoNotAllocate()
    {
        var obj = new GameObject();
        int warm = 0;
        for (int i = 0; i < 100; i++)
        {
            warm += obj.Id + obj.Name.Length + (obj.IsPc ? 1 : 0) + (obj.IsSuperUser ? 1 : 0);
            obj.IsPc = false;
        }

        long before = GC.GetAllocatedBytesForCurrentThread();
        int result = 0;
        for (int i = 0; i < 1000; i++)
        {
            result += obj.Id + obj.Name.Length + (obj.IsPc ? 1 : 0) + (obj.IsSuperUser ? 1 : 0);
            obj.IsPc = false;
        }
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        Assert.Equal(warm * 10, result);
        Assert.Equal(0, allocated);
    }

    [Fact]
    public void GameObject_AccessWithoutMatchingLocks_DoNotAllocate()
    {
        var caller = new GameObject();
        var target = new GameObject();
        for (int i = 0; i < 100; i++) Assert.True(target.Access(caller, "view"));

        long before = GC.GetAllocatedBytesForCurrentThread();
        bool allowed = true;
        for (int i = 0; i < 1000; i++) allowed &= target.Access(caller, "view");
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        Assert.True(allowed);
        Assert.Equal(0, allocated);
    }

    [Fact]
    public void ObjectRegistry_FilterByWithoutMatches_DoesNotMaterializeIntermediateSnapshot()
    {
        using var env = GlobalTestEnv.Enter();
        for (int i = 0; i < 256; i++) ObjectRegistry.AddObject(new GameObject());
        for (int i = 0; i < 10; i++) Assert.Empty(ObjectRegistry.FilterBy(static _ => false));

        long before = GC.GetAllocatedBytesForCurrentThread();
        var matches = ObjectRegistry.FilterBy(static _ => false);
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        Assert.Empty(matches);
        Assert.InRange(allocated, 0, 512);
    }

    [Fact]
    public void ObjectRegistry_FindFirst_SnapshotsBeforePredicateAndStopsAtFirstMatch()
    {
        using var env = GlobalTestEnv.Enter();
        var first = new GameObject();
        var second = new GameObject();
        ObjectRegistry.AddObject(first);
        ObjectRegistry.AddObject(second);
        int visited = 0;

        var found = ObjectRegistry.FindFirst(obj =>
        {
            visited++;
            if (ReferenceEquals(obj, first)) ObjectRegistry.RemoveObject(second);
            return ReferenceEquals(obj, second);
        });

        Assert.Same(second, found);
        Assert.Equal(2, visited);
        Assert.Null(ObjectRegistry.GetSingle(second.Id));
    }

    [Fact]
    public void Command_SplitArgs_DoesNotBuildPerCharacterOffsetMap()
    {
        string text = new('a', 4096);
        for (int i = 0; i < 20; i++) Assert.Equal([text], Command.SplitArgs(text));

        long before = GC.GetAllocatedBytesForCurrentThread();
        var values = Command.SplitArgs(text);
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        Assert.Equal([text], values);
        Assert.InRange(allocated, 0, text.Length * 9);
    }

    [Fact]
    public void Building_GetRoomDirs_DoesNotCopyWholeMap()
    {
        var map = new MapInfo();
        for (int x = 0; x < 32; x++)
            for (int y = 0; y < 32; y++)
                map.PreGrid[(x, y)] = "X";
        for (int i = 0; i < 100; i++) BuildCommand.GetRoomDirsShared(map, (16, 16));

        long before = GC.GetAllocatedBytesForCurrentThread();
        var dirs = default((bool N, bool S, bool E, bool W));
        for (int i = 0; i < 100; i++) dirs = BuildCommand.GetRoomDirsShared(map, (16, 16));
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        Assert.Equal((false, false, false, false), dirs);
        Assert.InRange(allocated, 0, 1024);
    }

    [Fact]
    public void RemapTransitions_MovesSharingEndpoints_PreservesEveryDistinctEdge()
    {
        using var env = GlobalTestEnv.Enter();
        var handler = new NodeHandler(autoLoad: false);
        try
        {
            NodeHandler.SetCurrent(handler);
            var source = new Coord("remap-many", 0, 0, 0);
            var oldDestination = new Coord("remap-many", 1, 0, 0);
            var newDestination = new Coord("remap-many", 2, 0, 0);
            var otherSource = new Coord("remap-many", 0, 1, 0);
            var movedOut = new Transition(source, oldDestination, "out");
            var movedIn = new Transition(otherSource, oldDestination, "in");
            var untouched = new Transition(source, new Coord("remap-many", 3, 0, 0), "other");
            handler.AddTransition(movedOut);
            handler.AddTransition(movedIn);
            handler.AddTransition(untouched);

            handler.RemapTransitions(new Dictionary<Coord, Coord> { [oldDestination] = newDestination });

            var edges = handler.FindTransitions(fromArea: "remap-many");
            Assert.Equal(3, edges.Count);
            Assert.Contains(edges, e => ReferenceEquals(e, movedOut) && e.ToCoord.Equals(newDestination));
            Assert.Contains(edges, e => ReferenceEquals(e, movedIn) && e.ToCoord.Equals(newDestination));
            Assert.Contains(edges, e => ReferenceEquals(e, untouched) && e.ToCoord.Equals(new Coord("remap-many", 3, 0, 0)));
        }
        finally
        {
            NodeHandler.SetCurrent(null);
        }
    }
}
