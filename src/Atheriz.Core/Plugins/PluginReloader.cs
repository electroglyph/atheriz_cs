using Atheriz.Core.Concurrency;
using Atheriz.Core.Settings;

namespace Atheriz.Core.Plugins;

public static class PluginReloader
{
    public static readonly HashSet<string> ExcludedAssemblies = new(StringComparer.OrdinalIgnoreCase)
    { "Microsoft.*", "System.*", "Atheriz.Core", "netstandard", "xunit.*" };
    // Guards cooperative mutation through the helpers below. Raw writes
    // straight to the field still work (back-compat) but race readers;
    // the reader retries those, while helper-driven writes never tear.
    private static readonly Lock _excludedLock = new();
    // The build check and live reload share a gate, separate from checkpoint writes.
    private sealed class ReentrantSkipGate
    {
        private readonly SemaphoreSlim _sem = new(1, 1);
        private readonly System.Threading.AsyncLocal<int> _recursion = new();

        // A gateway reservation spans independent input callbacks. It must
        // not grant reentrant access to work queued by the pipe reader.
        public bool Reserve() => _sem.Wait(0);

        public bool TryEnter()
        {
            if (_recursion.Value > 0) { _recursion.Value++; return true; }
            if (!_sem.Wait(0)) return false;
            _recursion.Value = 1;
            return true;
        }

        public void Exit()
        {
            if (_recursion.Value > 1) { _recursion.Value--; return; }
            _recursion.Value = 0;
            try { _sem.Release(); } catch (Exception logEx) { AtherizLogger.LogDebug($"Suppressed PluginReloader.ExitGate: {logEx.Message}", "PluginReloader"); }
        }
    }

    private static readonly ReentrantSkipGate _gate = new();
    internal static bool ReserveForRestart() => _gate.Reserve();

