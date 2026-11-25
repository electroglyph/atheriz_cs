using Atheriz.Core;
using Atheriz.Core.Tests;

namespace Atheriz.Core.Tests.Features.Plugins;

// World-creation dispatch pins: reset/new run the game setup handed over
// from the typed host bootstrap when present, else the engine template.
// No game types here — a local stub. The game value rides an explicit
// parameter, so these tests pass it directly with no global save/restore.
[Collection("Ported")]
public class GameSetupDispatchTests
{
    private sealed class StubSetup : IGameSetup
    {
        public List<string> Calls = [];
        public void DoSetup(SetupOptions options)
            => Calls.Add(string.Join("|", options.SavePath, options.Username, options.Password, options.SecretPath, options.Prompt));
    }

    [Fact]
    public void RunSetup_GameRegistered_UsesGameSetup()
    {
        using var env = GlobalTestEnv.Enter();
        var stub = new StubSetup();
        InitialSetup.RunSetup(new SetupOptions("somedir/save", "u", "p", "somedir/secret", Prompt: false), stub);
        Assert.Single(stub.Calls);
        Assert.Contains("somedir/save|u|p|somedir/secret|False", stub.Calls[0]);
    }

    [Fact]
    public void RunSetup_NoGame_FallsBackToTemplate()
    {
        using var env = GlobalTestEnv.Enter();
        // Template setup into a temp dir must not throw and must build limbo.
        string dir = Path.Combine(Path.GetTempPath(), "setup_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            InitialSetup.RunSetup(new SetupOptions(Path.Combine(dir, "save"), Prompt: false));
            Assert.True(Directory.Exists(Path.Combine(dir, "save")));
        }
        finally { try { Directory.Delete(dir, true); } catch { } }
    }
}
