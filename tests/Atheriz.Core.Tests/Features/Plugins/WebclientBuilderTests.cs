using Atheriz.Core.Plugins;
using Atheriz.Core.Settings;

namespace Atheriz.Core.Tests.Features.Plugins;

// restart/reset must rebuild the browser bundle "as needed": stale sources
// Exercise the build and deployment decisions against temporary checkouts.
[Collection("Ported")]
public class WebclientBuilderTests
{
    private static string StageWebclientRoot(string prefix, bool withDist)
    {
        var root = Path.Combine(Path.GetTempPath(), prefix + Guid.NewGuid().ToString("N"));
        var wc = Path.Combine(root, "webclient");
        Directory.CreateDirectory(Path.Combine(wc, "src"));
        File.WriteAllText(Path.Combine(wc, "package.json"), "{}");
        File.WriteAllText(Path.Combine(wc, "src", "main.ts"), "// ui");
        if (withDist)
        {
            var assets = Path.Combine(wc, "dist", "assets");
            Directory.CreateDirectory(assets);
            File.WriteAllBytes(Path.Combine(assets, "webclient-abc123.js"), [1, 2, 3]);
            var page = Path.Combine(wc, "dist", "webclient");
            Directory.CreateDirectory(page);
            File.WriteAllText(Path.Combine(page, "index.html"), "<html></html>");
            File.WriteAllText(Path.Combine(wc, "dist", "index.html"), "<html></html>");
        }
        return root;
    }

