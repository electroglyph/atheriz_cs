using Atheriz.Core.Globals;
using Atheriz.Core.Objects;
using Atheriz.Core.Tests;

namespace Atheriz.Core.Tests.Features.Objects;

internal sealed partial class ThrowingPreHearScript : Script
{
    [Before]
    public void at_pre_hear(GameObject emitter, string desc, string msg, double loudness, bool isSay) =>
        throw new InvalidOperationException("pre-hear boom");
}

// A throwing sound pre-hook keeps the permissive result but is logged loudly
// instead of hiding behind a silent success.
[Collection("Ported")]
public sealed class ThrowingSoundPreHookLogsTests
{
    [Fact]
    public void AtPreHear_ThrowingHook_ReturnsOkAndLogs()
    {
        using var env = GlobalTestEnv.Enter();
        using var cap = new CaptureAtherizLog();
        var obj = GameObject.Create("listener");
        ObjectRegistry.AddObject(obj);
        var emitter = GameObject.Create("emitter");
        ObjectRegistry.AddObject(emitter);
        new ThrowingPreHearScript().InstallHooks(obj);

        var result = obj.AtPreHear(emitter, "a hum", "hello", 50.0, false);

        Assert.True(result.ok);
        Assert.Contains("pre-hear boom", cap.Read(), StringComparison.Ordinal);
    }
}