    private static bool TryEnterGate() => _gate.TryEnter();
    internal static void ExitGate() => _gate.Exit();
    // Stamps of game-host outputs this process already reported as
    // restart-required (full path → mtime + length). A repeat check with
    // identical stamps is a no-op instead of a second restart demand: the
    // operator was already told, and nothing changed since. Length rides
    // along because coarse filesystems (FAT/exFAT 2s ticks) can stamp a
    // rebuild with an unchanged mtime.
    private static readonly Dictionary<string, (DateTime Mtime, long Length)> _reportedStamps = new(PluginBuilder.PathComparer);
    private static readonly Lock _stampsLock = new();
    // The process boot time (UTC). A game-host dll newer than the boot ran
    // through a build this process never loaded — including builds done
    // out-of-band (./build.sh, launcher pre-builds) — so the honest answer
    // is restart-required even when nothing is stale right now. Unknown
    // boot time reads as "nothing is newer", never as "everything is".
    private static DateTime BootTimeUtc()
    {
        try { return System.Diagnostics.Process.GetCurrentProcess().StartTime.ToUniversalTime(); }
        catch { return DateTime.MaxValue; }
    }
    private static (DateTime Mtime, long Length) DllStamp(string dll)
    {
        try { return (File.GetLastWriteTimeUtc(dll), PluginBuilder.FileLengthOrNegative(dll)); }
        catch { return (DateTime.MinValue, -1); }
    }
    private static List<string> CurrentOutputs(AtherizSettings settings)
    {
        var dlls = new List<string>();
        foreach (var csproj in PluginBuilder.FindBuildProjects(settings))
        {
            if (IsExcludedAssembly(csproj)) continue;
            string? dll;
            try { dll = PluginBuilder.BuiltDllPath(csproj); }
            catch (Exception ex) { Suppress("CurrentOutputs", ex); continue; }
            if (dll is not null && File.Exists(dll) && !dlls.Contains(dll, PluginBuilder.PathComparer))
                dlls.Add(Path.GetFullPath(dll));
        }
        return dlls;
    }
    private static void RecordReported(IReadOnlyList<string> dlls)
    {
        try
        {
            lock (_stampsLock)
                foreach (var dll in dlls)
                    _reportedStamps[dll] = DllStamp(dll);
        }
        catch (Exception ex) { Suppress("RecordReported", ex); }
    }
    // True when every output matches what this process already reported.
    // An empty output set is never "already reported": with no game-host
    // projects there is nothing to restart for, decided by the caller.
    private static bool StampsMatchReported(IReadOnlyList<string> dlls)
    {
        if (dlls.Count == 0) return false;
        try
        {
            lock (_stampsLock)
            {
                foreach (var dll in dlls)
                {
                    if (!_reportedStamps.TryGetValue(dll, out var stamp)) return false;
                    if (DllStamp(dll) != stamp) return false;
                }
                return true;
            }
        }
        catch (Exception ex) { Suppress("StampsMatchReported", ex); return false; }
    }
    // Shared exclusion check: exact filename match only.
    // Never substring-match the full path — "MySystem.Game.dll" must not match "System.*".
    // The set is public mutable (game code may add entries) and reloaded
    // while scans run on other threads, so a live enumeration can throw
    // mid-scan. Cooperative writers use the helpers below (locked);
    // the copy here is taken under the same lock, and a bounded retry
    // covers legacy raw-field writes landing mid-copy.
    public static void AddExcludedAssembly(string pattern)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(pattern);
        lock (_excludedLock) ExcludedAssemblies.Add(pattern);
    }
    public static bool RemoveExcludedAssembly(string pattern)
    {
        lock (_excludedLock) return ExcludedAssemblies.Remove(pattern);
    }
    internal static bool IsExcludedAssembly(string p)
    {
        var n = Path.GetFileNameWithoutExtension(p) ?? "";
        string[] snapshot = [];
        for (int attempt = 0; ; attempt++)
        {
            try
            {
                lock (_excludedLock) snapshot = [.. ExcludedAssemblies];
                break;
            }
            // Any corruption shape from an unsynchronized legacy raw-write
            // racing the copy (InvalidOperationException, ArgumentException
            // from a torn count, ...): the copy is side-effect-free, so a
            // bounded retry on any failure is safe. Cooperative writers use
            // the locked helpers and never trip this.
            catch (Exception) when (attempt < 64)
            {
                continue;
            }
        }
        foreach (var pat in snapshot)
        {
            // Null-tolerant: an unsynchronized legacy raw-write racing
            // the copy can corrupt the set's buckets so the snapshot yields a
            // null slot — skip it instead of throwing. Cooperative writers use
            // the locked helpers above and never plant nulls.
            if (pat is null) continue;
            if (pat.EndsWith(".*", StringComparison.Ordinal))
            { var pre = pat[..^2]; if (n.StartsWith(pre, StringComparison.OrdinalIgnoreCase)) return true; }
            else if (string.Equals(n, pat, StringComparison.OrdinalIgnoreCase)) return true;
        }
        return false;
    }
    // Shared suppressed-log helper: the op string is preserved verbatim so
    // the emitted text stays byte-identical to the inlined LogDebug calls.
    private static void Suppress(string op, Exception ex) => AtherizLogger.LogDebug($"Suppressed PluginReloader.{op}: {ex.Message}", "PluginReloader");
