using System.Reflection;
using System.Text.Json;
using Atheriz.Core;
using Atheriz.Core.Concurrency;
using Atheriz.Core.Globals;
using Atheriz.Core.Network;
using Atheriz.Core.Objects;
using Atheriz.Core.Persistence;
using Atheriz.Core.Persistence.Entities;
using Atheriz.Core.Settings;
using Atheriz.Core.Tests;
using Atheriz.Core.Tests.Ported;
using Atheriz.Server.Infrastructure;

namespace Atheriz.Core.Tests.Features.Globals;

// Map grid rendering matches Python's full bounding box.
[Collection("Ported")]
public class MapRenderTests
{
    // --- RenderGrid unbounded ---

    [Fact]
    public void RenderGrid_RendersFullBoundingBox_LikePython()
    {
        // Python parity (map.py:164-183 render_grid renders the full bounding
        // box with no cap): capping would diverge from Python output for large
        // legitimate maps; sparse-grid blowup requires build rights, which is
        // a bigger problem already.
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
}
