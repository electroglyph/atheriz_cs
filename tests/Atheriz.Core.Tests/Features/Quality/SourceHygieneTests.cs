using System.Text.RegularExpressions;

namespace Atheriz.Core.Tests.Features.Quality;

// Source-hygiene policy suite for production code: bans reflection/dynamic/
// sleeps/console/bare-catch patterns and test-only seams in production, and
// prescribes file organization. Each test FAILS while the violation is present
// and PASSES once removed. Production code is untouched.
//
// Method: source scan of src/ (comments stripped). Absolute path with CWD
// fallback mirrors PortedAtherizMainTests / PortedCriticalFixesTests precedent.
[Collection("Ported")]
public class SourceHygieneTests
{
    private static string SrcRoot()
    {
        var candidates = new[]
        {
            "/home/anon/atheriz-cs",
            Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..")),
        };
        foreach (var c in candidates)
            if (Directory.Exists(Path.Combine(c, "src"))) return c;
        var cwd = Directory.GetCurrentDirectory();
        var d = new DirectoryInfo(cwd);
        while (d is not null)
        {
            if (Directory.Exists(Path.Combine(d.FullName, "src"))) return d.FullName;
            d = d.Parent;
        }
        throw new InvalidOperationException("repo root with src/ not found");
    }

    private static List<(string File, int Line, string Text)> Scan(
        string[] areas, string pattern, string[]? excludeFiles = null, string? fileNameContains = null)
    {
        var root = SrcRoot();
        var rx = new Regex(pattern);
        var hits = new List<(string, int, string)>();
        foreach (var area in areas)
        {
            var dir = Path.Combine(root, "src", area);
            if (!Directory.Exists(dir)) continue;
            foreach (var file in Directory.GetFiles(dir, "*.cs", SearchOption.AllDirectories))
            {
                if (file.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}") ||
                    file.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}")) continue;
                if (fileNameContains is not null && !Path.GetFileName(file).Contains(fileNameContains)) continue;
                if (excludeFiles is not null && excludeFiles.Any(e => file.EndsWith(e))) continue;
                var lines = File.ReadAllLines(file);
                bool inBlock = false;
                for (int i = 0; i < lines.Length; i++)
                {
                    var ln = lines[i];
                    // strip /* */ blocks (naive, single/multi-line)
                    while (true)
                    {
                        if (inBlock)
                        {
                            int end = ln.IndexOf("*/", StringComparison.Ordinal);
                            if (end < 0) { ln = ""; break; }
                            ln = ln.Substring(end + 2);
                            inBlock = false;
                        }
                        else
                        {
                            int start = ln.IndexOf("/*", StringComparison.Ordinal);
                            // A // line comment wins over a later /* (e.g. a
                            // /* inside prose like /_internal/* would otherwise
                            // open a block that blanks the rest of the file).
                            int line = ln.IndexOf("//", StringComparison.Ordinal);
                            if (start < 0 || (line >= 0 && line < start)) break;
                            int end = ln.IndexOf("*/", start + 2, StringComparison.Ordinal);
                            if (end < 0) { ln = ln.Substring(0, start); inBlock = true; break; }
                            ln = ln.Substring(0, start) + ln.Substring(end + 2);
                        }
                    }
                    int c = ln.IndexOf("//", StringComparison.Ordinal);
                    if (c >= 0) ln = ln.Substring(0, c);
                    if (rx.IsMatch(ln)) hits.Add((file, i + 1, lines[i].Trim()));
                }
            }
        }
        return hits;
    }

    private static void AssertNoHits(List<(string File, int Line, string Text)> hits, string rule)
    {
        Assert.True(hits.Count == 0,
            $"{rule}: {hits.Count} violation(s):\n" +
            string.Join("\n", hits.Take(15).Select(h => $"{h.File}:{h.Line}: {h.Text}")));
    }

    private static readonly string[] CoreAll = ["Atheriz.Core"];
    private static readonly string[] Commands = ["Atheriz.Core/Commands"];
    private static readonly string[] Objects = ["Atheriz.Core/Objects"];
    private static readonly string[] GlobalsPersist =
        ["Atheriz.Core/Globals", "Atheriz.Core/Persistence", "Atheriz.Core/Settings"];
    private static readonly string[] NetConcurrency =
        ["Atheriz.Core/Network", "Atheriz.Core/Concurrency"];
    private static readonly string[] ServerUtils =
        ["Atheriz.Server", "Atheriz.Core/Utils", "Atheriz.Core/Plugins"];

    private const string ReflectionPat =
        @"\.GetMethod\(|\.GetProperty\(|\.GetField\(|Activator\.CreateInstance|GetTypes\(\)|\.DynamicInvoke\(|Type\.GetType\(";

    // Prefer typed members where all types are known at build time.

    [Fact] public void NoReflection_Commands() =>
        AssertNoHits(Scan(Commands, ReflectionPat, ["CustomObjectMembers.cs"]), "reflection in Commands");

    // Directly installed delegates carry their hook markers and optional defaults on the method.
    [Fact] public void NoReflection_Objects() =>
        AssertNoHits(Scan(Objects, ReflectionPat, ["HookBinding.cs"]), "reflection in Objects");

    [Fact] public void NoReflection_GlobalsPersistence() =>
        AssertNoHits(Scan(GlobalsPersist, ReflectionPat), "reflection in Globals/Persistence");

    [Fact] public void NoReflection_NetworkConcurrency() =>
        AssertNoHits(Scan(NetConcurrency, ReflectionPat), "reflection in Network/Concurrency");

    // Live migration inspects fields supplied by separately built game assemblies.
    // Ordinary startup and the rest of the engine use typed registrations.
    [Fact] public void NoReflection_ServerUtils() =>
        AssertNoHits(Scan(ServerUtils, ReflectionPat, ["LiveGameModule.cs", "ConfiguredProtocols.cs", "GameTemplateGenerator.cs"]),
            "reflection in Server/Utils");

    [Fact] public void NoReflection_TypedGameHost() =>
        AssertNoHits(Scan(["Atheriz.Core/Plugins", "Atheriz.PluginGen"], ReflectionPat, ["LiveGameModule.cs"]),
            "reflection in typed game-host registration");

    // --- Dynamic guard: production uses static typing, never dynamic dispatch ---

    [Fact] public void NoDynamic_Network() =>
        AssertNoHits(Scan(NetConcurrency, @"\(\(dynamic\)|\bFunc<dynamic,"),
            "dynamic in Network/Concurrency");

    [Fact] public void NoDynamic_Objects_Commands() =>
        AssertNoHits(Scan(["Atheriz.Core/Objects", "Atheriz.Core/Commands"], @"\(\(dynamic\)"),
            "((dynamic)) casts in Objects/Commands");

    // --- Sleep/console/bare-catch guard: no blocking sleeps, console logging, or empty catches ---

    [Fact] public void NoThreadSleep_Production() =>
        AssertNoHits(Scan(["Atheriz.Core", "Atheriz.Server"], @"Thread\.Sleep\("),
            "Thread.Sleep in production");

    [Fact] public void NoConsoleLogging_CoreLibrary() =>
        AssertNoHits(Scan(["Atheriz.Core"], @"Console\.(Error|WriteLine|Write)\("),
            "Console logging in Atheriz.Core (must go through AtherizLogger)");

    [Fact] public void NoBareCatch_Commands() =>
        AssertNoHits(Scan(Commands, @"catch\s*\{\s*\}"), "bare catch{} in Commands");

    [Fact] public void NoBareCatch_Objects() =>
        AssertNoHits(Scan(Objects, @"catch\s*\{\s*\}"), "bare catch{} in Objects");

    [Fact] public void NoBareCatch_GlobalsPersistence() =>
        AssertNoHits(Scan(GlobalsPersist, @"catch\s*\{\s*\}"), "bare catch{} in Globals/Persistence");

    // --- Test-seam guard: production holds no test-only hooks or duplicated helpers ---

    [Fact] public void NoTestSeams_Production() =>
        AssertNoHits(Scan(["Atheriz.Core", "Atheriz.Server"],
            @"ForTesting|CallCount|AtCreateHook|AtDeleteHook|RawQueueCount|BusyLock\s*=>|TestSerializeHook|SetLockForTesting|IncrementTracker|Override\s*\{"),
            "test-only seams in production");

    [Fact] public void SingleLockScope_Production() =>
        Assert.True(Scan(CoreAll, @"(private|internal|public)[^;{]*\bclass LockScope\b").Count <= 1,
            "LockScope must be defined once (shared), not copy-pasted per handler");

    [Fact] public void NoClosedStringMatching_Production() =>
        AssertNoHits(Scan(CoreAll, @"\.Message\.Contains\(\s*""closed"""),
            "string-matched closed-DB detection (use IsClosed / dedicated exception)");

    [Fact] public void RequirePuppetHelper_Exists() =>
        Assert.True(Scan(Commands, @"RequirePuppet").Count > 0,
            "the ~35x RequirePuppet guard must be extracted to one helper");

    // --- Host behavior: structural oracles for CLI and hosting ---

    [Fact] public void Host_NoEnvironmentExit_InCli() =>
        Assert.True(Scan(["Atheriz.Server/Cli"], @"Environment\.Exit").Count == 0,
            "Environment.Exit must not live in a library method (HandleTest)");

    [Fact] public void Host_PidFile_Fsyncs() =>
        Assert.True(Scan(["Atheriz.Server/Infrastructure"], @"Flush\(true\)", fileNameContains: "PidFile.cs").Count > 0,
            "pid file must Flush(true) like AdminToken (crash can leave an empty pid file)");
}
