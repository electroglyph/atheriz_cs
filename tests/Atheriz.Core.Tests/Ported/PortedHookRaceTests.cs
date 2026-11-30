using Atheriz.Core.Objects;

namespace Atheriz.Core.Tests.Ported;

[Collection("Ported")]
public class PortedHookRaceTests
{
    [Fact]
    public async Task HookDispatchSnapshotsBeforeConcurrentMutation()
    {
        var target = new GameObject();
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        int newCalls = 0;
        target.InstallHook("run", HookBinding.Before("run", (Action)(() =>
        {
            entered.Set();
            Assert.True(release.Wait(TimeSpan.FromSeconds(5)));
        })));
        var running = Task.Run(() => target.Hookable("run", () => 0));
        try
        {
            Assert.True(entered.Wait(TimeSpan.FromSeconds(5)));
            await Task.Run(() => target.InstallHook("run", HookBinding.Before("run",
                (Action)(() => Interlocked.Increment(ref newCalls))))).WaitAsync(TimeSpan.FromSeconds(4));
        }
        finally
        {
            release.Set();
            await running.WaitAsync(TimeSpan.FromSeconds(5));
        }
        Assert.Equal(0, newCalls);
        target.Hookable("run", () => 0);
        Assert.Equal(1, newCalls);
    }
}
