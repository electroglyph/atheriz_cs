using Atheriz.Core.Globals;
using Atheriz.Core.Objects;
using Atheriz.Core.Tests;

namespace Atheriz.Core.Tests.Features.Objects;

[Collection("Ported")]
public sealed class StaleExitRefusesTeleportTests
{
    [Fact]
    public void InstalledExit_InvokedFromAnotherRoom_DoesNotTeleport()
    {
        using var env = GlobalTestEnv.Enter();
        var handler = new NodeHandler(autoLoad: false);
        NodeHandler.SetCurrent(handler);
        try
        {
            var coordA = new Coord("stale-exit", 0, 0, 0);
            var coordB = new Coord("stale-exit", 1, 0, 0);
            var coordC = new Coord("stale-exit", 2, 0, 0);
            var nodeA = new Node(coordA);
            var nodeB = new Node(coordB);
            var nodeC = new Node(coordC);
            foreach (var n in new[] { nodeA, nodeB, nodeC })
            {
                var area = handler.GetArea(n.Coord.Area) ?? new NodeArea(n.Coord.Area);
                if (handler.GetArea(n.Coord.Area) is null) handler.AddArea(area);
                var grid = area.GetGrid(n.Coord.Z) ?? new NodeGrid(n.Coord.Area, n.Coord.Z);
                if (area.GetGrid(n.Coord.Z) is null) area.AddGrid(grid);
                grid.AddNodeRaw(n);
                ObjectRegistry.AddObject(n);
            }
            nodeA.AddLink(new NodeLink("east", coordC));
            var traveler = GameObject.Create("traveler", isPc: true);
            ObjectRegistry.AddObject(traveler);
            Assert.True(traveler.MoveTo(nodeA, force: true, announce: false));
            nodeA.AddExits(traveler);
            var installed = traveler.InternalCmdSet?.Get("east");
            Assert.NotNull(installed);
            Assert.True(traveler.MoveTo(nodeB, force: true, announce: false));

            installed.Run(new Atheriz.Core.Commands.CommandContext(traveler, traveler, null, "east", CancellationToken.None));

            var current = traveler.ResolveLocationObject() as Node;
            Assert.NotNull(current);
            Assert.Equal(coordB, current!.Coord);
        }
        finally
        {
            NodeHandler.SetCurrent(null);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void QueuedAliasCannotTraverseARemovedOrRetargetedLink(bool retarget)
    {
        using var env = GlobalTestEnv.Enter();
        var world = new NodeHandler(autoLoad: false);
        NodeHandler.SetCurrent(world);
        try
        {
            var source = new Node(new Coord("road", 0, 0, 0));
            var target = new Node(new Coord("road", 1, 0, 0));
            var other = new Node(new Coord("road", 2, 0, 0));
            foreach (var room in new[] { source, target, other }) world.AddNode(room);
            source.AddLink(new NodeLink("east", target.Coord, ["e"]));
            var traveler = GameObject.Create("traveler");
            ObjectRegistry.AddObject(traveler);
            Assert.True(traveler.MoveTo(source, force: true));
            var command = traveler.InternalCmdSet?.Get("e");
            Assert.NotNull(command);
            var (run, caller, args) = command.Execute(traveler, "", "e");
            Assert.NotNull(run);
            Assert.NotNull(caller);
            source.RemoveLink("east");
            if (retarget) source.AddLink(new NodeLink("east", other.Coord, ["e"]));
            run(caller, args);
            Assert.Same(source, traveler.ResolveLocationObject());
        }
        finally { NodeHandler.SetCurrent(null); }
    }
}
