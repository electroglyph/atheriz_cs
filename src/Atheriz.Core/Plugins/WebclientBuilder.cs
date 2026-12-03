using System.Diagnostics;
using System.Text;
using Atheriz.Core.Settings;

namespace Atheriz.Core.Plugins;

// Webclient build-first step for reset/restart (CLI and in-game verbs all
// funnel through BuildCoordinator). The C# builds never touched the browser
// bundle, so a webclient-only change sat unserved until someone rebuilt by
// hand: this step checks the sources and the overlay branch, then stages
// current bundles into each game independently of when they were built.
// A missing toolchain or webclient checkout skips with a loud summary note
// instead of aborting — the server stays restartable without node — but an
// attempted build that fails aborts the caller like any other build step.
public static class WebclientBuilder
{
    public sealed record WebclientBuildResult(bool Ok, bool WasBuilt, string Message)
    {
        /// <summary>Whether the game's served files were updated.</summary>
        public bool WasDeployed { get; init; }
    }

    internal static readonly TimeSpan NpmVersionTimeout = TimeSpan.FromSeconds(30);
    internal static readonly TimeSpan NpmRevisionTimeout = TimeSpan.FromMinutes(1);
    internal static readonly TimeSpan NpmInstallTimeout = TimeSpan.FromMinutes(10);
    internal static readonly TimeSpan NpmBuildTimeout = TimeSpan.FromMinutes(10);
    private const string OverlayRevisionFile = ".xterm-overlay-revision";
    private static readonly string[] DistEntries = ["index.html", Path.Combine("webclient", "index.html")];

    /// <summary>
    /// Runner seam: (workingDirectory, arguments, token) -> (ok, output).
    /// The default shells out to npm; tests inject a stub that fakes dist/.
    /// </summary>
    public delegate Task<(bool Ok, string Output)> NpmRunner(
        string workingDirectory, IReadOnlyList<string> args, CancellationToken cancellationToken);

    /// <summary>
    /// True when the webclient checkout exists at engineRoot/webclient.
    /// </summary>
    public static bool TryResolveWebclientRoot(string engineRoot, out string? webclientRoot)
    {
        webclientRoot = null;
        try
        {
            var candidate = Path.Combine(engineRoot, "webclient");
            if (File.Exists(Path.Combine(candidate, "package.json"))
                && Directory.Exists(Path.Combine(candidate, "src")))
            {
                webclientRoot = candidate;
                return true;
            }
        }
        catch { }
        return false;
    }

    /// <summary>
    /// The web folder in the running game's directory. When called outside
    /// that directory, fall back to a web folder beside the save folder.
    /// </summary>
    public static string? DeriveGameWebRoot(AtherizSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        try
        {
            var localWeb = Path.GetFullPath("web");
            if (Directory.Exists(localWeb)) return localWeb;
            var saveFull = Path.GetFullPath(settings.SavePath);
            var gameDir = Path.GetDirectoryName(saveFull);
            if (string.IsNullOrEmpty(gameDir)) return null;
            return Path.Combine(gameDir, "web");
        }
        catch { return null; }
    }

    /// <summary>
    /// True when dist/ is missing its bundles or any watched source is newer
    /// than the built entry bundles. Watched: src/**, public/**, configs and
    /// entry pages; node_modules and dist itself are never inputs.
    /// </summary>
    public static bool DistIsStale(string webclientRoot, out string reason)
    {
        reason = "";
        try
        {
            var dist = Path.Combine(webclientRoot, "dist");
            var assets = Path.Combine(dist, "assets");
            string[] terminalBundles = Directory.Exists(assets)
                ? Directory.GetFiles(assets, "webclient-*.js")
                : [];
            if (terminalBundles.Length == 0)
            {
                reason = "no built webclient bundle";
                return true;
            }
            if (DistEntries.Any(entry => !File.Exists(Path.Combine(dist, entry))))
            {
                reason = "missing built entry page";
                return true;
            }
            var bundleTime = terminalBundles.Concat(Directory.EnumerateFiles(assets, "draw-*.js"))
                .Min(File.GetLastWriteTimeUtc);
            string? newer = null;
            void Scan(string dir)
            {
                if (newer is not null || !Directory.Exists(dir)) return;
                foreach (var f in Directory.GetFiles(dir, "*", SearchOption.AllDirectories))
                {
                    var rel = Path.GetRelativePath(webclientRoot, f);
                    if (rel.StartsWith("node_modules", StringComparison.Ordinal)
                        || rel.StartsWith("dist", StringComparison.Ordinal)) continue;
                    if (File.GetLastWriteTimeUtc(f) > bundleTime)
                    {
                        newer = rel;
                        return;
                    }
                }
            }
            Scan(Path.Combine(webclientRoot, "src"));
            Scan(Path.Combine(webclientRoot, "public"));
            // Fonts ship verbatim into the bundle (content-hashed asset
            // names) and the static fonts/ copy: a font-only change must
            // read as stale, or the old glyphs keep serving.
            Scan(Path.Combine(webclientRoot, "fonts"));
            Scan(Path.Combine(webclientRoot, "scripts"));
            foreach (var name in new[] { "package.json", "package-lock.json", "vite.config.ts", "tsconfig.json", "tsconfig.tests.json", "index.html" })
            {
                if (newer is not null) break;
                var f = Path.Combine(webclientRoot, name);
                if (File.Exists(f) && File.GetLastWriteTimeUtc(f) > bundleTime) newer = name;
            }
            var entry = Path.Combine(webclientRoot, "webclient", "index.html");
            if (newer is null && File.Exists(entry) && File.GetLastWriteTimeUtc(entry) > bundleTime)
                newer = Path.Combine("webclient", "index.html");
            if (newer is not null)
            {
                reason = $"{newer} is newer than the built bundle";
                return true;
            }
        }
        catch { }
        return false;
    }

