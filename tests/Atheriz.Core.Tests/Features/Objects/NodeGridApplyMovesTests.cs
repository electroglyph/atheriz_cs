using Atheriz.Core.Globals;
using Atheriz.Core.Objects;
using Atheriz.Core.Persistence;
using Atheriz.Core.Persistence.Dto;
using Atheriz.Core.Tests;
using Atheriz.Core.Tests.Ported;

namespace Atheriz.Core.Tests.Features.Objects;

// Grid moves carry member CoordLocations along with the node, so contents
// are never left pointing at the old square.
[Collection("Ported")]
public sealed class NodeGridApplyMovesTests
{
    [Fact]
    public void ApplyMoves_RemapsMembersToNewCoord()
    {
        // A moved node's members must resolve at the new coord — otherwise
        // lookups by the new coord ghost them (empty look, stale exits).
        using var env = GlobalTestEnv.Enter();
        var grid = new NodeGrid("applyarea", 0);
        var nodeA = new Node(new Coord("applyarea", 0, 0, 0));
        try { ObjectRegistry.AddObject(nodeA); } catch { }
        grid.AddNode(nodeA);
        var member = PortedHelpers.MakeCaller("applym");
        Assert.True(member.MoveTo(nodeA, force: true));
        var failed = grid.ApplyMoves([((0, 0), (1, 1))]);
        Assert.Empty(failed);
        Assert.Equal(new Coord("applyarea", 1, 1, 0),
            Assert.IsType<LocationRef.CoordLocation>(member.Location).Coord);
    }

    [Fact]
    public void SwappingRoomsMovesIncomingExitsAndTransitionsExactlyOnce()
    {
        using var env = GlobalTestEnv.Enter();
        var world = new NodeHandler(autoLoad: false);
        NodeHandler.SetCurrent(world);
        try
        {
            var left = new Node(new Coord("hall", 0, 0, 0));
            var right = new Node(new Coord("hall", 1, 0, 0));
            var portal = new Node(new Coord("garden", 0, 0, 0));
            var upstairs = new Node(new Coord("hall", 0, 0, 1));
            foreach (var room in new[] { left, right, portal, upstairs }) world.AddNode(room);
            portal.AddLink(new NodeLink("enter", left.Coord));
            upstairs.AddLink(new NodeLink("down", right.Coord));
            var settings = Settings.AtherizSettings.Global;
            Assert.Empty(CheckpointWriter.WriteCheckpoint(settings, "seed", nodes: world, includeTime: false));
            var grid = left.Grid;
            Assert.NotNull(grid);
            Assert.Empty(grid.ApplyMoves([((0, 0), (1, 0)), ((1, 0), (0, 0))]));
            Assert.Equal(left.Coord, Assert.Single(world.FindTransitions(fromArea: "garden")).ToCoord);
            Assert.Same(left, world.GetNode(Assert.Single(portal.GetLinks()).Coord));
            Assert.Same(right, world.GetNode(Assert.Single(upstairs.GetLinks()).Coord));

            Assert.Empty(CheckpointWriter.WriteCheckpoint(settings, "swap", nodes: world, includeTime: false));
            using var db = new AtherizDbContext(env.TempPath);
            var restored = new NodeHandler(autoLoad: false);
            restored.Load(db);
            var restoredPortal = restored.GetNode(portal.Coord);
            Assert.NotNull(restoredPortal);
            Assert.Equal(left.Coord, Assert.Single(restoredPortal.GetLinks()).Coord);
            Assert.Equal(left.Coord, Assert.Single(restored.FindTransitions(fromArea: "garden")).ToCoord);
        }
        finally { NodeHandler.SetCurrent(null); }
    }
}