    private static string StageGameWeb(string prefix)
    {
        var gameDir = Path.Combine(Path.GetTempPath(), prefix + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(gameDir, "save"));
        Directory.CreateDirectory(Path.Combine(gameDir, "web"));
        return gameDir;
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task EnsureWebclientDeployed_PreviousBundle_RemovesObsoleteAssets(bool entriesMatch)
    {
        var root = StageWebclientRoot("wcb_prune_", withDist: true);
        var gameDir = StageGameWeb("wcb_prune_game_");
        var gameWeb = Path.Combine(gameDir, "web");
        var staticRoot = Path.Combine(gameWeb, "static");
        var dist = Path.Combine(root, "webclient", "dist");
        var gameAssets = Path.Combine(staticRoot, "assets");
        var obsolete = Path.Combine(gameAssets, "draw-previous.js");
        var current = Path.Combine(gameAssets, "webclient-abc123.js");
        var custom = Path.Combine(staticRoot, "custom.css");
        try
        {
            File.WriteAllText(Path.Combine(dist, "assets", "serverlog-abc123.js"), "export {};");
            Assert.True((await WebclientBuilder.EnsureWebclientDeployedAsync(root, gameWeb)).Ok);
            File.WriteAllText(obsolete, "export {};");
            File.WriteAllText(custom, "body {}");
            if (!entriesMatch)
                File.WriteAllText(Path.Combine(staticRoot, "atheriz_draw", "index.html"), "<script src='/static/assets/draw-previous.js'></script>");

            var result = await WebclientBuilder.EnsureWebclientDeployedAsync(root, gameWeb);

            Assert.True(result.Ok, result.Message);
            Assert.True(result.WasDeployed);
            Assert.False(File.Exists(obsolete));
            Assert.True(File.Exists(current));
            Assert.True(File.Exists(Path.Combine(gameAssets, "serverlog.js")));
            Assert.True(File.Exists(custom));
            Assert.False((await WebclientBuilder.EnsureWebclientDeployedAsync(root, gameWeb)).WasDeployed);
        }
        finally
        {
            Directory.Delete(root, true);
            Directory.Delete(gameDir, true);
        }
    }

    [Fact]
    public void DistIsStale_MissingBundle_IsStale()
    {
        var root = StageWebclientRoot("wcb_nodist_", withDist: false);
        try
        {
            Assert.True(WebclientBuilder.DistIsStale(Path.Combine(root, "webclient"), out var reason));
            Assert.Contains("no built webclient bundle", reason);
        }
        finally { try { Directory.Delete(root, true); } catch { } }
    }

    [Fact]
    public void DistIsStale_FreshTree_IsFresh()
    {
        var root = StageWebclientRoot("wcb_fresh_", withDist: true);
        try
        {
            Assert.False(WebclientBuilder.DistIsStale(Path.Combine(root, "webclient"), out _));
        }
        finally { try { Directory.Delete(root, true); } catch { } }
    }

    [Fact]
    public void DistIsStale_TouchedSource_IsStale()
    {
        var root = StageWebclientRoot("wcb_touch_", withDist: true);
        try
        {
            var wc = Path.Combine(root, "webclient");
            File.SetLastWriteTimeUtc(
                Path.Combine(wc, "src", "main.ts"),
                File.GetLastWriteTimeUtc(Path.Combine(wc, "dist", "assets", "webclient-abc123.js")) + TimeSpan.FromSeconds(5));
            Assert.True(WebclientBuilder.DistIsStale(wc, out var reason));
            Assert.Contains("main.ts", reason);
        }
        finally { try { Directory.Delete(root, true); } catch { } }
    }

    [Fact]
    public void DistIsStale_TouchedFont_IsStale()
    {
        // Fonts ship verbatim into the bundle and the static fonts/ copy:
        // a font-only change must read as stale, or old glyphs keep serving.
        var root = StageWebclientRoot("wcb_font_", withDist: true);
        try
        {
            var wc = Path.Combine(root, "webclient");
            var fontsDir = Path.Combine(wc, "fonts");
            Directory.CreateDirectory(fontsDir);
            var font = Path.Combine(fontsDir, "glyphs.ttf");
            File.WriteAllBytes(font, [1, 2, 3, 4]);
            File.SetLastWriteTimeUtc(font,
                File.GetLastWriteTimeUtc(Path.Combine(wc, "dist", "assets", "webclient-abc123.js")) + TimeSpan.FromSeconds(5));
            Assert.True(WebclientBuilder.DistIsStale(wc, out var reason));
            Assert.Contains("glyphs.ttf", reason);
        }
        finally { try { Directory.Delete(root, true); } catch { } }
    }

    [Fact]
    public async Task LiveReload_StagesWebclientWhenGameCodeHasNotChanged()
    {
        var root = StageWebclientRoot("wcb_reload_", withDist: true);
        var gameDir = StageGameWeb("wcb_reload_game_");
        var previousRoot = Environment.GetEnvironmentVariable("ATHERIZ_ROOT");
        var previousDirectory = Directory.GetCurrentDirectory();
        try
        {
            Environment.SetEnvironmentVariable("ATHERIZ_ROOT", root);
            Directory.SetCurrentDirectory(gameDir);
            var settings = new AtherizSettings { SavePath = Path.Combine(gameDir, "save") };
            var draw = Path.Combine(gameDir, "web", "static", "atheriz_draw", "index.html");
            Directory.CreateDirectory(Path.GetDirectoryName(draw)!);
            File.WriteAllText(draw, "<html>old draw</html>");

            Assert.Equal(ReloadBuildDisposition.Reloaded, (await PluginReloader.ReloadLiveAsync(settings)).Disposition);
            Assert.Equal("<html></html>", File.ReadAllText(draw));
            Assert.Equal(ReloadBuildDisposition.UpToDate, (await PluginReloader.ReloadLiveAsync(settings)).Disposition);
        }
        finally
        {
            Directory.SetCurrentDirectory(previousDirectory);
            Environment.SetEnvironmentVariable("ATHERIZ_ROOT", previousRoot);
            Directory.Delete(root, true);
            Directory.Delete(gameDir, true);
        }
    }

    [Fact]
    public async Task EnsureWebclientDeployed_FreshBuildUpdatesStaleGameWithoutRebuilding()
    {
        var root = StageWebclientRoot("wcb_nonpm_", withDist: true);
        var gameDir = StageGameWeb("wcb_nonpm_game_");
        try
        {
            var staticRoot = Path.Combine(gameDir, "web", "static");
            var gamePage = Path.Combine(staticRoot, "webclient", "index.html");
            Directory.CreateDirectory(Path.GetDirectoryName(gamePage)!);
            File.WriteAllText(gamePage, "<html>old</html>");
            var landing = Path.Combine(gameDir, "web", "templates", "index.html");
            Directory.CreateDirectory(Path.GetDirectoryName(landing)!);
            File.WriteAllText(landing, "<html>custom landing</html>");
            var calls = 0;
            var result = await WebclientBuilder.EnsureWebclientDeployedAsync(
                root, Path.Combine(gameDir, "web"),
                runNpm: (_, _, _) => { calls++; return Task.FromResult((true, "")); });
            Assert.True(result.Ok);
            Assert.False(result.WasBuilt);
            Assert.Equal(0, calls);
            Assert.Equal("<html></html>", File.ReadAllText(gamePage));
            Assert.Equal(new byte[] { 1, 2, 3 }, File.ReadAllBytes(Path.Combine(staticRoot, "assets", "webclient-abc123.js")));
            Assert.Equal("<html>custom landing</html>", File.ReadAllText(landing));
        }
        finally { try { Directory.Delete(root, true); } catch { } try { Directory.Delete(gameDir, true); } catch { } }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task EnsureBuilt_ChecksOverlayBranchEvenWhenSourcesAreFresh(bool revisionChanged)
    {
        var root = StageWebclientRoot("wcb_overlay_", withDist: true);
        try
        {
            var wc = Path.Combine(root, "webclient");
            var dist = Path.Combine(wc, "dist");
            var scripts = Path.Combine(wc, "scripts");
            Directory.CreateDirectory(scripts);
            var syncScript = Path.Combine(scripts, "sync-xterm-overlay.mjs");
            File.WriteAllText(syncScript, "// sync");
            File.SetLastWriteTimeUtc(syncScript, DateTime.UtcNow.AddMinutes(-1));
            Directory.CreateDirectory(Path.Combine(wc, "node_modules"));
            var oldRevision = new string('a', 40);
            var tip = revisionChanged ? new string('b', 40) : oldRevision;
            var stamp = Path.Combine(dist, ".xterm-overlay-revision");
            File.WriteAllText(stamp, oldRevision);
            Assert.False(WebclientBuilder.DistIsStale(wc, out _));

            var result = await WebclientBuilder.EnsureBuiltAsync(wc, (_, args, _) =>
            {
                if (args is ["--version"]) return Task.FromResult((true, "10.9.8"));
                if (args is ["run", "--silent", "xterm:revision"]) return Task.FromResult((true, tip));
                Assert.Equal(new[] { "run", "build" }, args);
                File.WriteAllText(stamp, tip);
                return Task.FromResult((true, "built"));
            });

            Assert.True(result.Ok, result.Message);
            Assert.Equal(revisionChanged, result.WasBuilt);
            Assert.Equal(tip, File.ReadAllText(stamp));
        }
        finally { try { Directory.Delete(root, true); } catch { } }
    }

    [Fact]
    public async Task EnsureWebclientDeployed_StaleTree_RebuildsAndStages()
    {
        var root = StageWebclientRoot("wcb_stage_", withDist: false);
        var gameDir = StageGameWeb("wcb_stage_game_");
        try
        {
            var calls = new List<string>();
            var result = await WebclientBuilder.EnsureWebclientDeployedAsync(
                root, Path.Combine(gameDir, "web"),
                runNpm: (dir, args, _) =>
                {
                    calls.Add(string.Join(" ", args));
                    if (args is ["--version"]) return Task.FromResult((true, "10.9.8"));
                    // Fake what `npm run build` would emit: a fresh bundle.
                    var wc = Path.Combine(root, "webclient");
                    var assets = Path.Combine(wc, "dist", "assets");
                    Directory.CreateDirectory(assets);
                    File.WriteAllBytes(Path.Combine(assets, "webclient-newbundle.js"), [9, 9]);
                    var page = Path.Combine(wc, "dist", "webclient");
                    Directory.CreateDirectory(page);
                    File.WriteAllText(Path.Combine(page, "index.html"), "<html>new</html>");
                    File.WriteAllText(Path.Combine(wc, "dist", "index.html"), "<html>new</html>");
                    return Task.FromResult((true, "built"));
                });
            Assert.True(result.Ok);
            Assert.True(result.WasBuilt);
            Assert.Contains(calls, c => c == "--version");
            Assert.Contains(calls, c => c == "run build");
            Assert.True(File.Exists(Path.Combine(gameDir, "web", "static", "assets", "webclient-newbundle.js")));
            Assert.True(File.Exists(Path.Combine(gameDir, "web", "static", "webclient", "index.html")));
        }
        finally { try { Directory.Delete(root, true); } catch { } try { Directory.Delete(gameDir, true); } catch { } }
    }

    [Fact]
    public async Task EnsureWebclientDeployed_BuildFailure_ReturnsNotOk()
    {
        var root = StageWebclientRoot("wcb_fail_", withDist: false);
        var gameDir = StageGameWeb("wcb_fail_game_");
        try
        {
            var result = await WebclientBuilder.EnsureWebclientDeployedAsync(
                root, Path.Combine(gameDir, "web"),
                runNpm: (_, args, _) => Task.FromResult(args is ["--version"] ? (true, "10.9.8") : (false, "vite exploded")));
            Assert.False(result.Ok);
            Assert.Contains("vite exploded", result.Message);
        }
        finally { try { Directory.Delete(root, true); } catch { } try { Directory.Delete(gameDir, true); } catch { } }
    }

    [Fact]
    public async Task EnsureWebclientDeployed_MissingCheckout_SkipsCleanly()
    {
        var gameDir = StageGameWeb("wcb_nocheckout_game_");
        try
        {
            var result = await WebclientBuilder.EnsureWebclientDeployedAsync(
                Path.Combine(Path.GetTempPath(), "wcb_nope_" + Guid.NewGuid().ToString("N")),
                Path.Combine(gameDir, "web"));
            Assert.True(result.Ok);
            Assert.False(result.WasBuilt);
            Assert.Contains("no webclient checkout", result.Message);
        }
        finally { try { Directory.Delete(gameDir, true); } catch { } }
    }

    [Fact]
    public async Task BuildCoordinator_WebclientFailure_AbortsBeforeStop()
    {
        var gameDir = Path.Combine(Path.GetTempPath(), "wcb_coord_" + Guid.NewGuid().ToString("N"));
        var saveDir = Path.Combine(gameDir, "save");
        Directory.CreateDirectory(saveDir);
        try
        {
            var settings = new AtherizSettings { SavePath = saveDir, SecretPath = Path.Combine(gameDir, "secret") };
            var engineRoot = StageWebclientRoot("wcb_coord_eng_", withDist: true);
            try
            {
                var result = await BuildCoordinator.EnsureAllBuiltAsync(
                    settings,
                    engineRoot: engineRoot,
                    gameProjects: [],
                    engineBuild: (_, _) => Task.FromResult(true),
                    webclientBuild: (_, _, _) => Task.FromResult(
                        new WebclientBuilder.WebclientBuildResult(false, false, "Build failed: npm exploded")));
                Assert.False(result.Ok);
                Assert.Contains("npm exploded", result.Summary);
            }
            finally { try { Directory.Delete(engineRoot, true); } catch { } }
        }
        finally { try { Directory.Delete(gameDir, true); } catch { } }
    }

    [Fact]
    public async Task BuildCoordinator_NoWebclientCheckout_StaysOk()
    {
        var gameDir = Path.Combine(Path.GetTempPath(), "wcb_coordok_" + Guid.NewGuid().ToString("N"));
        var saveDir = Path.Combine(gameDir, "save");
        Directory.CreateDirectory(saveDir);
        try
        {
            var settings = new AtherizSettings { SavePath = saveDir, SecretPath = Path.Combine(gameDir, "secret") };
            var result = await BuildCoordinator.EnsureAllBuiltAsync(
                settings,
                engineRoot: Path.Combine(Path.GetTempPath(), "wcb_nope_" + Guid.NewGuid().ToString("N")),
                gameProjects: [],
                engineBuild: (_, _) => Task.FromResult(true));
            Assert.True(result.Ok);
            Assert.Contains("webclient", result.Summary, StringComparison.OrdinalIgnoreCase);
        }
        finally { try { Directory.Delete(gameDir, true); } catch { } }
    }
}
