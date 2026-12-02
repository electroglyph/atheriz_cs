using Atheriz.Core.Concurrency;
using Atheriz.Core.Globals;
using Atheriz.Core.Objects;
using Atheriz.Core.Plugins;
using Atheriz.Core.Settings;
using Atheriz.Core.Tests;

namespace Atheriz.Core.Tests.Features.Plugins;

// Reload boundary regression pins: discovery still finds fresh game builds
// and skips stale ones, while the reload check itself never touches the
// live world — it reports rebuild-and-restart, already-up-to-date, or an
// already-reported no-op.
[Collection("Ported")]
public class PluginReloadRegressionTests
{
    private static int CountCoros(AsyncTicker ticker) => ticker.Slots.Values.Sum(s => s.Coros.Count);

    private static string NewGameRoot(out string gameDir)
    {
        var root = Path.Combine(Path.GetTempPath(), "atheriz_game_" + Guid.NewGuid().ToString("N"));
        gameDir = Path.Combine(root, "game");
        Directory.CreateDirectory(gameDir);
        return root;
    }

    private static AtherizSettings SettingsFor(string gameDir) => new() { SavePath = Path.Combine(gameDir, "save") };

    private static void WriteGameProject(string gameDir, string name)
    {
        var project = Path.Combine(gameDir, name + ".csproj");
        File.WriteAllText(project, "<Project Sdk=\"Microsoft.NET.Sdk\"></Project>");
        File.SetLastWriteTimeUtc(project, DateTime.UtcNow.AddHours(-3));
        var dllDir = Path.Combine(gameDir, "bin", "Release", "net11.0");
        Directory.CreateDirectory(dllDir);
        var dll = Path.Combine(dllDir, name + ".dll");
        File.WriteAllBytes(dll, [0x4D, 0x5A]);
        File.SetLastWriteTimeUtc(dll, DateTime.UtcNow.AddHours(-2));
    }

    [Fact]
    public void DiscoverGameAssembly_NestedProjectSourceNewerThanDll_StillFindsGameAssembly()
    {
        var root = NewGameRoot(out var game);
        try
        {
            WriteGameProject(game, "game");
            var tool = Path.Combine(game, "tools");
            Directory.CreateDirectory(tool);
            File.WriteAllText(Path.Combine(tool, "Tool.csproj"), "<Project Sdk=\"Microsoft.NET.Sdk\"></Project>");
            var newer = Path.Combine(tool, "Newer.cs");
            File.WriteAllText(newer, "// belongs to Tool.csproj, not to the game assembly");
            File.SetLastWriteTimeUtc(newer, DateTime.UtcNow.AddHours(1));

            var found = new List<string>();
            var added = PluginReloader.DiscoverGameAssembly(SettingsFor(game), found);

            Assert.Equal(1, added);
            Assert.Contains(found, path => path.EndsWith("game.dll", StringComparison.OrdinalIgnoreCase));
        }
        finally { try { Directory.Delete(root, true); } catch { } }
    }

    [Fact]
    public void DiscoverGameAssembly_GameSourceNewerThanDll_SkipsGameAssembly()
    {
        var root = NewGameRoot(out var game);
        try
        {
            WriteGameProject(game, "game");
            var source = Path.Combine(game, "Game.cs");
            File.WriteAllText(source, "// game source");
            File.SetLastWriteTimeUtc(source, DateTime.UtcNow.AddHours(1));

            var found = new List<string>();
            var added = PluginReloader.DiscoverGameAssembly(SettingsFor(game), found);

            Assert.Equal(0, added);
            Assert.Empty(found);
        }
        finally { try { Directory.Delete(root, true); } catch { } }
    }

    [Fact]
    public void DiscoverGameAssembly_NestedGameSourceNewerThanDll_SkipsGameAssembly()
    {
        // Staleness recurses: a game-owned source in a subdirectory (no
        // project of its own) newer than the dll marks the build stale.
        var root = NewGameRoot(out var game);
        try
        {
            WriteGameProject(game, "game");
            var sub = Path.Combine(game, "src");
            Directory.CreateDirectory(sub);
            var newer = Path.Combine(sub, "Newer.cs");
            File.WriteAllText(newer, "// game source in a subdirectory");
            File.SetLastWriteTimeUtc(newer, DateTime.UtcNow.AddHours(1));

            var found = new List<string>();
            var added = PluginReloader.DiscoverGameAssembly(SettingsFor(game), found);

            Assert.Equal(0, added);
            Assert.Empty(found);
        }
        finally { try { Directory.Delete(root, true); } catch { } }
    }

