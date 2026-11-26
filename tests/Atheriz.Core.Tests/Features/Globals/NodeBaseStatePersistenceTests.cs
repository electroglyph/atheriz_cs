using Atheriz.Core.Globals;
using Atheriz.Core.Objects;
using Atheriz.Core.Persistence.Dto;
using Atheriz.Core.Tests;

namespace Atheriz.Core.Tests.Features.Globals;

[Collection("Ported")]
public sealed class NodeBaseStatePersistenceTests
{
    [Fact]
    public void NodeSaveLoad_PreservesTickHearingHomeAttenuationLocksAndExtras()
    {
        using var env = GlobalTestEnv.Enter();
        var handler = new NodeHandler(autoLoad: false);
        var coord = new Coord("persist-base", 2, 3, 0);
        var area = new NodeArea("persist-base");
        var grid = new NodeGrid("persist-base", 0);
        area.AddGrid(grid);
        handler.AddArea(area);
        var node = new Node(coord);
        node.IsTickable = true;
        node.TickSeconds = 7.5;
        node.CanHear = true;
        node.Home = LocationRef.FromCoord(new Coord("persist-base", 9, 9, 0));
        node.OpenAttenuation = 11.0;
        node.EnclosedAttenuation = 22.0;
        node.AmbientSoundLevel = 6.0;
        node.AddLock("view", accessing => accessing.IsBuilder, Atheriz.Core.Objects.LockPolicies.LockPolicy.Builder);
        node.SetPersisted("note", "hello");
        grid.AddNodeRaw(node);
        ObjectRegistry.AddObject(node);
        handler.Save(force: true);

        var fresh = new NodeHandler(autoLoad: false);
        fresh.Load();

        var loaded = fresh.TryGetNodeAt(coord);
        Assert.NotNull(loaded);
        Assert.True(loaded!.IsTickable);
        Assert.Equal(7.5, loaded.TickSeconds);
        Assert.True(loaded.CanHear);
        Assert.Equal(new Coord("persist-base", 9, 9, 0), ((LocationRef.CoordLocation)loaded.Home).Coord);
        Assert.Equal(11.0, loaded.OpenAttenuation);
        Assert.Equal(22.0, loaded.EnclosedAttenuation);
        Assert.Equal(6.0, loaded.AmbientSoundLevel);
        Assert.True(loaded.GetLockEntriesSnapshot().ContainsKey("view"));
        Assert.Equal("hello", loaded.GetPersisted<string>("note", ""));
    }
}