    /// <summary>
    /// Rebuilds the bundle when stale; no staging. Used by the explicit
    /// <c>deploy game</c> verb (which stages itself) and by
    /// <see cref="EnsureWebclientDeployedAsync"/>.
    /// </summary>
    public static async Task<WebclientBuildResult> EnsureBuiltAsync(
        string webclientRoot,
        NpmRunner? runNpm = null,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(webclientRoot) || !File.Exists(Path.Combine(webclientRoot, "package.json")))
            return new WebclientBuildResult(true, false, "webclient skipped: no webclient checkout");
        bool stale;
        string reason;
        try { stale = DistIsStale(webclientRoot, out reason); }
        catch (Exception ex) { return new WebclientBuildResult(false, false, $"Build failed: webclient staleness check failed: {ex.Message}"); }
        bool tracksOverlay = File.Exists(Path.Combine(webclientRoot, "scripts", "sync-xterm-overlay.mjs"));
        if (!stale && !tracksOverlay)
            return new WebclientBuildResult(true, false, "webclient up to date");
        var runner = runNpm ?? RunNpmAsync;
        using var versionCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        versionCts.CancelAfter(NpmVersionTimeout);
        var (versionOk, versionOut) = await runner(webclientRoot, ["--version"], versionCts.Token).ConfigureAwait(false);
        if (!versionOk)
            return new WebclientBuildResult(true, false,
                $"webclient skipped: npm not usable ({FirstLine(versionOut)}); serving existing bundle");
        if (tracksOverlay)
        {
            using var revisionCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            revisionCts.CancelAfter(NpmRevisionTimeout);
            var (revisionOk, output) = await runner(webclientRoot, ["run", "--silent", "xterm:revision"], revisionCts.Token).ConfigureAwait(false);
            var revision = output.Split('\n').Select(line => line.Trim())
                .LastOrDefault(line => line.Length == 40 && line.All(Uri.IsHexDigit));
            if (!revisionOk || revision is null)
                return new WebclientBuildResult(false, false, $"could not check the xterm.js overlay branch: {LastLines(output, 15)}");
            var stamp = Path.Combine(webclientRoot, "dist", OverlayRevisionFile);
            if (!stale && (!File.Exists(stamp) || File.ReadAllText(stamp).Trim() != revision))
            {
                stale = true;
                reason = "built xterm.js revision differs from the overlay branch";
            }
        }
        if (!stale)
            return new WebclientBuildResult(true, false, "webclient up to date");
        Console.Error.WriteLine($"Webclient bundle stale ({reason}); rebuilding...");
        if (InstallNeeded(webclientRoot))
        {
            Console.Error.WriteLine("Installing webclient dependencies...");
            using var installCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            installCts.CancelAfter(NpmInstallTimeout);
            var (installOk, installOut) = await runner(webclientRoot, ["install"], installCts.Token).ConfigureAwait(false);
            if (!installOk)
                return new WebclientBuildResult(false, false,
                    $"Build failed: npm install failed: {LastLines(installOut, 15)}");
        }
        using var buildCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        buildCts.CancelAfter(NpmBuildTimeout);
        var (buildOk, buildOut) = await runner(webclientRoot, ["run", "build"], buildCts.Token).ConfigureAwait(false);
        if (!buildOk)
            return new WebclientBuildResult(false, false,
                $"Build failed: webclient build failed: {LastLines(buildOut, 15)}");
        return new WebclientBuildResult(true, true, "webclient rebuilt");
    }

    /// <summary>
    /// Builds the webclient and stages it when the game has a stale copy.
    /// </summary>
    public static async Task<WebclientBuildResult> EnsureWebclientDeployedAsync(
        string engineRoot,
        string? gameWebRoot,
        NpmRunner? runNpm = null,
        CancellationToken cancellationToken = default)
    {
        if (!TryResolveWebclientRoot(engineRoot, out var webclientRoot) || webclientRoot is null)
            return new WebclientBuildResult(true, false, "webclient skipped: no webclient checkout");
        if (string.IsNullOrWhiteSpace(gameWebRoot) || !Directory.Exists(gameWebRoot))
            return new WebclientBuildResult(true, false, "webclient skipped: no game web folder");
        var built = await EnsureBuiltAsync(webclientRoot, runNpm, cancellationToken).ConfigureAwait(false);
        return StageGameIfNeeded(webclientRoot, gameWebRoot, built);
    }

    public static WebclientBuildResult StageGameIfNeeded(string webclientRoot, string gameWebRoot, WebclientBuildResult built)
    {
        if (!built.Ok) return built;
        var distRoot = Path.Combine(webclientRoot, "dist");
        var assets = Path.Combine(distRoot, "assets");
        var staticRoot = Path.Combine(gameWebRoot, "static");
        var gameAssets = Path.Combine(staticRoot, "assets");
        try
        {
            if (!Directory.Exists(assets) || DistEntries.Any(entry => !File.Exists(Path.Combine(distRoot, entry))))
            {
                // With no npm, a packaged install can still serve its shipped files.
                if (built.Message.StartsWith("webclient skipped:", StringComparison.Ordinal)) return built;
                return new WebclientBuildResult(false, built.WasBuilt, "webclient build output is incomplete");
            }
            if (!built.WasBuilt && EntryMatches(distRoot, "index.html", staticRoot, Path.Combine("atheriz_draw", "index.html"))
                && EntryMatches(distRoot, DistEntries[1], staticRoot, DistEntries[1])
                && Directory.EnumerateFiles(assets, "*", SearchOption.AllDirectories).All(file =>
                    File.Exists(Path.Combine(gameAssets, Path.GetRelativePath(assets, file))))
                && !ObsoleteAssets(assets, gameAssets).Any())
                return built;
            StageBundles(distRoot, Path.Combine(webclientRoot, "fonts"), staticRoot);
        }
        catch (Exception ex)
        {
            return new WebclientBuildResult(false, built.WasBuilt, $"webclient staging failed: {ex.Message}");
        }
        return built with
        {
            WasDeployed = true,
            Message = built.WasBuilt ? "webclient rebuilt and deployed" : $"{built.Message}; deployed existing build",
        };
    }

    private static bool EntryMatches(string sourceRoot, string source, string targetRoot, string target)
    {
        var targetPath = Path.Combine(targetRoot, target);
        return File.Exists(targetPath) && File.ReadAllText(Path.Combine(sourceRoot, source)) == File.ReadAllText(targetPath);
    }

    private static bool InstallNeeded(string webclientRoot)
    {
        try
        {
            var modules = Path.Combine(webclientRoot, "node_modules");
            if (!Directory.Exists(modules)) return true;
            var modulesTime = Directory.GetLastWriteTimeUtc(modules);
            foreach (var name in new[] { "package.json", "package-lock.json" })
            {
                var f = Path.Combine(webclientRoot, name);
                if (File.Exists(f) && File.GetLastWriteTimeUtc(f) > modulesTime) return true;
            }
        }
        catch { return true; }
        return false;
    }

    // Staging mirrors Atheriz.Server.Deployment.WebDeployer.StageDist minus
    // the landing-template sync (an explicit-deploy concern: restart must
    // never overwrite a game's customized landing page). Keep the file sets
    // identical — a bundle the deploy verb would not stage is a bundle the
    // game cannot serve.
    public static void StageBundles(string distRoot, string? fontsDir, string staticRoot)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(distRoot);
        ArgumentException.ThrowIfNullOrWhiteSpace(staticRoot);
        var assets = Path.Combine(distRoot, "assets");
        var gameAssets = Path.Combine(staticRoot, "assets");
        CopyTree(assets, gameAssets);
        if (fontsDir is not null && Directory.Exists(fontsDir))
            CopyTree(fontsDir, Path.Combine(staticRoot, "fonts"));
        ReplaceEntry(
            Path.Combine(distRoot, "webclient", "index.html"),
            Path.Combine(staticRoot, "webclient", "index.html"));
        ReplaceEntry(
            Path.Combine(distRoot, "index.html"),
            Path.Combine(staticRoot, "atheriz_draw", "index.html"));
        var serverlog = Directory.GetFiles(assets, "serverlog-*.js").Order().ToArray();
        if (serverlog.Length > 0)
            CopyFile(serverlog[0], Path.Combine(gameAssets, "serverlog.js"));
        var chafaSrc = Path.Combine(distRoot, "chafa.wasm");
        if (File.Exists(chafaSrc))
        {
            CopyFile(chafaSrc, Path.Combine(staticRoot, "chafa.wasm"));
        }
        else if (!File.Exists(Path.Combine(staticRoot, "chafa.wasm")))
        {
            var candidates = Directory.GetFiles(assets, "chafa*.wasm").Order().ToArray();
            if (candidates.Length > 0)
                CopyFile(candidates[0], Path.Combine(staticRoot, "chafa.wasm"));
        }
        var gfontsSrc = Path.Combine(distRoot, "gfonts");
        if (Directory.Exists(gfontsSrc))
            CopyTree(gfontsSrc, Path.Combine(staticRoot, "gfonts"));

        // Remove old bundles after publishing the entry pages that point to the new ones.
        foreach (var file in ObsoleteAssets(assets, gameAssets))
            File.Delete(file);
    }

    private static IEnumerable<string> ObsoleteAssets(string assets, string gameAssets)
    {
        var directory = new DirectoryInfo(gameAssets);
        if (!directory.Exists || directory.Attributes.HasFlag(FileAttributes.ReparsePoint))
            return [];

        var options = new EnumerationOptions
        {
            RecurseSubdirectories = true,
            AttributesToSkip = FileAttributes.ReparsePoint,
            IgnoreInaccessible = false,
        };
        return Directory.EnumerateFiles(gameAssets, "*", options)
            .Where(file =>
            {
                var relativePath = Path.GetRelativePath(gameAssets, file);
                return !relativePath.Equals("serverlog.js", StringComparison.OrdinalIgnoreCase)
                    && !File.Exists(Path.Combine(assets, relativePath));
            });
    }

    private static void ReplaceEntry(string source, string destination)
    {
        var pending = $"{destination}.{Guid.NewGuid():N}.tmp";
        try
        {
            CopyFile(source, pending);
            File.Move(pending, destination, overwrite: true);
        }
        finally
        {
            File.Delete(pending);
        }
    }

    private static void CopyTree(string source, string destination)
    {
        if (!Directory.Exists(source))
            throw new FileNotFoundException($"Missing build directory: {source}");
        Directory.CreateDirectory(destination);
        foreach (var file in Directory.GetFiles(source, "*", SearchOption.AllDirectories))
        {
            var dest = Path.Combine(destination, Path.GetRelativePath(source, file));
            Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
            File.Copy(file, dest, overwrite: true);
        }
    }

    private static void CopyFile(string source, string destination)
    {
        if (!File.Exists(source))
            throw new FileNotFoundException($"Missing build file: {source}");
        Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
        File.Copy(source, destination, overwrite: true);
    }

    private static string FirstLine(string output)
    {
        foreach (var line in output.Split('\n'))
        {
            var trimmed = line.Trim();
            if (trimmed.Length > 0) return trimmed;
        }
        return "no output";
    }

    private static string LastLines(string output, int count)
    {
        var lines = output.Split('\n').Where(l => !string.IsNullOrWhiteSpace(l)).ToArray();
        return string.Join('\n', lines.Skip(Math.Max(0, lines.Length - count)));
    }

    // Windows launches the npm command script through cmd.exe.
    internal static async Task<(bool Ok, string Output)> RunNpmAsync(
        string workingDirectory, IReadOnlyList<string> args, CancellationToken cancellationToken)
    {
        var output = new StringBuilder();
        var windows = OperatingSystem.IsWindows();
        var startInfo = new ProcessStartInfo(windows ? "cmd.exe" : "npm")
        {
            WorkingDirectory = workingDirectory,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        if (windows)
        {
            startInfo.ArgumentList.Add("/d");
            startInfo.ArgumentList.Add("/c");
            startInfo.ArgumentList.Add("npm");
        }
        foreach (var arg in args) startInfo.ArgumentList.Add(arg);
        using var process = new Process { StartInfo = startInfo };
        void Capture(object sender, DataReceivedEventArgs e)
        {
            if (e.Data is null) return;
            lock (output) output.AppendLine(e.Data);
        }
        process.OutputDataReceived += Capture;
        process.ErrorDataReceived += Capture;
        try
        {
            if (!process.Start()) return (false, "npm not found on PATH");
        }
        catch (System.ComponentModel.Win32Exception ex)
        {
            return (false, ex.Message);
        }
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();
        try
        {
            await process.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            try { process.Kill(entireProcessTree: true); } catch { }
            lock (output) return (false, output + "\ntimed out");
        }
        return (process.ExitCode == 0, output.ToString());
    }
}
