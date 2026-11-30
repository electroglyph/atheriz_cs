using Atheriz.Core.Globals;
using Atheriz.Core.Objects;
using Atheriz.Core.Persistence;
using Atheriz.Core.Settings;
using Microsoft.EntityFrameworkCore;

namespace Atheriz.Core.Tests.Features.Globals;

[Collection("Ported")]
public sealed class HandlerFactoryTests
{
    [Fact]
    public void EarlyWorldLookupsLeaveTheDatabaseUnopened()
    {
        using var env = GlobalTestEnv.Enter(withWorld: false);
        var missing = Path.Combine(env.TempPath, "unopened");
        var settings = new AtherizSettings { SavePath = missing };
        Environment.SetEnvironmentVariable("ATHERIZ_SAVE_PATH", missing);
        Assert.Throws<InvalidOperationException>(() => GlobalServices.GetMapHandler());
        Assert.Throws<InvalidOperationException>(() => GlobalServices.GetNodeHandler(settings));
        Assert.Throws<InvalidOperationException>(() => GlobalServices.GetGameTime());
        Assert.Null(GlobalServices.GetMapHandlerOrDefault());
        Assert.Null(NodeHandler.GetCurrent());
        Assert.False(Directory.Exists(missing));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void StartupLoadsAllWorldDataFromTheSelectedDatabase(bool useEnvironmentOverride)
    {
        using var env = GlobalTestEnv.Enter(withWorld: false);
        var original = AtherizSettings.Global;
        Environment.SetEnvironmentVariable("ATHERIZ_SAVE_PATH", null);
        try
        {
            var ambient = SeedWorld(env.TempPath, "ambient", 17);
            var selected = SeedWorld(env.TempPath, "selected", 31);
            AtherizSettings.Global = ambient;
            // An explicitly installed setup handler must not leak into the live world.
            GlobalServices.SetMapHandler(new MapHandler(ambient));
            Assert.NotNull(GlobalServices.GetMapHandler().GetMapInfo("ambient", 0));
            if (useEnvironmentOverride)
                Environment.SetEnvironmentVariable("ATHERIZ_SAVE_PATH", selected.SavePath);
            StartStop.DoStartup(settings: useEnvironmentOverride ? ambient : selected);

            Assert.Single(ObjectRegistry.FilterBy(o => o.Name == "selected"));
            Assert.Empty(ObjectRegistry.FilterBy(o => o.Name == "ambient"));
            Assert.NotNull(GlobalServices.GetMapHandler(ambient).GetMapInfo("selected", 0));
            var nodes = GlobalServices.GetNodeHandler();
            Assert.Same(nodes, NodeHandler.GetCurrent());
            Assert.NotNull(nodes.GetArea("selected"));
            Assert.Equal(31, GlobalServices.GetGameTime(ambient).Ticks);
        }
        finally { AtherizSettings.Global = original; }
    }

    [Fact]
    public void RepeatedStartupKeepsTheLiveClockAndItsUnsavedTicks()
    {
        using var env = GlobalTestEnv.Enter(withWorld: false);
        var settings = new AtherizSettings { SavePath = env.TempPath, AutosaveMinutes = 0, TimeSystemEnabled = true, TimeUpdateSeconds = 3600 };
        StartStop.DoStartup(settings: settings);
        var clock = GlobalServices.GetGameTime();
        clock.Ticks = 91;
        StartStop.DoStartup(settings: settings);
        Assert.Same(clock, GlobalServices.GetGameTime());
        Assert.Equal(91, clock.Ticks);
    }

    [Fact]
    public void FreshBootAfterFailedNodeLoadPublishesTheRecoveredWorld()
    {
        using var env = GlobalTestEnv.Enter(withWorld: false);
        var settings = new AtherizSettings { SavePath = env.TempPath, AutosaveMinutes = 0, TimeSystemEnabled = false };
        AtherizDbContextFactory.CloseDatabase();
        try
        {
            StartStop.DoStartup(settings: settings);
            Assert.Null(GlobalServices.TryGetNodeHandler());
        }
        finally { AtherizDbContextFactory.ReopenDatabase(); }
        StartStop.Reset();
        StartStop.DoStartup(settings: settings);
        Assert.Same(GlobalServices.GetNodeHandler(), NodeHandler.GetCurrent());
    }

    private static AtherizSettings SeedWorld(string root, string name, long ticks)
    {
        var settings = new AtherizSettings
        {
            SavePath = Path.Combine(root, name),
            TimeSystemEnabled = true,
            TimeUpdateSeconds = 3600,
            AutosaveMinutes = 0,
        };
        using var db = new AtherizDbContext(settings);
        db.Database.EnsureCreated();
        ObjectRegistry.AddObject(GameObject.Create(name));
        ObjectRegistry.SaveObjects(db);
        ObjectRegistry.ClearAll();
        var map = new MapHandler(settings, autoLoad: false);
        map.SetMapInfo(name, 0, new MapInfo(name));
        map.Save(db, force: true);
        var nodes = new NodeHandler(settings, autoLoad: false);
        nodes.AddArea(new NodeArea(name));
        nodes.Save(db, force: true);
        new GameTime(settings, autoLoad: false) { Ticks = ticks }.Save(db);
        return settings;
    }
}