// Game project discovery: look for already-built dlls near CWD / SavePath parent.
// Discovery itself never builds: boot must never shell a compiler (a
// dropped-in .csproj must not trigger compilation there). The build-first
// reload rebuilds stale projects before discovering.
    // Game-source staleness rules live in PluginBuilder (shared with the
    // build-first reload); discovery below only consumes them.
    public static int DiscoverGameAssembly(AtherizSettings settings, List<string> outList)
    {
        int added = 0;
        var searchDirs = PluginBuilder.GameSearchDirectories(settings);
        foreach (var dir in searchDirs)
        {
            string[] csprojs;
            try { csprojs = Directory.GetFiles(dir, "*.csproj", PluginBuilder.TopOnlyFiles); } catch { continue; }
            foreach (var csproj in csprojs)
            {
                // skip server/core/template themselves, and never test projects
                if (!PluginBuilder.IsGameProjectFile(csproj)) continue;
                var name = Path.GetFileNameWithoutExtension(csproj);
                // Already-built dll only: a stale or missing dll is skipped
                // here (boot stays build-free); the build-first reload
                // rebuilds before discovering, so it never sees one.
                var dll = PluginBuilder.BuiltDllPath(csproj);
                if (dll is null)
                {
                    var missing = $"[HotReload] Skipping {name}: no built dll (rebuild the game project, then reload).";
                    AtherizLogger.LogWarning(missing, "PluginReloader");
                    continue;
                }
                if (PluginBuilder.DllNeedsBuild(csproj, out var reason))
                {
                    var message = $"[HotReload] Skipping {name}: {reason} (rebuild the game project, then reload).";
                    AtherizLogger.LogWarning(message, "PluginReloader");
                    continue;
                }
                if (dll is not null && File.Exists(dll) && !outList.Contains(dll, PluginBuilder.PathComparer) && !IsExcludedAssembly(dll))
                {
                    outList.Add(dll);
                    added++;
                    AtherizLogger.LogInformation($"Discovered game assembly {Path.GetFileName(dll)}", "PluginReloader");
                }
            }
        }
        return added;
    }

    /// <summary>
    /// True when one of the game search directories holds a game project: any
    /// top-level <c>*.csproj</c> that is not the server, the engine, or the
    /// template. Such a folder expects its own world, not the template world.
    /// </summary>
    public static bool HasGameProject(AtherizSettings settings, out string? projectName)
    {
        ArgumentNullException.ThrowIfNull(settings);
        foreach (var dir in PluginBuilder.GameSearchDirectories(settings))
        {
            string[] csprojs;
            try { csprojs = Directory.GetFiles(dir, "*.csproj", PluginBuilder.TopOnlyFiles); }
            catch { continue; }
            foreach (var csproj in csprojs)
            {
                if (!PluginBuilder.IsGameProjectFile(csproj)) continue;
                projectName = Path.GetFileNameWithoutExtension(csproj);
                return true;
            }
        }
        projectName = null;
        return false;
    }

    /// <summary>
    /// True when a reset of this folder can rebuild the game's own world: either
    /// it holds no game project (the template world is the intended one), or a
    /// built game assembly is discoverable. False means a reset would delete the
    /// world and silently recreate it from the engine template.
    /// </summary>
    public static bool WorldCanBeRebuilt(AtherizSettings settings, out string? gameProject)
    {
        if (!HasGameProject(settings, out gameProject)) return true;
        var assemblies = new List<string>();
        DiscoverGameAssembly(settings, assemblies);
        return assemblies.Count > 0;
    }

    /// <summary>Registers built game libraries and constructs their world setup before reset.</summary>
    public static IGameSetup? DiscoverResetSetup(AtherizSettings settings)
    {
        List<string> assemblies = [];
        DiscoverGameAssembly(settings, assemblies);
        IGameSetup? setup = null;
        foreach (var path in assemblies)
            setup = LiveGameModule.CreateResetSetup(path) ?? setup;
        return setup;
    }

    // Restart-only reload without building: reports whether the tree is
    // up-to-date or a rebuild plus an explicit restart is required. Never
    // swaps live types, clears ticks, or drops connections: the world is
    // untouched whatever the answer.
    public static Task<string> ReloadGameLogicAsync(AsyncTicker ticker, AsyncThreadPool pool, AtherizSettings settings)
    {
        settings ??= AtherizSettings.Global;
        ticker ??= GlobalServices.GetAsyncTicker();
        pool ??= GlobalServices.GetAsyncThreadPool();
        return Task.FromResult(CheckStaleness(settings));
    }
    public static Task<string> ReloadGameLogicAsync(AsyncTicker ticker, AtherizSettings settings)
        => ReloadGameLogicAsync(ticker, GlobalServices.GetAsyncThreadPool(), settings);
    public static Task<string> ReloadGameLogicAsync(AtherizSettings settings)
        => ReloadGameLogicAsync(GlobalServices.GetAsyncTicker(), GlobalServices.GetAsyncThreadPool(), settings);

    private static string CheckStaleness(AtherizSettings settings)
    {
        if (!TryEnterGate()) return "Reload already in progress; skipping.";
        try
        {
            var stale = new List<string>();
            foreach (var csproj in PluginBuilder.FindBuildProjects(settings))
            {
                if (IsExcludedAssembly(csproj)) continue;
                bool isStale;
                try { isStale = PluginBuilder.DllNeedsBuild(csproj, out _); }
                catch (Exception ex) { Suppress("CheckStaleness", ex); continue; }
                if (isStale) stale.Add(Path.GetFileName(csproj));
            }
            if (stale.Count != 0)
            {
                var rebuild = $"Restart required: {string.Join(", ", stale)} changed; rebuild and restart the server to load it. Live code untouched.";
                AtherizLogger.LogInformation($"[HotReload] {rebuild}", "PluginReloader");
                return rebuild;
            }
            var dlls = CurrentOutputs(settings);
            if (dlls.Count != 0 && !StampsMatchReported(dlls))
            {
                var boot = BootTimeUtc();
                bool newer = false;
                foreach (var dll in dlls)
                {
                    try { if (File.GetLastWriteTimeUtc(dll) > boot) { newer = true; break; } }
                    catch (Exception ex) { Suppress("CheckStaleness", ex); }
                }
                if (newer)
                {
                    const string baseMsg = "Restart required: game code was rebuilt; restart the server to load it. Live code untouched.";
                    RecordReported(dlls);
                    AtherizLogger.LogInformation($"[HotReload] {baseMsg}", "PluginReloader");
                    return baseMsg;
                }
            }
            const string noop = "Reload not needed; already up to date.";
            AtherizLogger.LogInformation($"[HotReload] {noop}", "PluginReloader");
            return noop;
        }
        finally { ExitGate(); }
    }

    public static Task<ReloadBuildResult> ReloadLiveAsync(AtherizSettings settings, CancellationToken cancellationToken = default)
        => ReloadLiveAsync(settings, null, cancellationToken);

    internal static Task<ReloadBuildResult> ReloadLiveAsync(AtherizSettings settings, CancellationToken cancellationToken,
        Action<string> progress) => ReloadLiveAsync(settings, null, cancellationToken, progress);

    private static async Task<ReloadBuildResult> ReloadLiveAsync(AtherizSettings settings,
        Func<string, CancellationToken, Task<bool>>? build, CancellationToken cancellationToken, Action<string>? progress = null)
    {
        if (!TryEnterGate()) return new(ReloadBuildDisposition.Busy, "Reload already in progress; skipping.");
        try
        {
            progress?.Invoke("Checking the server build...");
            EngineBuilder.TryResolveEngineRoot(out var engineRoot);
            var engine = await EngineBuilder.EnsureEngineBuiltAsync(engineRoot, cancellationToken: cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            if (!engine.Ok) return new(ReloadBuildDisposition.Failure, engine.Message);
            var outputs = new List<string>();
            foreach (var project in PluginBuilder.FindGameProjects(settings))
            {
                if (IsExcludedAssembly(project)) continue;
                cancellationToken.ThrowIfCancellationRequested();
                // Let MSBuild track its inputs, including removed files and project
                // references. Windows locks the original DLL mapped by the typed host.
                var directory = Path.GetDirectoryName(Path.GetFullPath(project))!;
                var staging = build is null && OperatingSystem.IsWindows()
                    ? Path.Combine(directory, "obj", "reload", Path.GetFileNameWithoutExtension(project))
                    : null;
                progress?.Invoke($"Building {Path.GetFileName(project)}...");
                var succeeded = build is null
                    ? await PluginBuilder.BuildAsync(project, cancellationToken, null, staging).ConfigureAwait(false)
                    : !PluginBuilder.DllNeedsBuild(project, out _) || await build(project, cancellationToken).ConfigureAwait(false);
                if (!succeeded)
                    return new(ReloadBuildDisposition.Failure, $"Reload aborted: build failed ({Path.GetFileName(project)}). Live code untouched.");
                var output = staging is null ? PluginBuilder.BuiltDllPath(project)
                    : Path.Combine(staging, Path.GetFileNameWithoutExtension(project) + ".dll");
                if (output is null || !File.Exists(output)) throw new IOException($"Missing build output for {project}.");
                outputs.Add(output);
            }
            var modules = outputs.Concat(PluginBuilder.FindDroppedPlugins(settings)).Distinct(PluginBuilder.PathComparer).ToList();
            var core = typeof(PluginReloader).Assembly;
            var required = modules.Select(LiveGameModule.RequiredCoreVersion).Max();
            var running = core.GetName().Version;
            foreach (var host in PluginBuilder.FindGameHostProjects(settings))
            {
                progress?.Invoke($"Building {Path.GetFileName(host)}...");
                if (!await PluginBuilder.BuildAsync(host, cancellationToken).ConfigureAwait(false))
                    return new(ReloadBuildDisposition.Failure, $"Reload aborted: build failed ({Path.GetFileName(host)}).");
            }
            progress?.Invoke("Checking webclient assets...");
            var webclient = await BuildCoordinator.EnsureGameWebclientBuiltAsync(settings, engineRoot, cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            if (!webclient.Ok)
                return new(ReloadBuildDisposition.Failure, $"Reload aborted: {webclient.Message}. Live code untouched.");
            var webMessage = $" Webclient: {webclient.Message}.";
            if (required > running)
                return new(ReloadBuildDisposition.RestartRequired,
                    $"Game code requires Atheriz.Core {required}. The server is still running {running}. Use restart to activate the newer engine.{webMessage}");
            progress?.Invoke("Applying game code...");
            var count = 0;
            foreach (var output in modules)
                if (LiveGameModule.Apply(output)) count++;
            if (count > 0) StartStop.NotifyGameReload();
            var disposition = count > 0 || webclient.WasDeployed ? ReloadBuildDisposition.Reloaded : ReloadBuildDisposition.UpToDate;
            var gameMessage = count == 0 ? "Game code is already up to date." : $"Reloaded {count} game module(s).";
            var result = new ReloadBuildResult(disposition, gameMessage + webMessage);
            AtherizLogger.LogInformation(result.Message, "PluginReloader");
            return result;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            AtherizLogger.LogError($"Game reload failed: {ex}");
            return new(ReloadBuildDisposition.Failure, $"Reload failed: {ex.GetBaseException().Message}");
        }
        finally { ExitGate(); }
    }

    /// <summary>Checks game outputs and builds stale projects before deciding whether a restart is needed.</summary>
    public static Task<ReloadBuildResult> CheckReloadBuildAsync(AtherizSettings settings, CancellationToken cancellationToken = default)
        => CheckReloadBuildAsync(settings, static (project, ct) => PluginBuilder.BuildAsync(project, ct), cancellationToken);

    public static async Task<string> ReloadGameLogicWithBuildAsync(AsyncTicker ticker, AsyncThreadPool pool, AtherizSettings settings)
        => (await ReloadLiveAsync(settings).ConfigureAwait(false)).Message;

    public static async Task<string> ReloadGameLogicWithBuildAsync(AsyncTicker ticker, AtherizSettings settings)
        => (await ReloadLiveAsync(settings).ConfigureAwait(false)).Message;

    public static async Task<string> ReloadGameLogicWithBuildAsync(AsyncTicker ticker, AsyncThreadPool pool, AtherizSettings settings, Func<string, CancellationToken, Task<bool>> buildAsync, CancellationToken cancellationToken)
        => (await ReloadLiveAsync(settings, buildAsync, cancellationToken).ConfigureAwait(false)).Message;

    internal static async Task<ReloadBuildResult> CheckReloadBuildAsync(AtherizSettings settings,
        Func<string, CancellationToken, Task<bool>> buildAsync, CancellationToken cancellationToken)
    {
        settings ??= AtherizSettings.Global;
        ArgumentNullException.ThrowIfNull(buildAsync);
        if (!TryEnterGate()) return new(ReloadBuildDisposition.Busy, "Reload already in progress; skipping.");
        try
        {
            int built = 0;
            var failures = new List<string>();
            foreach (var csproj in PluginBuilder.FindBuildProjects(settings))
            {
                // The load set skips excluded assemblies (System.*, xunit.*,
                // ...): building one would claim work for code that can never
                // load, so the sets stay identical by skipping here too.
                if (IsExcludedAssembly(csproj)) continue;
                bool stale;
                try { stale = PluginBuilder.DllNeedsBuild(csproj, out _); }
                catch (Exception ex) { failures.Add($"{Path.GetFileName(csproj)}: staleness check failed: {ex.Message}"); continue; }
                if (!stale) continue;
                bool ok;
                try { ok = await buildAsync(csproj, cancellationToken).ConfigureAwait(false); }
                catch (Exception ex) { ok = false; failures.Add($"{Path.GetFileName(csproj)}: build threw: {ex.Message}"); }
                if (!ok)
                {
                    if (!failures.Any(f => f.Contains(Path.GetFileName(csproj), StringComparison.Ordinal)))
                        failures.Add($"{Path.GetFileName(csproj)}: build failed.");
                    var abort = $"Reload aborted: build failed ({string.Join("; ", failures)}). Live code untouched.";
                    AtherizLogger.LogWarning($"[HotReload] {abort}", "PluginReloader");
                    return new(ReloadBuildDisposition.Failure, abort);
                }
                built++;
            }
            if (built == 0)
            {
                var warnings = failures.Count == 0 ? "" : $"\nBuild warnings: {string.Join("; ", failures)}";
                var dlls = CurrentOutputs(settings);
                if (dlls.Count != 0 && !StampsMatchReported(dlls))
                {
                    var boot = BootTimeUtc();
                    foreach (var dll in dlls)
                    {
                        try { if (File.GetLastWriteTimeUtc(dll) <= boot) continue; }
                        catch (Exception ex) { Suppress("ReloadGameLogicWithBuildAsync", ex); continue; }

                        var rebuilt = "Restart required: game code was rebuilt; restart the server to load it. Live code untouched." + warnings;
                        RecordReported(dlls);
                        AtherizLogger.LogInformation($"[HotReload] {rebuilt}", "PluginReloader");
                        return new(ReloadBuildDisposition.RestartRequired, rebuilt);
                    }
                }

                var noop = "Reload not needed; already up to date." + warnings;
                if (failures.Count == 0) AtherizLogger.LogInformation($"[HotReload] {noop}", "PluginReloader");
                else AtherizLogger.LogWarning($"[HotReload] {noop}", "PluginReloader");
                return new(ReloadBuildDisposition.UpToDate, noop);
            }
            var result = $"Restart required: Built {built} project(s); restart the server to load it. Live code untouched.";
            if (failures.Count > 0)
                result += $"\nBuild warnings: {string.Join("; ", failures)}";
            RecordReported(CurrentOutputs(settings));
            AtherizLogger.LogInformation($"[HotReload] {result}", "PluginReloader");
            return new(ReloadBuildDisposition.RestartRequired, result);
        }
        finally { ExitGate(); }
    }
}
