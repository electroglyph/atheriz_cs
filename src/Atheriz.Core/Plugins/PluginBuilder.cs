using System.Diagnostics;
using System.Text;
using Atheriz.Core.Settings;

namespace Atheriz.Core.Plugins;

// Build-first helpers shared by the in-game reload command and the CLI
// reload handler: game-project discovery, staleness checks, and the dotnet
// build runner. Reload itself never shells a compiler directly.
public static class PluginBuilder
{
    private static readonly TimeSpan BuildTimeout = TimeSpan.FromMinutes(10);

    // Path-key equality follows the filesystem: case-insensitive on Windows
    // (same precedent as ResetHandler), case-sensitive elsewhere. Always
    // ignoring case would collapse distinct files on Linux; never ignoring
    // it would double-scan one file on Windows.
    internal static StringComparer PathComparer =>
        OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

    // File globs match case-insensitively on Windows but case-sensitively on
    // Linux/macOS. Reload discovery must agree everywhere, so every glob
    // below matches case-insensitively on all platforms.
    internal static readonly EnumerationOptions TopOnlyFiles = new()
    {
        MatchCasing = MatchCasing.CaseInsensitive,
        RecurseSubdirectories = false,
        IgnoreInaccessible = true,
    };

    // File length, or -1 when the file cannot be read. Pairs with the mtime
    // in the load stamps: coarse filesystems (FAT/exFAT 2s granularity) can
    // stamp a rebuild with the same mtime, so length breaks the tie.
    internal static long FileLengthOrNegative(string path)
    {
        try { return new FileInfo(path).Length; }
        catch { return -1; }
    }

    /// <summary>
    /// Directories a game project may live in: the current directory, the
    /// directory holding the save folder, and that directory's parent.
    /// </summary>
    public static List<string> GameSearchDirectories(AtherizSettings settings)
    {
        var searchDirs = new HashSet<string>(PathComparer);
        try { searchDirs.Add(Directory.GetCurrentDirectory()); } catch { }
        try
        {
            var sp = settings.SavePath;
            if (!string.IsNullOrWhiteSpace(sp))
            {
                var abs = Path.IsPathRooted(sp) ? sp : Path.Combine(Directory.GetCurrentDirectory(), sp);
                var gameRoot = Path.GetDirectoryName(Path.GetFullPath(abs));
                if (!string.IsNullOrWhiteSpace(gameRoot) && Directory.Exists(gameRoot)) searchDirs.Add(gameRoot);
                // also parent of gameRoot (handles save/ inside mygame)
                try { var parent = Path.GetDirectoryName(gameRoot!); if (!string.IsNullOrWhiteSpace(parent) && Directory.Exists(parent)) searchDirs.Add(parent); } catch { }
            }
        }
        catch { }
        return [.. searchDirs];
    }