    [Fact]
    public void WorldCanBeRebuilt_NestedProjectSourceNewerThanDll_IsTrue()
    {
        var root = NewGameRoot(out var game);
        try
        {
            WriteGameProject(game, "game");
            var tool = Path.Combine(game, "tools");
            Directory.CreateDirectory(tool);
            File.WriteAllText(Path.Combine(tool, "Tool.csproj"), "<Project Sdk=\"Microsoft.NET.Sdk\"></Project>");
            var newer = Path.Combine(tool, "Newer.cs");
            File.WriteAllText(newer, "// belongs to Tool.csproj, not to the game assembly");
            File.SetLastWriteTimeUtc(newer, DateTime.UtcNow.AddHours(1));

            Assert.True(PluginReloader.WorldCanBeRebuilt(SettingsFor(game), out var project));
            Assert.Equal("game", project);
        }
        finally { try { Directory.Delete(root, true); } catch { } }
    }

    [Fact]
    public void WorldCanBeRebuilt_GameSourceNewerThanDll_IsFalse()
    {
        var root = NewGameRoot(out var game);
        try
        {
            WriteGameProject(game, "game");
            var source = Path.Combine(game, "Game.cs");
            File.WriteAllText(source, "// game source");
            File.SetLastWriteTimeUtc(source, DateTime.UtcNow.AddHours(1));

            Assert.False(PluginReloader.WorldCanBeRebuilt(SettingsFor(game), out var project));
            Assert.Equal("game", project);
        }
        finally { try { Directory.Delete(root, true); } catch { } }
    }

    [Fact]
    public void DiscoverGameAssembly_TopLevelTestsProject_NeverLoadsAsGame()
    {
        var root = NewGameRoot(out var game);
        try
        {
            WriteGameProject(game, "game");
            WriteGameProject(game, "game.Tests");
            var found = new List<string>();
            var added = PluginReloader.DiscoverGameAssembly(SettingsFor(game), found);

            Assert.Equal(1, added);
            Assert.Single(found);
            Assert.EndsWith("game.dll", found[0], StringComparison.OrdinalIgnoreCase);
        }
        finally { try { Directory.Delete(root, true); } catch { } }
    }

    [Fact]
    public void WorldCanBeRebuilt_FolderWithoutGameProject_IsTrue()
    {
        var root = NewGameRoot(out var game);
        try
        {
            Assert.True(PluginReloader.WorldCanBeRebuilt(SettingsFor(game), out var project));
            Assert.Null(project);
        }
        finally { try { Directory.Delete(root, true); } catch { } }
    }

    [Fact]
    public void DiscoverGameAssembly_NoCandidates_ReturnsZero()
    {
        using var env = GlobalTestEnv.Enter();
        var dir = Path.Combine(Path.GetTempPath(), "atheriz_plugdisc_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var settings = new AtherizSettings { SavePath = Path.Combine(dir, "save") };
            var outList = new List<string>();
            Assert.Equal(0, PluginReloader.DiscoverGameAssembly(settings, outList));
            Assert.Empty(outList);
        }
        finally { try { Directory.Delete(dir, true); } catch { } }
    }

    [Fact]
    public void DiscoverGameAssembly_CsprojWithoutDll_SkipsWithoutBuilding()
    {
        using var env = GlobalTestEnv.Enter();
        var dir = Path.Combine(Path.GetTempPath(), "atheriz_plugdisc_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            File.WriteAllText(Path.Combine(dir, "fakegame.csproj"), "<Project></Project>");
            var settings = new AtherizSettings { SavePath = Path.Combine(dir, "save") };
            var outList = new List<string>();
            // Reload never shells a compiler on discovery: csproj with no up-to-date dll is skipped.
            Assert.Equal(0, PluginReloader.DiscoverGameAssembly(settings, outList));
            Assert.Empty(outList);
        }
        finally { try { Directory.Delete(dir, true); } catch { } }
    }

