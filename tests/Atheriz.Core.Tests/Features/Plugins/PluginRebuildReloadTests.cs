using Atheriz.Core.Globals;
using Atheriz.Core.Objects;
using Atheriz.Core.Persistence;
using Atheriz.Core.Plugins;
using Atheriz.Core.Settings;
using Atheriz.Core.Tests;

namespace Atheriz.Core.Tests.Features.Plugins;

// Reload must rebuild stale game-host projects first (new code is picked up
// by the next restart, not by live patching), abort before touching live
// code when the build fails, and report a no-op when nothing changed. The
// Slow test drives the real path: dotnet build, source edit, rebuild,
// restart-required with the live world untouched, then a no-op.
[Collection("Ported")]
public class PluginRebuildReloadTests
{
    private const string AlphaGeneration = "GENERATION_ALPHA_7F3A9C";
    private const string BetaGeneration = "GENERATION_BETA_4D2E81";

    public sealed class ReloadDependency;

    // Locate the engine project without hardcoding the checkout path: walk
    // up from the test binaries (bin/Release/net11.0 → repo root), then
    // from the current directory. Fails closed with a clear message instead
    // of silently referencing a stale absolute path.
    private static string CoreCsprojPath()
    {
        foreach (var start in new[] { AppContext.BaseDirectory, Directory.GetCurrentDirectory() })
        {
            var d = new DirectoryInfo(start);
            while (d is not null)
            {
                var cand = Path.Combine(d.FullName, "src", "Atheriz.Core", "Atheriz.Core.csproj");
                if (File.Exists(cand)) return cand;
                d = d.Parent;
            }
        }
        throw new InvalidOperationException("Atheriz.Core.csproj not found above test binaries or CWD.");
    }

