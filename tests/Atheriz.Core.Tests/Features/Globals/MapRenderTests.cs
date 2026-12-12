using System.Reflection;
using System.Text.Json;
using Atheriz.Core;
using Atheriz.Core.Concurrency;
using Atheriz.Core.Globals;
using Atheriz.Core.Network;
using Atheriz.Core.Objects;
using Atheriz.Core.Persistence;
using Atheriz.Core.Persistence.Dto;
using Atheriz.Core.Persistence.Entities;
using Atheriz.Core.Settings;
using Atheriz.Core.Tests;
using Atheriz.Core.Tests.Ported;
using Atheriz.Server.Infrastructure;

namespace Atheriz.Core.Tests.Features.Globals;

[Collection("Ported")]
public class MapRenderTests
{
    [Fact]
    public void RenderGridPreservesTheBoundingBoxForSmallMaps()
    {
        var grid = new Dictionary<(int X, int Y), string> { [(0, 0)] = "#", [(2, 1)] = "#" };
        var (rendered, minX, maxY) = MapInfo.RenderGrid(grid);
        Assert.Equal(0, minX);
        Assert.Equal(1, maxY);
        Assert.Contains("#", rendered);
        var lines = rendered.Split('\n');
        Assert.Equal(2, lines.Length);
        Assert.Equal(3, lines[0].Length);
    }

    [Fact]
    public void RenderedBatchSurvivesAnIncrementalCheckpoint()
    {
        using var env = GlobalTestEnv.Enter();
        var handler = new MapHandler(false);
        var map = handler.EnsureMapInfo("drawing", 0);
        var settings = AtherizSettings.Global;
        map.UpdateGrid((0, 0), "a");
        Assert.Empty(CheckpointWriter.WriteCheckpoint(settings, "seed", handler, includeTime: false));
        using (map.BatchUpdate())
        {
            map.SetPreCell((0, 0), "b");
            Assert.Empty(CheckpointWriter.WriteCheckpoint(settings, "open", handler, includeTime: false));
            var previous = new MapHandler();
            Assert.Equal("a", previous.EnsureMapInfo("drawing", 0).PreGrid[(0, 0)]);
        }
        map.ReplaceLegendEntries([new LegendEntry("x", "dock", (0, 0))]);
        map.PaintSymbol((1, 0), "+");
        map.Render(true);
        Assert.True(handler.IsDirty());
        Assert.Empty(CheckpointWriter.WriteCheckpoint(settings, "edit", handler, includeTime: false));
        Assert.False(handler.IsDirty());
        var restored = new MapHandler().EnsureMapInfo("drawing", 0);
        Assert.Equal("b", restored.PreGrid[(0, 0)]);
        Assert.Equal("+", restored.PostGrid[(1, 0)]);
        Assert.Equal("dock", Assert.Single(restored.LegendEntries).Desc);
    }

    [Fact]
    public void ErasingTheFinalCellSurvivesAnotherBatchAndReload()
    {
        using var env = GlobalTestEnv.Enter();
        var handler = new MapHandler(false);
        var map = handler.EnsureMapInfo("empty", 0);
        map.UpdateGrid((1, 2), "x");
        handler.Save();
        using (map.BatchUpdate()) map.RemovePreCell((1, 2));
        Assert.Empty(map.PostGrid);
        using (map.BatchUpdate()) Assert.Empty(map.PreGrid);
        handler.Save();
        var restored = new MapHandler().GetMapInfo("empty", 0);
        Assert.NotNull(restored);
        Assert.Empty(restored.PostGrid);
        Assert.Empty(restored.PreGrid);
    }

    private sealed class Viewer : GameObject
    {
        public (string Text, int Left, int Top) View { get; private set; }

        public override void AtMapUpdate(string mapStr,
            List<(string sym, string desc, (int x, int y) coord)> entries,
            int minX, int maxY, bool showLegend, string name)
            => View = (mapStr, minX, maxY);
    }

    [Fact]
    public void SparseGridClipsAtTheViewerEvenAtCoordinateLimits()
    {
        var map = new MapInfo { Settings = new() { MapSizeMaxWidth = 3, MapSizeMaxHeight = 2 } };
        var viewer = new Viewer { Location = LocationRef.FromCoord(new Coord("edge", int.MaxValue, int.MinValue, 0)) };
        map.AddListener(viewer);
        using (map.BatchUpdate())
        {
            map.UpdateGrid((int.MinValue, int.MaxValue), "a");
            map.UpdateGrid((int.MaxValue, int.MinValue), "b");
        }
        Assert.Equal(("   \n  b", int.MaxValue - 2, int.MinValue + 1), viewer.View);
    }

    [Fact]
    public async Task RapidMovementRefreshesTheMoverAndCoalescesObserverUpdates()
    {
        using var env = GlobalTestEnv.Enter();
        var maps = new MapHandler(new AtherizSettings { MapFpsLimit = 2 }, autoLoad: false);
        var map = maps.EnsureMapInfo("street", 0);
        var first = new Coord("street", 0, 0, 0);
        var last = first with { X = 2 };
        var mover = GameObject.Create("mover", isPc: true);
        var observer = GameObject.Create("observer", isPc: true);
        map.AddListener(observer);
        map.UpdateGrid((0, 0), ".");
        observer.ClearMessages();
        mover.Location = LocationRef.FromCoord(last);
        maps.MoveListenerAndMapable(mover, last, first);
        maps.MoveListenerAndMapable(mover, last, last);
        Assert.Equal(2, mover.PeekMessages().Count);
        Assert.Empty(observer.PeekMessages());
        Assert.True(await PortedHelpers.WaitAsync(() => observer.PeekMessages().Count > 0, 3000));
        Assert.Single(observer.PeekMessages());
    }

    [Fact]
    public void TerrainCacheTracksStyleAndGridChanges()
    {
        var settings = new AtherizSettings { RoomPlaceholder = "q" };
        var map = new MapInfo { Settings = settings };
        var viewer = new Viewer();
        map.AddListener(viewer);
        map.UpdateGrid((1, 1), "q");
        Assert.Equal(" ", viewer.View.Text);
        settings.RoomPlaceholder = "r";
        map.Render(true);
        Assert.Equal("q", viewer.View.Text);
        map.UpdateGrid((1, 1), "z");
        Assert.Equal("z", viewer.View.Text);
    }
}