    // Project names that are the engine and its template, never a game.
    internal static bool IsEngineProjectName(string name) =>
        string.Equals(name, "Atheriz.Server", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(name, "Atheriz.Core", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(name, "Atheriz.GameTemplate", StringComparison.OrdinalIgnoreCase);

    // Path segments that never feed the game assembly: build output and test
    // projects. A change there must not make the built dll look stale.
    internal static bool IsIgnoredPathSegment(string segment) =>
        segment.Equals("obj", StringComparison.OrdinalIgnoreCase) ||
        segment.Equals("bin", StringComparison.OrdinalIgnoreCase) ||
        segment.Equals("test", StringComparison.OrdinalIgnoreCase) ||
        segment.Equals("tests", StringComparison.OrdinalIgnoreCase) ||
        segment.Equals("test-output", StringComparison.OrdinalIgnoreCase) ||
        segment.Equals("testoutput", StringComparison.OrdinalIgnoreCase) ||
        segment.EndsWith("Tests", StringComparison.OrdinalIgnoreCase);

    // Directories under a scan root that hold their own project file. Their
    // sources belong to that project, not to the game assembly.
    internal static HashSet<string> NestedProjectDirectories(string scanRoot) =>
        NestedProjectDirectories(scanRoot, onDirectoryVisited: null);

    // Pruned discovery: ignored trees are skipped before descent so generated
    // and test outputs are never enumerated. The per-file ignored filter is
    // kept by callers as a safety net for case-only filesystem quirks.
    internal static HashSet<string> NestedProjectDirectories(string scanRoot, Action<string>? onDirectoryVisited)
    {
        var directories = new HashSet<string>(PathComparer);
        try
        {
            var root = Path.GetFullPath(scanRoot);
            var stack = new Stack<string>();
            stack.Push(root);
            while (stack.Count > 0)
            {
                var dir = stack.Pop();
                onDirectoryVisited?.Invoke(dir);
                string[] projects;
                try { projects = Directory.GetFiles(dir, "*.csproj", TopOnlyFiles); }
                catch { continue; }
                foreach (var project in projects)
                {
                    var directory = Path.GetDirectoryName(project);
                    if (directory is null || PathComparer.Equals(directory, root)) continue;
                    var relative = Path.GetRelativePath(root, directory);
                    if (relative.Split(['/', '\\']).Any(IsIgnoredPathSegment)) continue;
                    directories.Add(directory);
                }
                string[] subdirs;
                try { subdirs = Directory.GetDirectories(dir); }
                catch { continue; }
                foreach (var sub in subdirs)
                {
                    string name;
                    try { name = Path.GetFileName(sub); }
                    catch { continue; }
                    if (IsIgnoredPathSegment(name)) continue;
                    stack.Push(sub);
                }
            }
        }
        catch { }
        return directories;
    }

    // Pruned game-source enumeration: ignored and nested-project trees are
    // skipped before descent so their files are never touched. Remaining files
    // still pass IsNonGameSource so established stale/up-to-date decisions
    // and reason strings are unchanged. Directory errors are still skipped,
    // but reported through onScanError when provided so staleness checks can
    // fail closed instead of treating an unreadable tree as up to date.
    internal static IEnumerable<string> EnumerateGameSources(
        string gameDir,
        IReadOnlySet<string> projectDirectories,
        Action<string>? onDirectoryVisited = null,
        Action<Exception>? onScanError = null)
    {
        var root = Path.GetFullPath(gameDir);
        var stack = new Stack<string>();
        stack.Push(root);
        while (stack.Count > 0)
        {
            var dir = stack.Pop();
            onDirectoryVisited?.Invoke(dir);
            if (!PathComparer.Equals(dir, root))
            {
                if (projectDirectories.Contains(dir)) continue;
                try
                {
                    var rel = Path.GetRelativePath(root, dir);
                    if (rel.Split(['/', '\\']).Any(IsIgnoredPathSegment)) continue;
                }
                catch (Exception ex) { onScanError?.Invoke(ex); continue; }
            }
            string[] files;
            try { files = Directory.GetFiles(dir, "*.cs", TopOnlyFiles); }
            catch (Exception ex) { onScanError?.Invoke(ex); continue; }
            foreach (var file in files)
            {
                if (IsNonGameSource(root, file, projectDirectories)) continue;
                yield return file;
            }
            string[] subdirs;
            try { subdirs = Directory.GetDirectories(dir); }
            catch (Exception ex) { onScanError?.Invoke(ex); continue; }
            foreach (var sub in subdirs)
            {
                string name;
                try { name = Path.GetFileName(sub); }
                catch (Exception ex) { onScanError?.Invoke(ex); continue; }
                if (IsIgnoredPathSegment(name)) continue;
                if (projectDirectories.Contains(sub)) continue;
                stack.Push(sub);
            }
        }
    }

    internal static bool IsNonGameSource(string gameDir, string file, IReadOnlySet<string> projectDirectories)
    {
        try
        {
            var rel = Path.GetRelativePath(gameDir, file);
            if (rel.Split(['/', '\\']).Any(IsIgnoredPathSegment))
                return true;

            for (var directory = Path.GetDirectoryName(file); !string.IsNullOrEmpty(directory); directory = Path.GetDirectoryName(directory))
            {
                if (projectDirectories.Contains(directory)) return true;
                if (PathComparer.Equals(directory, gameDir)) break;
            }
        }
        catch { }
        return false;
    }

    /// <summary>
    /// Game plugin projects in one folder: top-level *.csproj files, excluding
    /// the engine/template projects and test projects (reload never builds those).
    /// </summary>
    public static IReadOnlyList<string> FindPluginProjects(string directory)
    {
        ArgumentNullException.ThrowIfNull(directory);
        if (!Directory.Exists(directory)) return [];
        var found = new List<string>();
        foreach (var csproj in Directory.GetFiles(directory, "*.csproj", TopOnlyFiles))
        {
            if (!IsGameProjectFile(csproj)) continue;
            found.Add(csproj);
        }
        return found;
    }

    // A csproj reload may build and load: not the engine/template, and never
    // a test project (a top-level *.Tests.csproj next to the game must not
    // be built or loaded as game code).
    internal static bool IsGameProjectFile(string csproj)
    {
        if (IsEngineProjectName(Path.GetFileNameWithoutExtension(csproj))) return false;
        if (Path.GetFileName(csproj).EndsWith(".Tests.csproj", StringComparison.OrdinalIgnoreCase)) return false;
        if (Path.GetFileName(csproj).EndsWith(".Host.csproj", StringComparison.OrdinalIgnoreCase)) return false;
        return true;
    }

    internal static bool IsGameHostProjectFile(string csproj)
    {
        return Path.GetFileName(csproj).EndsWith(".Host.csproj", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Every game project discoverable for these settings: top-level csprojs
    /// across the search directories, minus engine/template projects. Matches
    /// the set the reload decision scans, so the build set and the
    /// check set never disagree.
    /// </summary>
    public static IReadOnlyList<string> FindGameProjects(AtherizSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        var found = new List<string>();
        foreach (var dir in GameSearchDirectories(settings))
        {
            IReadOnlyList<string> csprojs;
            try { csprojs = FindPluginProjects(dir); }
            catch { continue; }
            foreach (var csproj in csprojs)
            {
                if (!found.Contains(csproj, PathComparer)) found.Add(csproj);
            }
        }
        return found;
    }

    /// <summary>
    /// Executable game hosts in the same search directories. They are build
    /// dependencies of the game libraries, never dynamic plugin candidates.
    /// </summary>
    public static IReadOnlyList<string> FindGameHostProjects(AtherizSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        var found = new List<string>();
        foreach (var dir in GameSearchDirectories(settings))
        {
            string[] projects;
            try { projects = Directory.GetFiles(dir, "*.csproj", TopOnlyFiles); }
            catch { continue; }
            foreach (var project in projects)
            {
                if (IsGameHostProjectFile(project) && !found.Contains(project, PathComparer))
                    found.Add(project);
            }
        }
        return found;
    }

    /// <summary>Game libraries followed by their executable hosts for build-first commands.</summary>
    public static IReadOnlyList<string> FindBuildProjects(AtherizSettings settings)
    {
        var projects = new List<string>(FindGameProjects(settings));
        foreach (var host in FindGameHostProjects(settings))
            if (!projects.Contains(host, PathComparer)) projects.Add(host);
        return projects;
    }

    // Per-generation load copies (`{name}.gen-&lt;guid&gt;.dll`, staged by
    // older live-patch loaders) are never plugin candidates themselves:
    // they sit beside real outputs and would otherwise double-count.
    internal static bool IsGenerationCopy(string path)
    {
        var file = Path.GetFileName(path);
        return file.Contains(".gen-", StringComparison.OrdinalIgnoreCase)
            && file.EndsWith(".dll", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Deletes orphaned per-generation load copies (<c>*.gen-*.dll</c>) left
    /// beside game outputs by earlier reloads or crashes. Runs at boot, when
    /// no ALC maps them yet, so it is safe on all platforms. Sweeps both the
    /// game <c>bin/</c> outputs and the plugin drop folders (a module loaded
    /// from <c>save/plugins</c> stages its copy there, not in <c>bin/</c>).
    /// </summary>
    public static void DeleteStaleGenerationCopies(AtherizSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        foreach (var csproj in FindGameProjects(settings))
        {
            var dir = Path.GetDirectoryName(Path.GetFullPath(csproj));
            if (dir is null) continue;
            var name = Path.GetFileNameWithoutExtension(csproj);
            foreach (var config in new[] {"Release", "Debug"})
            {
                var bin = Path.Combine(dir, "bin", config, "net11.0");
                string[] files;
                try { files = Directory.GetFiles(bin, $"{name}.gen-*.dll", TopOnlyFiles); }
                catch { continue; }
                foreach (var f in files)
                {
                    try { File.Delete(f); } catch { }
                    try { File.Delete(Path.ChangeExtension(f, ".pdb")); } catch { }
                }
            }
        }
        // Plugin drop folders: any orphaned generation copy, regardless of name.
        foreach (var plugins in PluginDropDirectories(settings))
        {
            string[] files;
            try { files = Directory.GetFiles(plugins, "*.gen-*.dll", TopOnlyFiles); }
            catch { continue; }
            foreach (var f in files)
            {
                try { File.Delete(f); } catch { }
                try { File.Delete(Path.ChangeExtension(f, ".pdb")); } catch { }
            }
        }
    }

    internal static IEnumerable<string> FindDroppedPlugins(AtherizSettings settings)
    {
        foreach (var directory in PluginDropDirectories(settings))
        {
            if (!Directory.Exists(directory)) continue;
            foreach (var file in Directory.GetFiles(directory, "*.dll", TopOnlyFiles).Order(StringComparer.Ordinal))
                if (!IsGenerationCopy(file) && !PluginReloader.IsExcludedAssembly(file))
                    yield return file;
        }
    }

    private static IEnumerable<string> PluginDropDirectories(AtherizSettings settings)
    {
        var seen = new HashSet<string>(PathComparer);
        foreach (var dir in new[]
        {
            Path.Combine(AppContext.BaseDirectory, "plugins"),
            Path.Combine(settings.SavePath, "plugins"),
        })
        {
            string full;
            try { full = Path.GetFullPath(dir); }
            catch { continue; }
            if (seen.Add(full)) yield return full;
        }
    }
    /// <summary>
    /// Already-built dll for a game project: Release first, Debug as fallback.
    /// Null when neither exists.
    /// </summary>
    public static string? BuiltDllPath(string csprojPath)
    {
        ArgumentNullException.ThrowIfNull(csprojPath);
        var dir = Path.GetDirectoryName(Path.GetFullPath(csprojPath));
        if (dir is null) return null;
        var name = Path.GetFileNameWithoutExtension(csprojPath);
        var release = Path.Combine(dir, "bin", "Release", "net11.0", $"{name}.dll");
        if (File.Exists(release)) return release;
        var debug = Path.Combine(dir, "bin", "Debug", "net11.0", $"{name}.dll");
        if (File.Exists(debug)) return debug;
        return null;
    }

    /// <summary>
    /// True when the built dll is missing or older than the project or any
    /// game source feeding it. Same rule the loader uses to skip stale dlls.
    /// </summary>
    public static bool DllNeedsBuild(string csprojPath, out string reason)
    {
        ArgumentNullException.ThrowIfNull(csprojPath);
        var dll = BuiltDllPath(csprojPath);
        if (dll is null) { reason = "no built dll"; return true; }
        var dir = Path.GetDirectoryName(Path.GetFullPath(csprojPath))!;
        try
        {
            var dllTime = File.GetLastWriteTimeUtc(dll);
            if (File.GetLastWriteTimeUtc(csprojPath) > dllTime)
            {
                reason = $"{Path.GetFileName(csprojPath)} is newer than {Path.GetFileName(dll)}";
                return true;
            }
            // Any game *.cs newer (recursive: subdirectory edits must not
            // look "up to date") — but only sources that feed the game dll.
            // Ignored and nested-project trees are pruned before descent so
            // generated and test outputs are never enumerated.
            var projectDirectories = NestedProjectDirectories(dir);
            Exception? scanError = null;
            foreach (var cs in EnumerateGameSources(dir, projectDirectories, null, ex => { if (scanError is null) scanError = ex; }))
            {
                if (File.GetLastWriteTimeUtc(cs) > dllTime)
                {
                    reason = $"{Path.GetRelativePath(dir, cs)} is newer than {Path.GetFileName(dll)}";
                    return true;
                }
            }
            if (scanError is not null)
            {
                // Fail closed: part of the tree could not be inspected, so the
                // dll cannot be proven current. Report a needed build instead
                // of silently keeping possibly stale binaries.
                reason = $"could not inspect sources under {dir}: {scanError.Message}";
                return true;
            }
        }
        catch (Exception ex)
        {
            // Fail closed: an unreadable tree cannot prove the dll is
            // current, so report that a build is needed instead of
            // silently keeping stale binaries.
            reason = $"could not inspect sources under {dir}: {ex.Message}";
            return true;
        }
        reason = "";
        return false;
    }

    /// <summary>
    /// Runs dotnet build on one plugin project (Release). Build output is
    /// printed only on failure. Returns false when the SDK is missing, the
    /// build fails, or the timeout elapses. The timeout applies even when the
    /// caller passes <see cref="CancellationToken.None"/> (in-game reload has
    /// no ambient deadline), so a hung compiler can never wedge the reload.
    /// </summary>
    public static Task<bool> BuildAsync(string csprojPath, CancellationToken cancellationToken, TimeSpan? timeout = null)
        => BuildAsync(csprojPath, cancellationToken, timeout, outputDirectory: null);

    internal static async Task<bool> BuildAsync(string csprojPath, CancellationToken cancellationToken, TimeSpan? timeout, string? outputDirectory)
    {
        ArgumentNullException.ThrowIfNull(csprojPath);
        var limit = timeout ?? BuildTimeout;
        Console.Error.WriteLine($"Building {Path.GetFileName(csprojPath)}...");
        // Bound the compiler even for callers without a deadline: link the
        // ambient token (if any) with the build timeout.
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(limit);
        var buildToken = timeoutCts.Token;
        var output = new StringBuilder();
        // ArgumentList, not a pre-quoted command line: Windows and Unix split
        // a raw argument string by different quoting rules, so a hand-quoted
        // path breaks on the platform it was not written for. The runtime
        // quotes each argument the receiving platform's way. UTF-8 decoding
        // keeps non-ASCII paths and errors intact under non-UTF-8 locales.
        var startInfo = new ProcessStartInfo("dotnet")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        startInfo.ArgumentList.Add("build");
        startInfo.ArgumentList.Add(csprojPath);
        startInfo.ArgumentList.Add("-c");
        startInfo.ArgumentList.Add("Release");
        startInfo.ArgumentList.Add("--nologo");
        if (outputDirectory is not null)
        {
            startInfo.ArgumentList.Add("--output");
            startInfo.ArgumentList.Add(outputDirectory);
        }
        using var process = new Process
        {
            StartInfo = startInfo,
        };
        process.OutputDataReceived += (_, e) => { if (e.Data is not null) lock (output) output.AppendLine(e.Data); };
        process.ErrorDataReceived += (_, e) => { if (e.Data is not null) lock (output) output.AppendLine(e.Data); };
        try
        {
            if (!process.Start())
            {
                Console.Error.WriteLine($"Could not start dotnet to build {csprojPath}.");
                return false;
            }
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"Could not start dotnet to build {csprojPath}: {ex.Message}");
            return false;
        }
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();
        try
        {
            await process.WaitForExitAsync(buildToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            try
            {
                process.Kill(entireProcessTree: true);
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"Build canceled; stopping the build left: {ex.Message}");
            }
            // Linked token: an ambient cancel reports as canceled, the
            // internal timeout as timed out.
            if (cancellationToken.IsCancellationRequested)
                Console.Error.WriteLine($"Build of {csprojPath} canceled.");
            else
            {
                var budget = limit.TotalMinutes >= 1 ? $"{limit.TotalMinutes:F0} minutes" : $"{limit.TotalSeconds:F1} seconds";
                Console.Error.WriteLine($"Build of {csprojPath} timed out after {budget}.");
            }
            return false;
        }
        if (process.ExitCode != 0)
        {
            Console.Error.WriteLine($"Build of {csprojPath} failed (exit {process.ExitCode}):");
            Console.Error.WriteLine(output.ToString());
            return false;
        }
        Console.Error.WriteLine($"Built {Path.GetFileName(csprojPath)}.");
        return true;
    }
}
