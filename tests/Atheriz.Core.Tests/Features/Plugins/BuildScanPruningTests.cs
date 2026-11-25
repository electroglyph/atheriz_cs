using Atheriz.Core.Plugins;

namespace Atheriz.Core.Tests.Features.Plugins;

// Build staleness scans must prune generated, test, and nested-project trees
// before descent while preserving stale/up-to-date decisions and reasons.
[Collection("Ported")]
public class BuildScanPruningTests
{
    private static string NewGameRoot(out string gameDir)
    {
        var root = Path.Combine(Path.GetTempPath(), "atheriz_prune_" + Guid.NewGuid().ToString("N"));
        gameDir = Path.Combine(root, "game");
        Directory.CreateDirectory(gameDir);
        return root;
    }

    private static void WriteGameProject(string gameDir, string name, DateTime dllTime)
    {
        File.WriteAllText(Path.Combine(gameDir, name + ".csproj"), "<Project Sdk=\"Microsoft.NET.Sdk\"></Project>");
        var bin = Path.Combine(gameDir, "bin", "Release", "net11.0");
        Directory.CreateDirectory(bin);
        var dll = Path.Combine(bin, name + ".dll");
        File.WriteAllBytes(dll, [0x4D, 0x5A]);
        File.SetLastWriteTimeUtc(dll, dllTime);
        File.SetLastWriteTimeUtc(Path.Combine(gameDir, name + ".csproj"), dllTime.AddHours(-1));
    }

