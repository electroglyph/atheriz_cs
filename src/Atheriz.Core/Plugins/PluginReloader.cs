// Restart-only game reload: build check, then an explicit restart contract.
//
// The legacy collectible-ALC live patch is gone on purpose. Game code now
// compiles into the per-game typed host (see GameBootstrap and
// Atheriz.PluginGen); a running process can never swap its own types, so a
// reload entry point rebuilds stale game-host projects and reports what the
// operator must do next instead of patching live objects:
//
// - a failed build aborts with "Reload aborted: ..." and live code untouched;
// - an up-to-date tree reports "Reload not needed; already up to date.";
// - a changed build reports "Restart required: ..." and live code untouched
//   until the operator restarts (connections are never dropped here).
//
// Filesystem discovery (which game projects exist, whether their outputs are
// stale) stays here because the reload decision needs it; it never loads an
// assembly. This file uses no reflection: exclusions are string matches,
// staleness comes from PluginBuilder timestamps, and builds shell dotnet.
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
    // _gate serializes concurrent *reload checks* only (TryEnter = skip when
    // busy, pinned by ReloaderGateGridTests). It does NOT exclude world
    // mutation: a check never touches the world, so no world lock is held.
    //
    // Re-entrant skip-when-busy gate core. This is a DEDICATED reload instance —
    // never the shared DB write gate, which would serialize reloads against saves.
    // Audit 2026-09: reentrancy is defense-in-depth, not a calling
    // convention — entry points never nest (ReloadGameLogicAsync holds the
    // gate for the whole check). Invariant: never fork
    // unawaited work inside the gate (Task.Run/QueueUserWorkItem inherit
    // the AsyncLocal count and would corrupt the pairing). All entries
    // pair TryEnter→try→finally Exit with nothing throwable
    // between enter and try.
    private sealed class ReentrantSkipGate
    {
        private readonly SemaphoreSlim _sem = new(1, 1);
        private readonly System.Threading.AsyncLocal<int> _recursion = new();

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
    private static bool TryEnterGate() => _gate.TryEnter();
    private static void ExitGate() => _gate.Exit();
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
    // Build-first reload for the in-game command and the admin route:
    // rebuilds stale game-host projects (dotnet build, Release) before
    // deciding. A failed build aborts before touching the live code. The
    // build runs outside the reload gate; with no stale projects this is
    // just a fast staleness scan. When code changed, the result names the
    // required restart — the new binaries load at next boot through the
    // typed game host, never into this process.
    public static Task<string> ReloadGameLogicWithBuildAsync(AsyncTicker ticker, AsyncThreadPool pool, AtherizSettings settings)
        => ReloadGameLogicWithBuildAsync(ticker, pool, settings, (csproj, ct) => PluginBuilder.BuildAsync(csproj, ct), CancellationToken.None);
    public static Task<string> ReloadGameLogicWithBuildAsync(AsyncTicker ticker, AtherizSettings settings)
        => ReloadGameLogicWithBuildAsync(ticker, GlobalServices.GetAsyncThreadPool(), settings, (csproj, ct) => PluginBuilder.BuildAsync(csproj, ct), CancellationToken.None);
    public static async Task<string> ReloadGameLogicWithBuildAsync(AsyncTicker ticker, AsyncThreadPool pool, AtherizSettings settings, Func<string, CancellationToken, Task<bool>> buildAsync, CancellationToken cancellationToken)
    {
        settings ??= AtherizSettings.Global;
        ticker ??= GlobalServices.GetAsyncTicker();
        pool ??= GlobalServices.GetAsyncThreadPool();
        ArgumentNullException.ThrowIfNull(buildAsync);
        if (!TryEnterGate()) return "Reload already in progress; skipping.";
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
                    return abort;
                }
                built++;
            }
            if (built == 0)
            {
                if (failures.Count == 0)
                {
                    var dlls = CurrentOutputs(settings);
                    if (dlls.Count != 0 && !StampsMatchReported(dlls))
                    {
                        var boot = BootTimeUtc();
                        bool newer = false;
                        foreach (var dll in dlls)
                        {
                            try { if (File.GetLastWriteTimeUtc(dll) > boot) { newer = true; break; } }
                            catch (Exception ex) { Suppress("ReloadGameLogicWithBuildAsync", ex); }
                        }
                        if (newer)
                        {
                            const string rebuilt = "Restart required: game code was rebuilt; restart the server to load it. Live code untouched.";
                            RecordReported(dlls);
                            AtherizLogger.LogInformation($"[HotReload] {rebuilt}", "PluginReloader");
                            return rebuilt;
                        }
                    }
                    const string noop = "Reload not needed; already up to date.";
                    AtherizLogger.LogInformation($"[HotReload] {noop}", "PluginReloader");
                    return noop;
                }
                var warningsOnly = $"Reload not needed; already up to date.\nBuild warnings: {string.Join("; ", failures)}";
                AtherizLogger.LogWarning($"[HotReload] {warningsOnly}", "PluginReloader");
                return warningsOnly;
            }
            var result = $"Restart required: Built {built} project(s); restart the server to load it. Live code untouched.";
            if (failures.Count > 0)
                result += $"\nBuild warnings: {string.Join("; ", failures)}";
            RecordReported(CurrentOutputs(settings));
            AtherizLogger.LogInformation($"[HotReload] {result}", "PluginReloader");
            return result;
        }
        finally { ExitGate(); }
    }
}
