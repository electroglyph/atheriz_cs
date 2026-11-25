using System.Reflection;
using Atheriz.Core;
using Atheriz.Core.Persistence;
using Atheriz.Core.Plugins;
using Atheriz.Core.Settings;
using Atheriz.Server.Cli;

namespace Atheriz.Core.Tests.Features.Hosting;

// Reset template-fallback pins: the game host supplies the world setup
// through its typed bootstrap, which the engine CLI cannot construct. A
// game folder reset without a host bootstrap refuses rather than silently
// creating the template world; engine-only folders and host-driven resets
// proceed.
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
        // The engine CLI cannot construct game types: a discoverable
        // up-to-date game assembly proves this folder expects its own
        // world, which only the game host can set up.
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
    public async Task ResetAsync_EngineCliInGameFolder_RefusesWithoutCreatingWorld()
    {
        // End to end through the real wipe path: an engine-CLI reset inside
        // a game folder refuses after the wipe instead of layering the
        // template world on top. Returns before any server start, so no
        // ports bind and no daemon spawns. Runs with the staged dir as CWD
        // so it reads as a game folder (the markerless own-save-leaf
        // branch), like `reset` from a real game folder.
        var dir = StageGameDir("atheriz_resetbad_", "brokengame", "not a dll"u8.ToArray());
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
            Assert.False(File.Exists(Path.Combine(dir, "save", "database.sqlite3")));
        }
        finally { try { Directory.Delete(dir, true); } catch { } }
    }
}