    private static void TouchNewer(string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, "// newer");
        File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddHours(1));
    }

    [Fact]
    public void DllNeedsBuild_IgnoredBinSourceNewerThanDll_IsNotStale()
    {
        var root = NewGameRoot(out var game);
        try
        {
            WriteGameProject(game, "game", DateTime.UtcNow);
            TouchNewer(Path.Combine(game, "bin", "Release", "net11.0", "stale-copy.cs"));
            Assert.False(PluginBuilder.DllNeedsBuild(Path.Combine(game, "game.csproj"), out var reason));
            Assert.Empty(reason);
        }
        finally { try { Directory.Delete(root, true); } catch { } }
    }

    [Fact]
    public void DllNeedsBuild_IgnoredObjSourceNewerThanDll_IsNotStale()
    {
        var root = NewGameRoot(out var game);
        try
        {
            WriteGameProject(game, "game", DateTime.UtcNow);
            TouchNewer(Path.Combine(game, "obj", "stale-copy.cs"));
            Assert.False(PluginBuilder.DllNeedsBuild(Path.Combine(game, "game.csproj"), out var reason));
            Assert.Empty(reason);
        }
        finally { try { Directory.Delete(root, true); } catch { } }
    }

    [Fact]
    public void DllNeedsBuild_IgnoredTestDirSourceNewerThanDll_IsNotStale()
    {
        var root = NewGameRoot(out var game);
        try
        {
            WriteGameProject(game, "game", DateTime.UtcNow);
            TouchNewer(Path.Combine(game, "test", "Newer.cs"));
            Assert.False(PluginBuilder.DllNeedsBuild(Path.Combine(game, "game.csproj"), out var reason));
            Assert.Empty(reason);
        }
        finally { try { Directory.Delete(root, true); } catch { } }
    }

    [Fact]
    public void DllNeedsBuild_IgnoredTestOutputDirSourceNewerThanDll_IsNotStale()
    {
        var root = NewGameRoot(out var game);
        try
        {
            WriteGameProject(game, "game", DateTime.UtcNow);
            TouchNewer(Path.Combine(game, "test-output", "Newer.cs"));
            Assert.False(PluginBuilder.DllNeedsBuild(Path.Combine(game, "game.csproj"), out var reason));
            Assert.Empty(reason);
        }
        finally { try { Directory.Delete(root, true); } catch { } }
    }

    [Fact]
    public void DllNeedsBuild_IgnoredTestsSuffixDirSourceNewerThanDll_IsNotStale()
    {
        var root = NewGameRoot(out var game);
        try
        {
            WriteGameProject(game, "game", DateTime.UtcNow);
            TouchNewer(Path.Combine(game, "Foo.Tests", "Newer.cs"));
            Assert.False(PluginBuilder.DllNeedsBuild(Path.Combine(game, "game.csproj"), out var reason));
            Assert.Empty(reason);
        }
        finally { try { Directory.Delete(root, true); } catch { } }
    }

    [Fact]
    public void DllNeedsBuild_NestedProjectSourceNewerThanDll_IsNotStale()
    {
        var root = NewGameRoot(out var game);
        try
        {
            WriteGameProject(game, "game", DateTime.UtcNow);
            var tool = Path.Combine(game, "tools");
            Directory.CreateDirectory(tool);
            File.WriteAllText(Path.Combine(tool, "Tool.csproj"), "<Project></Project>");
            TouchNewer(Path.Combine(tool, "Newer.cs"));
            Assert.False(PluginBuilder.DllNeedsBuild(Path.Combine(game, "game.csproj"), out var reason));
            Assert.Empty(reason);
        }
        finally { try { Directory.Delete(root, true); } catch { } }
    }

    [Fact]
    public void DllNeedsBuild_MissingDll_IsStaleWithNoBuiltDllReason()
    {
        var root = NewGameRoot(out var game);
        try
        {
            File.WriteAllText(Path.Combine(game, "game.csproj"), "<Project></Project>");
            Assert.True(PluginBuilder.DllNeedsBuild(Path.Combine(game, "game.csproj"), out var reason));
            Assert.Equal("no built dll", reason);
        }
        finally { try { Directory.Delete(root, true); } catch { } }
    }

    [Fact]
    public void DllNeedsBuild_GameSourceNewerThanDll_PreservesStaleReason()
    {
        var root = NewGameRoot(out var game);
        try
        {
            WriteGameProject(game, "game", DateTime.UtcNow);
            TouchNewer(Path.Combine(game, "Game.cs"));
            Assert.True(PluginBuilder.DllNeedsBuild(Path.Combine(game, "game.csproj"), out var reason));
            Assert.Contains("Game.cs", reason, StringComparison.Ordinal);
            Assert.Contains("game.dll", reason, StringComparison.Ordinal);
        }
        finally { try { Directory.Delete(root, true); } catch { } }
    }

    [Fact]
    public void IgnoredPathSegments_MatchCaseInsensitivelyAcrossSeparators()
    {
        Assert.True(PluginBuilder.IsIgnoredPathSegment("BIN"));
        Assert.True(PluginBuilder.IsIgnoredPathSegment("Obj"));
        Assert.True(PluginBuilder.IsIgnoredPathSegment("TEST"));
        Assert.True(PluginBuilder.IsIgnoredPathSegment("test-output"));
        Assert.True(PluginBuilder.IsIgnoredPathSegment("TEST-OUTPUT"));
        Assert.True(PluginBuilder.IsIgnoredPathSegment("Foo.Tests"));
        Assert.False(PluginBuilder.IsIgnoredPathSegment("src"));
        Assert.False(PluginBuilder.IsIgnoredPathSegment("game"));

        Assert.True(EngineBuilder.IsBuildOutputPath("src", Path.Combine("src", "Core", "bin", "a.cs")));
        Assert.True(EngineBuilder.IsBuildOutputPath("src", string.Join('\\', "src", "Core", "obj", "a.cs")));
        Assert.True(EngineBuilder.IsBuildOutputPath("src", string.Join('/', "src", "Core", "test-output", "a.cs")));
    }

    [Fact]
    public void GameSourceScan_DoesNotDescendIntoPrunedTrees()
    {
        var root = NewGameRoot(out var game);
        try
        {
            WriteGameProject(game, "game", DateTime.UtcNow);
            TouchNewer(Path.Combine(game, "bin", "stale.cs"));
            TouchNewer(Path.Combine(game, "obj", "stale.cs"));
            TouchNewer(Path.Combine(game, "test", "stale.cs"));
            TouchNewer(Path.Combine(game, "test-output", "stale.cs"));
            var tool = Path.Combine(game, "tools");
            Directory.CreateDirectory(tool);
            File.WriteAllText(Path.Combine(tool, "Tool.csproj"), "<Project></Project>");
            TouchNewer(Path.Combine(tool, "Newer.cs"));

            var visited = new List<string>();
            var projects = PluginBuilder.NestedProjectDirectories(game, visited.Add);
            Assert.DoesNotContain(visited, d =>
                d.EndsWith("bin", StringComparison.OrdinalIgnoreCase) ||
                d.EndsWith("obj", StringComparison.OrdinalIgnoreCase) ||
                d.EndsWith("test", StringComparison.OrdinalIgnoreCase) ||
                d.EndsWith("test-output", StringComparison.OrdinalIgnoreCase));
            Assert.DoesNotContain(projects, p => p.Contains("bin", StringComparison.OrdinalIgnoreCase));

            var visitedSources = new List<string>();
            var sources = PluginBuilder.EnumerateGameSources(game, projects, visitedSources.Add).ToList();
            Assert.DoesNotContain(visitedSources, d =>
                d.EndsWith("bin", StringComparison.OrdinalIgnoreCase) ||
                d.EndsWith("obj", StringComparison.OrdinalIgnoreCase) ||
                d.EndsWith("test", StringComparison.OrdinalIgnoreCase) ||
                d.EndsWith("test-output", StringComparison.OrdinalIgnoreCase));
            Assert.DoesNotContain(sources, s => s.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}"));
            Assert.DoesNotContain(sources, s => s.Contains($"{Path.DirectorySeparatorChar}tools{Path.DirectorySeparatorChar}"));
        }
        finally { try { Directory.Delete(root, true); } catch { } }
    }

    [Fact]
    public void EngineScan_DoesNotDescendIntoPrunedTrees()
    {
        var root = Path.Combine(Path.GetTempPath(), "atheriz_engprune_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var serverDir = Path.Combine(root, "src", "Atheriz.Server");
            Directory.CreateDirectory(serverDir);
            File.WriteAllText(Path.Combine(serverDir, "Atheriz.Server.csproj"), "<Project></Project>");
            var binDir = Path.Combine(root, "src", "Atheriz.Server", "bin", "Release", "net11.0");
            Directory.CreateDirectory(binDir);
            File.WriteAllBytes(Path.Combine(binDir, "Atheriz.Server.dll"), [1, 2, 3]);
            var dllTime = new DateTime(2026, 6, 1, 0, 0, 0, DateTimeKind.Utc);
            foreach (var f in Directory.GetFiles(root, "*", SearchOption.AllDirectories))
                File.SetLastWriteTimeUtc(f, new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc));
            File.SetLastWriteTimeUtc(Path.Combine(binDir, "Atheriz.Server.dll"), dllTime);
            var srcDir = Path.Combine(root, "src", "Core");
            Directory.CreateDirectory(srcDir);
            var src = Path.Combine(srcDir, "a.cs");
            File.WriteAllText(src, "// engine source");
            File.SetLastWriteTimeUtc(src, new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc));

            TouchNewer(Path.Combine(root, "src", "Core", "obj", "stale.cs"));
            TouchNewer(Path.Combine(root, "src", "Core", "test-output", "stale.cs"));

            Assert.False(EngineBuilder.EngineNeedsBuild(root, out var reason));
            Assert.Empty(reason);

            var visited = new List<string>();
            var sources = EngineBuilder.EnumerateEngineSources(Path.Combine(root, "src"), visited.Add).ToList();
            Assert.DoesNotContain(visited, d =>
                d.EndsWith("bin", StringComparison.OrdinalIgnoreCase) ||
                d.EndsWith("obj", StringComparison.OrdinalIgnoreCase) ||
                d.EndsWith("test-output", StringComparison.OrdinalIgnoreCase));
            Assert.DoesNotContain(sources, s => s.Contains("stale.cs", StringComparison.OrdinalIgnoreCase));
        }
        finally { try { Directory.Delete(root, true); } catch { } }
    }

    [Fact]
    public void EngineNeedsBuild_MissingDll_PreservesStaleReason()
    {
        var root = Path.Combine(Path.GetTempPath(), "atheriz_engprune_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var serverDir = Path.Combine(root, "src", "Atheriz.Server");
            Directory.CreateDirectory(serverDir);
            File.WriteAllText(Path.Combine(serverDir, "Atheriz.Server.csproj"), "<Project></Project>");
            Assert.True(EngineBuilder.EngineNeedsBuild(root, out var reason));
            Assert.Equal("no built server dll", reason);
        }
        finally { try { Directory.Delete(root, true); } catch { } }
    }
}
