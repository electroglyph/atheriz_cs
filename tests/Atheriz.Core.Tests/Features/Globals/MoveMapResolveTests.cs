using Atheriz.Core;
using Atheriz.Core.Globals;
using Atheriz.Core.Objects;
using Atheriz.Core.Tests;

namespace Atheriz.Core.Tests.Features.Globals;

// Cross-area moves share one snapshot+create resolve: each kind removes from
// the source map and installs on the destination map.
[Collection("Ported")]
public sealed class MoveMapResolveTests
{
    private static GameObject MakeObj(string name)
    {
        var obj = GameObject.Create(name);
        ObjectRegistry.AddObject(obj);
        return obj;
    }

    [Fact]
    public void MoveListener_CrossArea_MovesListener()
    {
        using var env = GlobalTestEnv.Enter();
        try
        {
            var handler = new MapHandler(autoLoad: false);
            var fromCoord = new Coord("areaA", 0, 0, 0);
            var toCoord = new Coord("areaB", 5, 5, 0);
            var fromMap = handler.EnsureMapInfo("areaA", 0);
            var obj = MakeObj("listener");
            fromMap.AddListener(obj);
            Assert.True(fromMap.Listeners.ContainsKey(obj.Id));

            handler.MoveListener(obj, toCoord, fromCoord);

            Assert.False(fromMap.Listeners.ContainsKey(obj.Id));
            var toMap = handler.GetMapInfo("areaB", 0);
            Assert.NotNull(toMap);
            Assert.True(toMap!.Listeners.ContainsKey(obj.Id));
        }
        finally
        {
            ObjectRegistry.ClearAll();
            GlobalServices.Reset();
        }
    }

    [Fact]
    public void MoveMapable_CrossArea_MovesMapable()
    {
        using var env = GlobalTestEnv.Enter();
        try
        {
            var handler = new MapHandler(autoLoad: false);
            var fromCoord = new Coord("areaA", 1, 1, 0);
            var toCoord = new Coord("areaB", 2, 2, 0);
            var fromMap = handler.EnsureMapInfo("areaA", 0);
            var obj = MakeObj("mapable");
            fromMap.AddMapable(obj, notify: false);
            Assert.True(fromMap.Objects.ContainsKey(obj.Id));

            handler.MoveMapable(obj, toCoord, fromCoord);

            Assert.False(fromMap.Objects.ContainsKey(obj.Id));
            var toMap = handler.GetMapInfo("areaB", 0);
            Assert.NotNull(toMap);
            Assert.True(toMap!.Objects.ContainsKey(obj.Id));
        }
        finally
        {
            ObjectRegistry.ClearAll();
            GlobalServices.Reset();
        }
    }

    [Fact]
    public void MoveListenerAndMapable_CrossArea_MovesBoth()
    {
        using var env = GlobalTestEnv.Enter();
        try
        {
            var handler = new MapHandler(autoLoad: false);
            var fromCoord = new Coord("areaA", 3, 3, 0);
            var toCoord = new Coord("areaB", 4, 4, 0);
            var fromMap = handler.EnsureMapInfo("areaA", 0);
            var obj = MakeObj("both");
            fromMap.AddListener(obj);
            fromMap.AddMapable(obj, notify: false);
            Assert.True(fromMap.Listeners.ContainsKey(obj.Id));
            Assert.True(fromMap.Objects.ContainsKey(obj.Id));

            handler.MoveListenerAndMapable(obj, toCoord, fromCoord);

            Assert.False(fromMap.Listeners.ContainsKey(obj.Id));
            Assert.False(fromMap.Objects.ContainsKey(obj.Id));
            var toMap = handler.GetMapInfo("areaB", 0);
            Assert.NotNull(toMap);
            Assert.True(toMap!.Listeners.ContainsKey(obj.Id));
            Assert.True(toMap!.Objects.ContainsKey(obj.Id));
        }
        finally
        {
            ObjectRegistry.ClearAll();
            GlobalServices.Reset();
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void LeavingARoomClearsBothRolesBeforeReappearingElsewhere(bool inventory)
    {
        using var env = GlobalTestEnv.Enter();
        var maps = new MapHandler(false);
        GlobalServices.SetMapHandler(maps);
        var room = new Node(new Coord("first", 0, 0, 0));
        var other = new Node(new Coord("second", 0, 0, 0));
        ObjectRegistry.AddObject(room);
        ObjectRegistry.AddObject(other);
        var bag = MakeObj("bag");
        bag.IsContainer = true;
        var mover = MakeObj("mover");
        mover.IsPc = true;
        mover.IsMapable = true;
        Assert.True(mover.MoveTo(room, force: true));
        var first = maps.EnsureMapInfo(room.Coord.Area, 0);
        Assert.Contains(mover.Id, first.Objects.Keys);
        Assert.Contains(mover.Id, first.Listeners.Keys);
        Assert.True(mover.MoveTo(inventory ? bag : null, force: true));
        Assert.DoesNotContain(mover.Id, first.Objects.Keys);
        Assert.DoesNotContain(mover.Id, first.Listeners.Keys);
        Assert.True(mover.MoveTo(other, force: true));
        var second = maps.EnsureMapInfo(other.Coord.Area, 0);
        Assert.Contains(mover.Id, second.Listeners.Keys);
        Assert.Contains(mover.Id, second.Objects.Keys);
    }

    private sealed class RedirectingTraveler : GameObject
    {
        public Node? Redirect { get; set; }
        public override void AtPostMove(MoveDetails move)
        {
            if (Redirect is not { } room) return;
            Redirect = null;
            MoveTo(room, force: true, announce: false);
        }
    }

    [Fact]
    public void NestedMovePublishesBothRolesOnlyOnTheFinalMap()
    {
        using var env = GlobalTestEnv.Enter();
        var maps = new MapHandler(false);
        GlobalServices.SetMapHandler(maps);
        var start = new Node(new Coord("origin", 0, 0, 0));
        var middle = new Node(new Coord("portal", 0, 0, 0));
        var end = new Node(new Coord("portal", 0, 0, 1));
        var traveler = new RedirectingTraveler { IsPc = true, IsMapable = true };
        foreach (var obj in new GameObject[] { start, middle, end, traveler }) ObjectRegistry.AddObject(obj);
        Assert.True(traveler.MoveTo(start, force: true, announce: false));
        traveler.Redirect = end;
        Assert.True(traveler.MoveTo(middle, force: true, announce: false));
        Assert.Same(end, traveler.ResolveLocationObject());
        var finalMap = maps.GetMapInfo(end.Coord.Area, end.Coord.Z);
        Assert.NotNull(finalMap);
        Assert.Same(finalMap, Assert.Single(maps.Snapshot().Values, m => m.Listeners.ContainsKey(traveler.Id)));
        Assert.Same(finalMap, Assert.Single(maps.Snapshot().Values, m => m.Objects.ContainsKey(traveler.Id)));
    }
}