    [Fact]
    public async Task ReloadCheck_StaleProject_ReportsRestartRequiredAndLeavesWorldUntouched()
    {
        using var env = GlobalTestEnv.Enter();
        var root = NewGameRoot(out var game);
        try
        {
            // Stale project (no dll yet): the check reports restart-required
            // without building, and the live world is untouched.
            File.WriteAllText(Path.Combine(game, "stalegame.csproj"), "<Project />");
            var settings = SettingsFor(game);
            var before = ObjectRegistry.FilterBy(_ => true).Count;
            var ticker = GlobalServices.GetAsyncTicker();
            var pool = GlobalServices.GetAsyncThreadPool();
            var corosBefore = CountCoros(ticker);
            var obj = new GameObject();
            ObjectRegistry.AddObject(obj);

            var result = await PluginReloader.ReloadGameLogicAsync(ticker, pool, settings);

            Assert.StartsWith("Restart required", result);
            Assert.Contains("Live code untouched", result);
            Assert.Contains(obj, ObjectRegistry.FilterBy(x => ReferenceEquals(x, obj)));
            Assert.Equal(before + 1, ObjectRegistry.FilterBy(_ => true).Count);
            Assert.Equal(corosBefore, CountCoros(ticker));
        }
        finally { try { Directory.Delete(root, true); } catch { } }
    }

    [Fact]
    public async Task ReloadCheck_UpToDateProject_ReportsNoOp()
    {
        using var env = GlobalTestEnv.Enter();
        var root = NewGameRoot(out var game);
        try
        {
            // Both stamps predate the boot: nothing changed since this
            // process started, so there is nothing to restart for.
            WriteGameProject(game, "game");
            var settings = SettingsFor(game);

            var result = await PluginReloader.ReloadGameLogicAsync(settings);

            Assert.Equal("Reload not needed; already up to date.", result);
        }
        finally { try { Directory.Delete(root, true); } catch { } }
    }

    [Fact]
    public async Task ReloadCheck_RebuiltOutput_ReportsRestartThenNoOp()
    {
        using var env = GlobalTestEnv.Enter();
        var root = NewGameRoot(out var game);
        try
        {
            // An out-of-band build (./build.sh, launcher pre-build) leaves
            // the dll newer than the boot: the first check reports the
            // required restart, the repeat is a no-op (already reported).
            WriteGameProject(game, "game");
            var dll = Path.Combine(game, "bin", "Release", "net11.0", "game.dll");
            File.WriteAllBytes(dll, [0x4D, 0x5A, 0x01]);
            File.SetLastWriteTimeUtc(dll, DateTime.UtcNow);
            var settings = SettingsFor(game);

            var first = await PluginReloader.ReloadGameLogicAsync(settings);
            Assert.StartsWith("Restart required", first);
            Assert.Contains("Live code untouched", first);

            var second = await PluginReloader.ReloadGameLogicAsync(settings);
            Assert.Equal("Reload not needed; already up to date.", second);
        }
        finally { try { Directory.Delete(root, true); } catch { } }
    }

    [Fact]
    public async Task ReloadWithBuild_SkipsExcludedProjects()
    {
        await using var env = await GlobalTestEnv.EnterAsync();
        var root = NewGameRoot(out var game);
        var previousRoot = Environment.GetEnvironmentVariable("ATHERIZ_ROOT");
        Environment.SetEnvironmentVariable("ATHERIZ_ROOT", root);
        try
        {
            // An excluded assembly name (System.*) is skipped by the build
            // set exactly like the load set was, so it never triggers work.
            File.WriteAllText(Path.Combine(game, "System.Fake.csproj"), "<Project />");
            var settings = SettingsFor(game);
            var requestedBuilds = new List<string>();
            Task<bool> RecordBuild(string project, CancellationToken cancellationToken)
            {
                requestedBuilds.Add(project);
                return Task.FromResult(false);
            }
            var ticker = GlobalServices.GetAsyncTicker();
            var pool = GlobalServices.GetAsyncThreadPool();

            var result = await PluginReloader.ReloadGameLogicWithBuildAsync(ticker, pool, settings, RecordBuild, CancellationToken.None);
            Assert.Empty(requestedBuilds);
            Assert.Contains("up to date", result, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            Environment.SetEnvironmentVariable("ATHERIZ_ROOT", previousRoot);
            try { Directory.Delete(root, recursive: true); } catch { }
        }
    }
}
