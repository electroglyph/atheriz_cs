using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using System.Reflection;
using Atheriz.Core;
using Atheriz.Core.Persistence;
using Atheriz.Core.Plugins;
using Atheriz.Core.Settings;
using Atheriz.Server.Cli;

namespace Atheriz.Core.Tests.Features.Hosting;

[Collection("Ported")]
public class ResetFallbackTests
{
    private sealed class StubBootstrap : GameBootstrap
    {
        public override IGameSetup? CreateSetup() => null;
    }

    private static void SetEffectiveSettings(AtherizSettings? settings)
    {
        var f = typeof(StopHandler).GetField("_effectiveCache", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static);
        Assert.NotNull(f);
        f!.SetValue(null, settings);
    }

    private static string StageGameDir(string prefix, string name, byte[]? dllBytes)
    {
        var dir = Path.Combine(Path.GetTempPath(), prefix + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var csproj = Path.Combine(dir, name + ".csproj");
        File.WriteAllText(csproj, "<Project></Project>");
        File.SetLastWriteTimeUtc(csproj, DateTime.UtcNow.AddMinutes(-5));
        if (dllBytes is not null)
        {
            var binDir = Path.Combine(dir, "bin", "Release", "net11.0");
            Directory.CreateDirectory(binDir);
            var dllPath = Path.Combine(binDir, name + ".dll");
            File.WriteAllBytes(dllPath, dllBytes);
            File.SetLastWriteTimeUtc(dllPath, DateTime.UtcNow);
        }
        return dir;
    }

    [Fact]
    public void TemplateFallbackRefused_NoGameProject_Proceeds()
    {
        using var env = GlobalTestEnv.Enter();
        var dir = Path.Combine(Path.GetTempPath(), "atheriz_resetfb_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var settings = new AtherizSettings { SavePath = Path.Combine(dir, "save") };
            Assert.False(ResetHandler.TemplateFallbackRefused(settings, bootstrap: null, gameProject: null));
            Assert.False(ResetHandler.TemplateFallbackRefused(settings, new StubBootstrap(), gameProject: null));
        }
        finally { try { Directory.Delete(dir, true); } catch { } }
    }

    [Fact]
    public void TemplateFallbackRefused_EngineCliWithDiscoverableGame_Refuses()
    {
        using var env = GlobalTestEnv.Enter();
        var payload = File.ReadAllBytes(typeof(MyGame.GameSettings).Assembly.Location);
        var dir = StageGameDir("atheriz_resetfb_", "setupfree", payload);
        try
        {
            var settings = new AtherizSettings { SavePath = Path.Combine(dir, "save") };
            Assert.True(ResetHandler.TemplateFallbackRefused(settings, bootstrap: null, gameProject: "setupfree"));
        }
        finally { try { Directory.Delete(dir, true); } catch { } }
    }

    [Fact]
    public void TemplateFallbackRefused_HostBootstrapWithGame_Proceeds()
    {
        // The same folder reset through the game host proceeds: the typed
        // bootstrap supplies the setup, so no template surprise is possible.
        using var env = GlobalTestEnv.Enter();
        var payload = File.ReadAllBytes(typeof(MyGame.GameSettings).Assembly.Location);
        var dir = StageGameDir("atheriz_resetfb_", "setupfree", payload);
        try
        {
            var settings = new AtherizSettings { SavePath = Path.Combine(dir, "save") };
            Assert.False(ResetHandler.TemplateFallbackRefused(settings, new StubBootstrap(), gameProject: "setupfree"));
        }
        finally { try { Directory.Delete(dir, true); } catch { } }
    }

    [Fact]
    public void TemplateFallbackRefused_MissingAssembly_Proceeds()
    {
        // Project with no built dll: nothing discoverable, so there is no
        // game world to protect — the earlier WorldCanBeRebuilt gate owns
        // the refusal, not this fallback check.
        using var env = GlobalTestEnv.Enter();
        var dir = StageGameDir("atheriz_resetfb_", "nodll", dllBytes: null);
        try
        {
            var settings = new AtherizSettings { SavePath = Path.Combine(dir, "save") };
            Assert.False(ResetHandler.TemplateFallbackRefused(settings, bootstrap: null, gameProject: "nodll"));
        }
        finally { try { Directory.Delete(dir, true); } catch { } }
    }

    [Fact]
    public void EngineCliDiscoversWorldSetupWithoutAGeneratedBootstrap()
    {
        using var env = GlobalTestEnv.Enter();
        var dir = StageGameDir("atheriz_reset_", "world", dllBytes: null);
        try
        {
            var output = Path.Combine(dir, "bin", "Release", "net11.0");
            Directory.CreateDirectory(output);
            var source = """
                using Atheriz.Core;
                public class WorldSetup : IGameSetup
                {
                    public void DoSetup(SetupOptions options) =>
                        System.IO.File.WriteAllText(System.IO.Path.Combine(options.SavePath, "world.txt"), "custom world");
                }
                """;
            var references = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!)
                .Split(Path.PathSeparator).Select(path => MetadataReference.CreateFromFile(path));
            var compilation = CSharpCompilation.Create("world", [CSharpSyntaxTree.ParseText(source)], references,
                new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
            var emit = compilation.Emit(Path.Combine(output, "world.dll"));
            Assert.True(emit.Success, string.Join(Environment.NewLine, emit.Diagnostics));

            var settings = new AtherizSettings { SavePath = Path.Combine(dir, "save") };
            var game = PluginReloader.DiscoverResetSetup(settings);
            InitialSetup.RunSetup(new SetupOptions(dir, Prompt: false), Assert.IsAssignableFrom<IGameSetup>(game));
            Assert.Equal("custom world", File.ReadAllText(Path.Combine(dir, "world.txt")));
        }
        finally { Directory.Delete(dir, recursive: true); }
    }

    [Fact]
    public async Task ResetAsync_EngineCliInGameFolder_PreservesExistingWorld()
    {
        var payload = File.ReadAllBytes(typeof(MyGame.GameSettings).Assembly.Location);
        var dir = StageGameDir("atheriz_reset_", "game", payload);
        File.WriteAllText(Path.Combine(dir, "GameSettings.cs"), "// game");
        File.SetLastWriteTimeUtc(Path.Combine(dir, "GameSettings.cs"), DateTime.UtcNow.AddMinutes(-5));
        var origCwd = Directory.GetCurrentDirectory();
        Directory.SetCurrentDirectory(dir);
        var settings = new AtherizSettings
        {
            SavePath = Path.Combine(dir, "save"),
            SecretPath = Path.Combine(dir, "secret"),
            WebserverPort = 39411,
            TelnetEnabled = false,
        };
        AtherizDbContextFactory.DoSetup(settings.SavePath);
        var database = Path.Combine(settings.SavePath, "database.sqlite3");
        var original = File.ReadAllBytes(database);
        SetEffectiveSettings(settings);
        var sb = new StringWriter();
        var origOut = Console.Out;
        var origErr = Console.Error;
        var origIn = Console.In;
        Console.SetOut(sb);
        Console.SetError(sb);
        Console.SetIn(new StringReader("y" + Environment.NewLine));
        int rc;
        try
        {
            rc = await ResetHandler.ResetAsync(null, null);
        }
        finally
        {
            Console.SetOut(origOut);
            Console.SetError(origErr);
            Console.SetIn(origIn);
            SetEffectiveSettings(null);
            try { Directory.SetCurrentDirectory(origCwd); } catch { }
            try { AtherizDbContext.ReopenDatabase(); } catch { }
            try { AtherizDbContextFactory.ReopenDatabase(); } catch { }
        }
        try
        {
            Assert.Equal(1, rc);
            Assert.Contains("could not be created", sb.ToString());
            Assert.Equal(original, File.ReadAllBytes(database));
        }
        finally { try { Directory.Delete(dir, true); } catch { } }
    }
}