    private static string StageGameDir(string prefix)
    {
        var dir = Path.Combine(Path.GetTempPath(), prefix + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        Directory.CreateDirectory(Path.Combine(dir, "save"));
        return dir;
    }

    private static AtherizSettings GameSettings(string dir) =>
        new() { SavePath = Path.Combine(dir, "save") };

    private static void WriteDotnetProject(string dir, string name, string generation)
    {
        var coreCsproj = CoreCsprojPath();
        var dependency = typeof(ReloadDependency).Assembly;
        var dependencyPath = System.Security.SecurityElement.Escape(dependency.Location);
        File.WriteAllText(Path.Combine(dir, $"{name}.csproj"),
            $"""
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <TargetFramework>net11.0</TargetFramework>
                <Nullable>enable</Nullable>
                <ImplicitUsings>enable</ImplicitUsings>
              </PropertyGroup>
              <ItemGroup>
                <ProjectReference Include="{coreCsproj}" />
                <Reference Include="{dependency.GetName().Name}" HintPath="{dependencyPath}" />
              </ItemGroup>
            </Project>
            """);
        File.WriteAllText(Path.Combine(dir, "Probe.cs"),
            $$"""
            using Atheriz.Core.Objects;
            using Atheriz.Core.Plugins;
            using HostDependency = Atheriz.Core.Tests.Features.Plugins.PluginRebuildReloadTests.ReloadDependency;
            [assembly: EntityReplacement(typeof(GameObject), typeof(MiniPlugin.ProbeWidget))]
            namespace MiniPlugin;
            public enum StateKey { Active }
            public sealed class State
            {
                public HostDependency Resource = new();
                public int Count;
                public Func<string> Describe = () => "{{generation}}";
                public ProbeWidget? Owner;
            }
            public sealed class ProbeWidget : GameObject
            {
                private Dictionary<StateKey, State>? _states;
                private HashSet<ProbeWidget>? _members;
                private Array? _grid;
                private Func<string>? _describe;
                private (object? State, object? Duplicate) _aliases;
                public HostDependency? Resource => _states?[StateKey.Active].Resource;
                private static string Describe<T>() => typeof(T) == typeof(State) ? "{{generation}}" : "stale";
                public override string AtPreSay(string message)
                {
                    _states ??= new() { [StateKey.Active] = new State { Owner = this } };
                    _members ??= [this];
                    if (!_members.Contains(this)) throw new InvalidOperationException("Puppet membership lost");
                    var state = _states[StateKey.Active];
                    if (_grid is null)
                    {
                        _grid = Array.CreateInstance(typeof(State), [1, 2], [-1, 3]);
                        _grid.SetValue(state, -1, 4);
                        _describe = Describe<State>;
                        _aliases = (state, state);
                    }
                    if (_grid.GetType().GetElementType() != typeof(State) ||
                        !ReferenceEquals(_grid.GetValue(-1, 4), state) ||
                        !ReferenceEquals(_aliases.State, state) || !ReferenceEquals(_aliases.Duplicate, state) ||
                        _describe!() != "{{generation}}") throw new InvalidOperationException("Nested payload or generic callback lost");
                    if (!ReferenceEquals(state.Owner, this)) throw new InvalidOperationException("Owner changed");
                    return message == "count" ? state.Count.ToString() : state.Describe() + message + ++state.Count;
                }
                public override void AtServerReload(object? sender) => Msg("Reload event: {{generation}}");
            }
            """);
    }

    private static int CountCoros(Atheriz.Core.Concurrency.AsyncTicker ticker)
        => ticker.Slots.Values.Sum(s => s.Coros.Count);

    [Fact]
    public async Task LiveReload_NewerCoreReference_ReportsRequiredRestart()
    {
        using var env = GlobalTestEnv.Enter();
        var dir = StageGameDir("atheriz_newer_core_");
        try
        {
            var settings = GameSettings(dir);
            var plugins = Directory.CreateDirectory(Path.Combine(settings.SavePath, "plugins"));
            var running = typeof(GameObject).Assembly.GetName();
            var newer = new Version(running.Version!.Major + 1, 0, 0, 0);
            var dependency = new System.Reflection.Emit.PersistedAssemblyBuilder(
                new System.Reflection.AssemblyName(running.Name!) { Version = newer }, typeof(object).Assembly);
            var baseType = dependency.DefineDynamicModule("Core").DefineType("Actor", System.Reflection.TypeAttributes.Public).CreateType();
            var game = new System.Reflection.Emit.PersistedAssemblyBuilder(
                new System.Reflection.AssemblyName("NewGame"), typeof(object).Assembly);
            game.DefineDynamicModule("Game").DefineType("Player", System.Reflection.TypeAttributes.Public, baseType).CreateType();
            game.Save(Path.Combine(plugins.FullName, "NewGame.dll"));

            var result = await PluginReloader.ReloadLiveAsync(settings);
            Assert.Equal(ReloadBuildDisposition.RestartRequired, result.Disposition);
            Assert.Contains(newer.ToString(), result.Message);
            Assert.Contains(running.Version.ToString(), result.Message);
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public async Task WithBuild_BuildFailure_AbortsWithoutReloading()
    {
        using var env = GlobalTestEnv.Enter();
        var dir = StageGameDir("atheriz_rebuild_fail_");
        try
        {
            File.WriteAllText(Path.Combine(dir, "failgame.csproj"), "<Project />");
            var settings = GameSettings(dir);
            int calls = 0;
            Task<bool> build(string csproj, CancellationToken ct) { calls++; return Task.FromResult(false); }
            var result = await PluginReloader.ReloadGameLogicWithBuildAsync(
                GlobalServices.GetAsyncTicker(), GlobalServices.GetAsyncThreadPool(), settings, build, CancellationToken.None);
            Assert.StartsWith("Reload aborted", result);
            Assert.Contains("Live code untouched", result);
            Assert.Equal(1, calls);
        }
        finally { try { Directory.Delete(dir, true); } catch { } }
    }

    [Fact]
    public async Task BuildCheck_StaleProjectReportsAnUnappliedBuild()
    {
        using var env = GlobalTestEnv.Enter();
        var dir = StageGameDir("atheriz_rebuild_load_");
        try
        {
            // Stale project (no dll yet) for the build phase; the fake build
            // stages fresh bytes as the project's OWN bin output
            // (bin/Release/net11.0/fakegame.dll), exactly like a real
            // `dotnet build` product.
            File.WriteAllText(Path.Combine(dir, "fakegame.csproj"), "<Project />");
            var before = new GameObject();
            ObjectRegistry.AddObject(before);
            var settings = GameSettings(dir);
            Task<bool> build(string csproj, CancellationToken ct)
            {
                var bin = Path.Combine(dir, "bin", "Release", "net11.0");
                Directory.CreateDirectory(bin);
                // WriteAllBytes (not File.Copy): File.Copy preserves the
                // source mtime, so the staged dll would predate the csproj
                // and look stale forever. A real build writes fresh bytes
                // with a now mtime; mimic that.
                var dllBytes = File.ReadAllBytes(typeof(PluginRebuildReloadTests).Assembly.Location);
                File.WriteAllBytes(Path.Combine(bin, "fakegame.dll"), dllBytes);
                return Task.FromResult(true);
            }
            var ticker = GlobalServices.GetAsyncTicker();
            var pool = GlobalServices.GetAsyncThreadPool();
            var corosBefore = CountCoros(ticker);
            var result = (await PluginReloader.CheckReloadBuildAsync(settings, build, CancellationToken.None)).Message;
            Assert.StartsWith("Restart required", result);
            Assert.Contains("Built 1 project(s)", result);
            Assert.Contains("Live code untouched", result);
            // No live swap: the pre-existing instance is untouched, no new
            // instances appeared, and no ticks were stacked.
            Assert.Contains(before, ObjectRegistry.FilterBy(x => ReferenceEquals(x, before)));
            Assert.Equal(corosBefore, CountCoros(ticker));
        }
        finally { try { Directory.Delete(dir, true); } catch { } }
    }

    [Fact]
    public async Task BuildCheck_UpToDateSecondCallNeedsNoBuild()
    {
        using var env = GlobalTestEnv.Enter();
        var dir = StageGameDir("atheriz_rebuild_noop_");
        try
        {
            File.WriteAllText(Path.Combine(dir, "noopgame.csproj"), "<Project />");
            File.SetLastWriteTimeUtc(Path.Combine(dir, "noopgame.csproj"), DateTime.UtcNow.AddHours(-3));
            var settings = GameSettings(dir);
            int calls = 0;
            Task<bool> build(string csproj, CancellationToken ct)
            {
                calls++;
                var dllBytes = File.ReadAllBytes(typeof(PluginRebuildReloadTests).Assembly.Location);
                // Also stamp the project's own output, or the csproj would
                // stay stale and every reload would rebuild.
                var bin = Path.Combine(dir, "bin", "Release", "net11.0");
                Directory.CreateDirectory(bin);
                File.WriteAllBytes(Path.Combine(bin, "noopgame.dll"), dllBytes);
                return Task.FromResult(true);
            }
            var ticker = GlobalServices.GetAsyncTicker();
            var pool = GlobalServices.GetAsyncThreadPool();
            var first = (await PluginReloader.CheckReloadBuildAsync(settings, build, CancellationToken.None)).Message;
            Assert.StartsWith("Restart required", first);
            Assert.Contains("Built 1 project(s)", first);
            Assert.Equal(1, calls);
            // The build output predates the boot check record: the repeat is
            // a no-op and must not shell a build.
            Task<bool> mustNotBuild(string csproj, CancellationToken ct) =>
                throw new InvalidOperationException("no build should run when nothing changed");
            var second = (await PluginReloader.CheckReloadBuildAsync(settings, mustNotBuild, CancellationToken.None)).Message;
            Assert.Equal("Reload not needed; already up to date.", second);
        }
        finally { try { Directory.Delete(dir, true); } catch { } }
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task LiveReload_ChangesBehaviorOnTheConnectedPuppetAcrossBuilds()
    {
        using var env = GlobalTestEnv.Enter();
        var dir = StageGameDir("atheriz_rebuild_real_");
        try
        {
            var settings = GameSettings(dir);
            const string projectName = "minigame";
            WriteDotnetProject(dir, projectName, "startup");
            var project = Path.Combine(dir, projectName + ".csproj");
            Assert.True(await PluginBuilder.BuildAsync(project, CancellationToken.None));
            var output = Assert.IsType<string>(PluginBuilder.BuiltDllPath(project));
            using var startupStream = new MemoryStream(File.ReadAllBytes(output));
            var startup = System.Runtime.Loader.AssemblyLoadContext.Default.LoadFromStream(startupStream);
            var startupType = startup.GetType("MiniPlugin.ProbeWidget", throwOnError: true)!;
            var witness = Assert.IsAssignableFrom<GameObject>(Activator.CreateInstance(startupType));
            witness.Id = IdGenerator.GetUniqueId();
            witness.Name = "unsaved witness";
            Assert.Equal("0", witness.AtPreSay("count"));
            var resource = Assert.IsType<ReloadDependency>(startupType.GetProperty("Resource")!.GetValue(witness));
            var session = new Session { Puppet = witness };
            witness.Session = session;
            ObjectRegistry.AddObject(witness);

            foreach (var generation in new[] { AlphaGeneration, BetaGeneration })
            {
                WriteDotnetProject(dir, projectName, generation);
                var result = await PluginReloader.ReloadLiveAsync(settings);
                Assert.Equal(ReloadBuildDisposition.Reloaded, result.Disposition);
                var puppet = Assert.IsAssignableFrom<GameObject>(session.Puppet);
                Assert.Same(ObjectRegistry.GetSingle(witness.Id), puppet);
                Assert.Same(session, puppet.Session);
                Assert.Equal(witness.Name, puppet.Name);
                Assert.Same(resource, puppet.GetType().GetProperty("Resource")!.GetValue(puppet));
                Assert.Equal(generation + "hello" + (generation == AlphaGeneration ? 1 : 2), puppet.AtPreSay("hello"));
                Assert.Contains("Reload event: " + generation, puppet.PeekMessages());
            }
            var last = session.Puppet;
            Assert.Equal(ReloadBuildDisposition.UpToDate, (await PluginReloader.ReloadLiveAsync(settings)).Disposition);
            var source = Path.Combine(dir, "Probe.cs");
            File.WriteAllText(source, File.ReadAllText(source).Replace("public int Count;", "public long Count;", StringComparison.Ordinal));
            var incompatible = await PluginReloader.ReloadLiveAsync(settings);
            Assert.Equal(ReloadBuildDisposition.Failure, incompatible.Disposition);
            Assert.Contains("State.Count", incompatible.Message);
            Assert.Same(last, session.Puppet);
            Assert.Equal("2", session.Puppet!.AtPreSay("count"));

            File.AppendAllText(source, "invalid source");
            Assert.Equal(ReloadBuildDisposition.Failure, (await PluginReloader.ReloadLiveAsync(settings)).Disposition);
            Assert.Same(last, session.Puppet);
            Assert.Equal("2", session.Puppet!.AtPreSay("count"));
        }
        finally { try { Directory.Delete(dir, true); } catch { } }
    }

    [Fact]
    public void Restart_RestoresPersistedWorldStateWithoutDuplicateTicks()
    {
        // The restart leg of the reload flow: after a changed build reports
        // restart-required, an explicit restart restores the persisted world
        // and state with exactly one tick registration per tickable.
        using var env = GlobalTestEnv.Enter();
        var dir = StageGameDir("atheriz_restart_restore_");
        var settings = new AtherizSettings
        {
            SavePath = Path.Combine(dir, "save"),
            TimeSystemEnabled = false,
            AutosaveMinutes = 0,
            AutosaveOnShutdown = false,
            AutosaveOnReload = false,
        };
        try
        {
            var keeper = GameObject.Create("keepme");
            keeper.Desc = "a kept description";
            keeper.IsTickable = true;
            keeper.TickSeconds = 60;
            ObjectRegistry.AddObject(keeper);
            var failures = CheckpointWriter.WriteCheckpoint(settings, "save", forceNodes: true, includeTime: false);
            Assert.Empty(failures);
            var savedId = keeper.Id;

            // Explicit restart: shutdown, fresh-process emulation, startup.
            StartStop.DoShutdown(settings);
            ObjectRegistry.ClearAll();
            GlobalServices.Reset();
            StartStop.Reset();
            MapEdit.Reset();
            StartStop.DoStartup(null, null, settings);

            var restored = ObjectRegistry.FilterBy(o => o.Id == savedId);
            var single = Assert.Single(restored);
            Assert.Equal("keepme", single.Name);
            Assert.Equal("a kept description", single.Desc);
            var ticker = GlobalServices.GetAsyncTicker();
            try
            {
                Assert.Equal(1, ticker.Slots.Values.Sum(s => s.Coros.Count));
            }
            finally { ticker.Clear(); }
        }
        finally
        {
            StartStop.Reset();
            try { Directory.Delete(dir, true); } catch { }
        }
    }

    [Fact]
    public async Task ReloadCommand_ReportsFailedGameCompilation()
    {
        using var env = GlobalTestEnv.Enter();
        var dir = StageGameDir("atheriz_reload_verb_");
        var previous = AtherizSettings.Global;
        try
        {
            AtherizSettings.Global = GameSettings(dir);
            File.WriteAllText(Path.Combine(dir, "broken.csproj"), "<Project><broken>");
            Assert.Contains(PluginBuilder.FindBuildProjects(AtherizSettings.Global),
                project => Path.GetFileName(project) == "broken.csproj");
            var channel = Channel.Create("Server");
            var caller = GameObject.Create("reload operator", privilege: Privilege.Admin);
            new Atheriz.Core.Commands.LoggedIn.ReloadCommand().Run(caller, "");
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(25));
            while (!caller.PeekMessages().Any(message => message.Contains("broken.csproj", StringComparison.Ordinal)))
                await timer.WaitForNextTickAsync(deadline.Token);
            Assert.Contains(caller.PeekMessages(), message => message.Contains("build failed", StringComparison.Ordinal));
            var history = channel.History;
            Assert.Contains(history.SkipLast(1), message => message.Contains("broken.csproj", StringComparison.Ordinal));
            Assert.Contains(history[^1], caller.PeekMessages());
        }
        finally
        {
            AtherizSettings.Global = previous;
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public async Task CheckReloadBuild_ConcurrentCheckReportsBusyUntilBuildFinishes()
    {
        using var env = GlobalTestEnv.Enter();
        var dir = StageGameDir("atheriz_reload_busy_");
        try
        {
            var settings = GameSettings(dir);
            File.WriteAllText(Path.Combine(dir, "waiting.csproj"), "<Project />");
            var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            var building = PluginReloader.CheckReloadBuildAsync(settings, async (_, ct) =>
            {
                started.SetResult();
                return await release.Task.WaitAsync(ct);
            }, deadline.Token);
            try
            {
                await started.Task.WaitAsync(deadline.Token);
                var concurrent = await PluginReloader.CheckReloadBuildAsync(settings, deadline.Token);
                Assert.Equal(ReloadBuildDisposition.Busy, concurrent.Disposition);
            }
            finally { release.TrySetResult(false); }
            var result = await building.WaitAsync(deadline.Token);
            Assert.Equal(ReloadBuildDisposition.Failure, result.Disposition);
        }
        finally { Directory.Delete(dir, recursive: true); }
    }
}
