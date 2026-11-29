namespace Atheriz.Server.Deployment;

// C# port of webclient/deploy.py (deleted): builds the webclient bundle
// when its sources are newer than dist/, stages it into a game web/static
// dir, and syncs the engine landing template into the game web dir.
// All roots are explicit parameters (never CWD-sniffed) so tests drive
// the real logic against temp dirs; the CLI verb resolves them.
public static class WebDeployer
{
    // Game deploy entry point. Returns a process exit code; expected
    // failures (missing dist/template, failed build) print to err and
    // return 1, so the CLI contract is exit 0/nonzero plus stderr, no
    // stack traces.
    public static async Task<int> DeployGameAsync(
        string distRoot, string? fontsDir, string engineTemplateFile,
        string gameWebRoot, bool clean, TextWriter log, TextWriter err,
        Atheriz.Core.Plugins.WebclientBuilder.NpmRunner? runNpm = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(distRoot);
        ArgumentException.ThrowIfNullOrWhiteSpace(engineTemplateFile);
        ArgumentException.ThrowIfNullOrWhiteSpace(gameWebRoot);
        ArgumentNullException.ThrowIfNull(log);
        ArgumentNullException.ThrowIfNull(err);
        // Build-first, like restart/reset: the per-game build.sh scripts
        // delegate here, so a webclient edit followed by ./build.sh must
        // be served, not silently skipped as stale dist/.
        if (TryResolveWebclientRoot(distRoot, out var webclientRoot) && webclientRoot is not null)
        {
            var built = await Atheriz.Core.Plugins.WebclientBuilder.EnsureBuiltAsync(
                webclientRoot, runNpm, cancellationToken).ConfigureAwait(false);
            log.WriteLine($"Webclient: {built.Message.ToLowerInvariant()}.");
            if (!built.Ok)
            {
                err.WriteLine(built.Message);
                return 1;
            }
        }
        if (!Directory.Exists(distRoot))
        {
            err.WriteLine($"Build output not found at {distRoot}; run `npm run build` first in webclient/");
            return 1;
        }
        // Pre-flight before touching the live site: every required input
        // must be present before the old output is cleaned, so a partial
        // dist or a missing template aborts with the working deployment
        // still in place instead of deleting good files first. The missing
        // messages match the staging errors below (now unreachable for
        // these inputs).
        if (!File.Exists(engineTemplateFile))
        {
            err.WriteLine($"Engine landing template not found at {engineTemplateFile}");
            return 1;
        }
        var missing = MissingStageInput(distRoot);
        if (missing is not null)
        {
            err.WriteLine($"error: {missing}");
            return 1;
        }
        var staticRoot = Path.Combine(gameWebRoot, "static");
        var landing = Path.Combine(Path.GetFullPath(gameWebRoot), "templates", "index.html");
        var pendingLanding = landing + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            if (Directory.Exists(landing))
                throw new IOException($"Landing template destination is a directory: {landing}");
            CopyFile(engineTemplateFile, pendingLanding);
            Directory.CreateDirectory(staticRoot);
            if (clean)
                CleanGeneratedOutput(staticRoot);
            StageDist(distRoot, fontsDir, staticRoot, log);
            File.Move(pendingLanding, landing, overwrite: true);
            log.WriteLine($"  landing:  {landing}");
        }
        catch (Exception ex)
        {
            err.WriteLine($"error: {ex.Message}");
            return 1;
        }
        finally
        {
            try { File.Delete(pendingLanding); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
        return 0;
    }

    // Required staging inputs: everything StageDist copies unconditionally.
    // Returns the staging error text for the first missing input, or null
    // when staging can proceed.
    internal static string? MissingStageInput(string distRoot)
    {
        if (!Directory.Exists(Path.Combine(distRoot, "assets")))
            return $"Missing build directory: {Path.Combine(distRoot, "assets")}";
        var webclientIndex = Path.Combine(distRoot, "webclient", "index.html");
        if (!File.Exists(webclientIndex))
            return $"Missing build file: {webclientIndex}";
        var drawIndex = Path.Combine(distRoot, "index.html");
        if (!File.Exists(drawIndex))
            return $"Missing build file: {drawIndex}";
        return null;
    }

    // The webclient checkout behind a dist/ dir: dist's parent when it
    // looks like <checkout>/dist with a package.json. Test doubles (bare
    // temp dirs) resolve to null and keep the old stage-only behavior.
    internal static bool TryResolveWebclientRoot(string distRoot, out string? webclientRoot)
    {
        webclientRoot = null;
        try
        {
            if (!string.Equals(Path.GetFileName(Path.GetFullPath(distRoot)), "dist", StringComparison.Ordinal))
                return false;
            var parent = Path.GetDirectoryName(Path.GetFullPath(distRoot));
            if (parent is not null && File.Exists(Path.Combine(parent, "package.json")))
            {
                webclientRoot = parent;
                return true;
            }
        }
        catch { }
        return false;
    }

    // Remove only paths owned by the build, never arbitrary game assets.
    // The game deploy preserves a legacy webclient/ tree and refreshes
    // just its entry page (deploy.py's dead package target used to wipe
    // the whole tree; nothing invokes that target anymore).
    public static void CleanGeneratedOutput(string staticRoot)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(staticRoot);
        foreach (var rel in new[] {"assets", "atheriz_draw", "chafa.wasm", "gfonts"})
            RemovePath(Path.Combine(staticRoot, rel));
        RemovePath(Path.Combine(staticRoot, "webclient", "index.html"));
    }

