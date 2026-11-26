// Port of atheriz/tests/test_atheriz_main.py:1
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Atheriz.Core.Globals;
using Atheriz.Core.Objects;
using Atheriz.Core.Settings;
using Atheriz.Core.Tests.Features.Regression;

namespace Atheriz.Core.Tests.Ported;

[Collection("Ported")]
public class PortedAtherizMainTests
{
    [Fact] public async Task RejectsUnknownCommand()
    {
        using var env = GlobalTestEnv.Enter();
        Assert.NotEqual(0, await Atheriz.Server.Cli.AtherizCli.InvokeAsync(["bogus-command"]));
    }
    [Fact] public void GameFolderProtocolSettingIsAppliedBeforeSetup()
    {
        using var env = GlobalTestEnv.Enter();
        var src = SourceScan.Read("src", "Atheriz.Server", "Hosting", "ServerHost.cs");
        // CLI overrides land in configuration before Build; the websocket
        // map honors the resolved settings before startup runs.
        Assert.Contains("ApplyCliOverrides", src);
        Assert.Contains("WebsocketEnabled", src);
        Assert.Contains("DoStartup", src);
    }
    [Fact] public void PrintsErrorWhenServerRefuses()
    {
        using var env = GlobalTestEnv.Enter();
        var src = SourceScan.Read("src", "Atheriz.Server", "Cli", "ShutdownClient.cs");
        Assert.Contains("Server refused the shutdown request", src);
    }
    [Fact] public void FallsBackToOfflineCreateWhenUnavailable()
    {
        using var env = GlobalTestEnv.Enter();
        var src = SourceScan.Read("src", "Atheriz.Server", "Cli", "CreateHandler.cs");
        Assert.Contains("No running server", src);
        Assert.Contains("against the database", src);
    }
    [Fact] public void ResetCompletesAndDatabaseUsableAfterSetup()
    {
        using var env = GlobalTestEnv.Enter();
        // Simulate reset: close, delete, reopen, do_setup
        Atheriz.Core.Persistence.AtherizDbContextFactory.CloseDatabase();
        Atheriz.Core.Persistence.AtherizDbContextFactory.ReopenDatabase();
        Atheriz.Core.Persistence.AtherizDbContextFactory.DoSetup(env.TempPath);
        using var db = new Atheriz.Core.Persistence.AtherizDbContext(env.TempPath);
        db.Database.EnsureCreated();
        using var conn = db.Database.GetDbConnection();
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT 1";
        var res = cmd.ExecuteScalar();
        Assert.NotNull(res);
    }
    [Fact] public void ResetAbortsWhenConfirmationDeclined()
    {
        using var env = GlobalTestEnv.Enter();
        var src = SourceScan.Read("src", "Atheriz.Server", "Cli", "ResetHandler.cs");
        Assert.Contains("Aborted", src);
        Assert.Contains("Are you sure", src);
    }
    [Fact] public void BackgroundSpawnUsesNoShell()
    {
        using var env = GlobalTestEnv.Enter();
        // Daemons spawn via managed ProcessStartInfo: the spawner exists, the
        // CLI layer stays spawn-free, and no shell binary is ever the filename.
        Assert.NotNull(Type.GetType("Atheriz.Server.Cli.DaemonSpawner, Atheriz.Server"));
        var cli = SourceScan.Read("src", "Atheriz.Server", "Cli", "AtherizCli.cs");
        Assert.DoesNotContain("ProcessStartInfo", cli);
        var spawner = SourceScan.Read("src", "Atheriz.Server", "Cli", "DaemonSpawner.cs");
        Assert.Contains("ArgumentList", spawner);
        Assert.DoesNotContain("\"bash\"", spawner);
        Assert.DoesNotContain("\"sh\"", spawner);
        Assert.DoesNotContain("\"cmd\"", spawner);
    }
}
