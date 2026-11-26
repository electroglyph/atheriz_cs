using System.Reflection;
using Atheriz.Core.Plugins;
using Atheriz.Core.Settings;
using Atheriz.Server.Cli;

namespace Atheriz.Core.Tests.Features.Hosting;

// A restart must abort when the running server refuses the shutdown request:
// discarding the rejection and SIGKILLing the verified live PID afterwards
// turns a refused stop into an unauthorized kill.
[Collection("Ported")]
public class RestartAuthAbortTests
{
    private static void SetEffectiveSettings(AtherizSettings? settings)
    {
        var f = typeof(StopHandler).GetField("_effectiveCache", BindingFlags.NonPublic | BindingFlags.Static);
        Assert.NotNull(f);
        f!.SetValue(null, settings);
    }

    [Fact]
    public async Task Restart_AuthRejected_AbortsWithoutTouchingLiveServer()
    {
        var gameDir = Path.Combine(Path.GetTempPath(), "atheriz_restartauth_" + Guid.NewGuid().ToString("N"));
        var saveDir = Path.Combine(gameDir, "save");
        Directory.CreateDirectory(saveDir);
        SetEffectiveSettings(new AtherizSettings { SavePath = saveDir, SecretPath = Path.Combine(gameDir, "secret") });
        var origOut = Console.Out;
        var captured = new StringWriter();
        try
        {
            Console.SetOut(captured);
            var rc = await RestartHandler.RestartAsync(null, null, null, foreground: true,
                buildAll: (_, _) => Task.FromResult(new BuildCoordinator.BuildAllResult(true, false, 0, "ok")),
                stopAsync: _ => Task.FromResult(new StopOutcome(0, AuthRejected: true)));
            Assert.Equal(1, rc);
            Assert.Contains("refus", captured.ToString(), StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            Console.SetOut(origOut);
            SetEffectiveSettings(null);
            try { Directory.Delete(gameDir, true); } catch { }
        }
    }
}