    // Stage one built dist/ over the game static dir. Files absent from
    // this build (e.g. gfonts when public/gfonts is missing) leave any
    // previously staged copy in place.
    public static void StageDist(string distRoot, string? fontsDir, string staticRoot, TextWriter log)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(distRoot);
        ArgumentException.ThrowIfNullOrWhiteSpace(staticRoot);
        ArgumentNullException.ThrowIfNull(log);
        CopyTree(Path.Combine(distRoot, "assets"), Path.Combine(staticRoot, "assets"));
        if (fontsDir is not null && Directory.Exists(fontsDir))
            CopyTree(fontsDir, Path.Combine(staticRoot, "fonts"));
        CopyFile(
            Path.Combine(distRoot, "webclient", "index.html"),
            Path.Combine(staticRoot, "webclient", "index.html"));
        CopyFile(
            Path.Combine(distRoot, "index.html"),
            Path.Combine(staticRoot, "atheriz_draw", "index.html"));
        // Stable server-log viewer name for the landing page (hashed names
        // change per build). It lives next to its hashed chunk neighbors
        // so their relative imports keep resolving.
        var serverlog = Directory.GetFiles(Path.Combine(distRoot, "assets"), "serverlog-*.js").Order().ToArray();
        if (serverlog.Length > 0)
            CopyFile(serverlog[0], Path.Combine(staticRoot, "assets", "serverlog.js"));
        var chafaSrc = Path.Combine(distRoot, "chafa.wasm");
        if (File.Exists(chafaSrc))
        {
            CopyFile(chafaSrc, Path.Combine(staticRoot, "chafa.wasm"));
        }
        else if (!File.Exists(Path.Combine(staticRoot, "chafa.wasm")))
        {
            var candidates = Directory.GetFiles(Path.Combine(distRoot, "assets"), "chafa*.wasm").Order().ToArray();
            if (candidates.Length > 0)
                CopyFile(candidates[0], Path.Combine(staticRoot, "chafa.wasm"));
        }
        var gfontsSrc = Path.Combine(distRoot, "gfonts");
        if (Directory.Exists(gfontsSrc))
            CopyTree(gfontsSrc, Path.Combine(staticRoot, "gfonts"));

        log.WriteLine($"Deployed frontend artifacts to {staticRoot}");
        log.WriteLine($"  webclient: {Path.Combine(staticRoot, "webclient", "index.html")}");
        log.WriteLine($"  draw:     {Path.Combine(staticRoot, "atheriz_draw", "index.html")}");
        log.WriteLine($"  serverlog:{Path.Combine(staticRoot, "assets", "serverlog.js")}");
    }

    // Games keep their own web/templates/index.html copy (seeded at `new`
    // time and winning over the shipped one at runtime), so without this
    // step a redeploy updates the JS bundles but never the landing page
    // itself. Deploy is an explicit operator action, so overwrite.
    public static void SyncLandingTemplate(string engineTemplateFile, string gameWebRoot, TextWriter log)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(engineTemplateFile);
        ArgumentException.ThrowIfNullOrWhiteSpace(gameWebRoot);
        ArgumentNullException.ThrowIfNull(log);
        var dest = Path.Combine(Path.GetFullPath(gameWebRoot), "templates", "index.html");
        CopyFile(engineTemplateFile, dest);
        log.WriteLine($"  landing:  {dest}");
    }

    // Engine checkout root for resolving webclient/dist and the landing
    // template: ATHERIZ_ROOT wins, else walk up from the game folder (and
    // the install dir) for the server project. Null when unresolvable —
    // the caller reports it, never a bare guess.
    public static string? FindEngineRoot()
    {
        var env = Environment.GetEnvironmentVariable("ATHERIZ_ROOT");
        if (!string.IsNullOrWhiteSpace(env) && Directory.Exists(env))
            return Path.GetFullPath(env);
        foreach (var start in new[] {Directory.GetCurrentDirectory(), AppContext.BaseDirectory})
        {
            var dir = new DirectoryInfo(Path.GetFullPath(start));
            for (int i = 0; i < 10 && dir is not null; i++, dir = dir.Parent)
            {
                if (File.Exists(Path.Combine(dir.FullName, "src", "Atheriz.Server", "Atheriz.Server.csproj")))
                    return dir.FullName;
            }
        }
        return null;
    }

    private static void RemovePath(string path)
    {
        if (Directory.Exists(path))
            Directory.Delete(path, true);
        else if (File.Exists(path))
            File.Delete(path);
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
}
