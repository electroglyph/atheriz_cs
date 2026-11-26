using Atheriz.Core.Commands;
using Atheriz.Core.Commands.UnloggedIn;
using Atheriz.Core.Globals;
using Atheriz.Core.Settings;
using Atheriz.Core.Tests;

namespace Atheriz.Core.Tests.Features.Objects;

// A disconnect-aborted guest wizard must release its cooldown reservation:
// the next guest attempt from the same host is not rate-limited.
[Collection("Ported")]
public sealed class WizardCooldownReleasedOnDisconnectTests
{
    [Fact]
    public async Task GuestWizard_DisconnectMidPrompt_ReleasesCooldownReservation()
    {
        using var env = GlobalTestEnv.Enter();
        var settings = AtherizSettings.Global;
        bool ogGuest = settings.GuestEnabled;
        int ogCooldown = settings.CreationCooldown;
        settings.GuestEnabled = true;
        settings.CreationCooldown = 60;
        CommandDispatcher.SetSettings(new AtherizSettings());
        try
        {
            var conn = new TestConnection("guest-disc") { ClientHost = "10.20.30.40" };
            var cmd = new GuestCommand();
            var task = cmd.RunAsync(conn);
            var deadline = DateTime.UtcNow.AddSeconds(5);
            while (conn.Session.InputFuture is null && DateTime.UtcNow < deadline)
                await Task.Delay(10);
            Assert.NotNull(conn.Session.InputFuture);
            conn.Session.AtDisconnect();
            await task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.True(CreationCooldownHelper.TryReserve(conn, "guest"));
            CreationCooldownHelper.Clear(conn, "guest");
        }
        finally
        {
            settings.GuestEnabled = ogGuest;
            settings.CreationCooldown = ogCooldown;
            CommandDispatcher.SetSettings(new AtherizSettings());
            ObjectRegistry.ClearAll();
        }
    }
}
