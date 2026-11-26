using Atheriz.Core.Objects;
using Atheriz.Core.Tests;

namespace Atheriz.Core.Tests.Features.Objects;

// Cancelling the menu wait ends the menu promptly instead of holding until
// the full prompt timeout elapses.
[Collection("Ported")]
public sealed class MenuObservesCancellationTests
{
    private static Task<(string, List<Choice>)> Start(MenuContext c) =>
        Task.FromResult<(string, List<Choice>)>(("Choose", new List<Choice> { new("1", "One", null) }));

    [Fact]
    public async Task RunAsync_CancelledDuringWait_ReturnsPromptly()
    {
        using var env = GlobalTestEnv.Enter();
        var session = new Session();
        var engine = new MenuEngine(session, Start);
        using var cts = new CancellationTokenSource();
        var runTask = engine.RunAsync(session, TimeSpan.FromSeconds(30), cts.Token);
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (session.InputFuture is null && DateTime.UtcNow < deadline)
            await Task.Delay(10);
        Assert.NotNull(session.InputFuture);
        cts.Cancel();
        var completed = await Task.WhenAny(runTask, Task.Delay(TimeSpan.FromSeconds(5)));
        Assert.Same(runTask, completed);
        Assert.False(await runTask);
    }
}
