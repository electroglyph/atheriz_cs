using Atheriz.Core.Tests;
using Atheriz.Server.Infrastructure;

namespace Atheriz.Core.Tests.Features.Hosting;

[Collection("Ported")]
public class GameHostScaffoldTests
{
    [Fact]
    public void Scaffold_CmdHostBranchReportsLiveExitCode()
    {
        // The host branch runs inside a parenthesized block, where a
        // parse-time %errorlevel% would report the code from before the
        // host ran. Scope to the host-DLL block: it must branch on the
        // live code instead of echoing the stale expansion.
        using var env = GlobalTestEnv.Enter();
        var oldUser = Environment.GetEnvironmentVariable("ATHERIZ_SUPERUSER_USERNAME");
        var oldPassword = Environment.GetEnvironmentVariable("ATHERIZ_SUPERUSER_PASSWORD");
        Environment.SetEnvironmentVariable("ATHERIZ_SUPERUSER_USERNAME", "hostadmin");
        Environment.SetEnvironmentVariable("ATHERIZ_SUPERUSER_PASSWORD", "hostPass123");
        var root = Path.Combine(Path.GetTempPath(), "atheriz_host_exitcode_" + Guid.NewGuid().ToString("N"));
        var folder = Path.Combine(root, "hostgame");
        try
        {
            Assert.True(GameTemplateGenerator.CreateGameFolder(folder, "hostgame", overwrite: true));
            var cmd = File.ReadAllText(Path.Combine(folder, "atheriz.cmd"));
            var hostAt = cmd.IndexOf("set \"HOST_DLL=", StringComparison.Ordinal);
            Assert.True(hostAt >= 0);
            var tail = cmd.IndexOf("No host binary yet", hostAt, StringComparison.Ordinal);
            Assert.True(tail > hostAt);
            var block = cmd[hostAt..tail];
            Assert.DoesNotContain("exit /b %errorlevel%", block, StringComparison.Ordinal);
            Assert.Contains("if errorlevel 1", block, StringComparison.Ordinal);
        }
        finally
        {
            Environment.SetEnvironmentVariable("ATHERIZ_SUPERUSER_USERNAME", oldUser);
            Environment.SetEnvironmentVariable("ATHERIZ_SUPERUSER_PASSWORD", oldPassword);
            try { Directory.Delete(root, recursive: true); } catch { }
        }
    }

    [Fact]
    public void Scaffold_UsesLauncherEngineRootForChildReferences()
    {
        using var env = GlobalTestEnv.Enter();
        var oldUser = Environment.GetEnvironmentVariable("ATHERIZ_SUPERUSER_USERNAME");
        var oldPassword = Environment.GetEnvironmentVariable("ATHERIZ_SUPERUSER_PASSWORD");
        var oldRoot = Environment.GetEnvironmentVariable("ATHERIZ_ROOT");
        var root = Path.Combine(Path.GetTempPath(), "atheriz_host_root_" + Guid.NewGuid().ToString("N"));
        var engineRoot = Path.Combine(root, "engine");
        var folder = Path.Combine(root, "hostgame");
        foreach (var project in new[] { "Atheriz.Core", "Atheriz.Server", "Atheriz.HookGen", "Atheriz.PluginGen" })
        {
            var directory = Path.Combine(engineRoot, "src", project);
            Directory.CreateDirectory(directory);
            File.WriteAllText(Path.Combine(directory, $"{project}.csproj"), "<Project />");
        }
        Environment.SetEnvironmentVariable("ATHERIZ_SUPERUSER_USERNAME", "hostadmin");
        Environment.SetEnvironmentVariable("ATHERIZ_SUPERUSER_PASSWORD", "hostPass123");
        Environment.SetEnvironmentVariable("ATHERIZ_ROOT", engineRoot);
        try
        {
            Assert.True(GameTemplateGenerator.CreateGameFolder(folder, "hostgame", overwrite: true));

            var expected = Path.GetRelativePath(folder, Path.Combine(engineRoot, "src", "Atheriz.Core", "Atheriz.Core.csproj"));
            var project = File.ReadAllText(Path.Combine(folder, "hostgame.csproj"));
            Assert.Contains(expected, project, StringComparison.Ordinal);
            Assert.DoesNotContain("PackageReference Include=\"Atheriz.Core\"", project, StringComparison.Ordinal);
            var program = File.ReadAllText(Path.Combine(folder, "HostProgram.cs"));
            Assert.Contains(engineRoot, program, StringComparison.Ordinal);
        }
        finally
        {
            Environment.SetEnvironmentVariable("ATHERIZ_SUPERUSER_USERNAME", oldUser);
            Environment.SetEnvironmentVariable("ATHERIZ_SUPERUSER_PASSWORD", oldPassword);
            Environment.SetEnvironmentVariable("ATHERIZ_ROOT", oldRoot);
            try { Directory.Delete(root, recursive: true); } catch { }
        }
    }

    [Fact]
    public void Scaffold_EmitsTypedGameHostProjectAndEntryPoint()
    {
        using var env = GlobalTestEnv.Enter();
        var oldUser = Environment.GetEnvironmentVariable("ATHERIZ_SUPERUSER_USERNAME");
        var oldPassword = Environment.GetEnvironmentVariable("ATHERIZ_SUPERUSER_PASSWORD");
        Environment.SetEnvironmentVariable("ATHERIZ_SUPERUSER_USERNAME", "hostadmin");
        Environment.SetEnvironmentVariable("ATHERIZ_SUPERUSER_PASSWORD", "hostPass123");
        var root = Path.Combine(Path.GetTempPath(), "atheriz_host_scaffold_" + Guid.NewGuid().ToString("N"));
        var folder = Path.Combine(root, "hostgame");
        try
        {
            Assert.True(GameTemplateGenerator.CreateGameFolder(folder, "hostgame", overwrite: true));

            var project = File.ReadAllText(Path.Combine(folder, "hostgame.Host.csproj"));
            Assert.Contains("<OutputType>Exe</OutputType>", project, StringComparison.Ordinal);
            Assert.Contains("<EnableDefaultCompileItems>false</EnableDefaultCompileItems>", project, StringComparison.Ordinal);
            Assert.Contains("<Compile Include=\"HostProgram.cs\" />", project, StringComparison.Ordinal);
            Assert.Contains("hostgame.csproj", project, StringComparison.Ordinal);
            Assert.Contains("Atheriz.Core.csproj", project, StringComparison.Ordinal);
            Assert.Contains("Atheriz.Server.csproj", project, StringComparison.Ordinal);
            Assert.Contains("<FrameworkReference Include=\"Microsoft.AspNetCore.App\" />", project, StringComparison.Ordinal);

            var gameProject = File.ReadAllText(Path.Combine(folder, "hostgame.csproj"));
            Assert.Contains("<Compile Remove=\"HostProgram.cs\" />", gameProject, StringComparison.Ordinal);

            var program = File.ReadAllText(Path.Combine(folder, "HostProgram.cs"));
            Assert.Contains("new GeneratedGameBootstrap()", program, StringComparison.Ordinal);
            Assert.Contains("AtherizCli.InvokeAsync", program, StringComparison.Ordinal);

            var launcher = File.ReadAllText(Path.Combine(folder, "atheriz.sh"));
            Assert.Contains("hostgame.Host.csproj", launcher, StringComparison.Ordinal);
            Assert.Contains("hostgame.Host.dll", launcher, StringComparison.Ordinal);
        }
        finally
        {
            Environment.SetEnvironmentVariable("ATHERIZ_SUPERUSER_USERNAME", oldUser);
            Environment.SetEnvironmentVariable("ATHERIZ_SUPERUSER_PASSWORD", oldPassword);
            try { Directory.Delete(root, recursive: true); } catch { }
        }
    }

    [Fact]
    public void Scaffold_LaunchersFallBackToEngineWhenHostUnbuilt()
    {
        // A fresh `new` scaffolds the host project but never builds it, so a
        // bootstrap-free command (stop) must reach the engine instead of
        // refusing with "run ./build.sh first" — only game-code commands
        // (start/restart/reset/new/setup/takeover) keep the hard error.
        using var env = GlobalTestEnv.Enter();
        var oldUser = Environment.GetEnvironmentVariable("ATHERIZ_SUPERUSER_USERNAME");
        var oldPassword = Environment.GetEnvironmentVariable("ATHERIZ_SUPERUSER_PASSWORD");
        Environment.SetEnvironmentVariable("ATHERIZ_SUPERUSER_USERNAME", "hostadmin");
        Environment.SetEnvironmentVariable("ATHERIZ_SUPERUSER_PASSWORD", "hostPass123");
        var root = Path.Combine(Path.GetTempPath(), "atheriz_host_fallback_" + Guid.NewGuid().ToString("N"));
        var folder = Path.Combine(root, "hostgame");
        try
        {
            Assert.True(GameTemplateGenerator.CreateGameFolder(folder, "hostgame", overwrite: true));

            var sh = File.ReadAllText(Path.Combine(folder, "atheriz.sh"));
            Assert.Contains("start|restart|reset|new|setup|takeover", sh, StringComparison.Ordinal);
            Assert.Contains("on the engine", sh, StringComparison.Ordinal);

            var cmd = File.ReadAllText(Path.Combine(folder, "atheriz.cmd"));
            Assert.Contains("NEEDS_HOST", cmd, StringComparison.Ordinal);
            Assert.Contains("on the engine", cmd, StringComparison.Ordinal);

            var ps1 = File.ReadAllText(Path.Combine(folder, "atheriz.ps1"));
            Assert.Contains("'start', 'restart', 'reset', 'new', 'setup', 'takeover'", ps1, StringComparison.Ordinal);
            Assert.Contains("on the engine", ps1, StringComparison.Ordinal);
        }
        finally
        {
            Environment.SetEnvironmentVariable("ATHERIZ_SUPERUSER_USERNAME", oldUser);
            Environment.SetEnvironmentVariable("ATHERIZ_SUPERUSER_PASSWORD", oldPassword);
            try { Directory.Delete(root, recursive: true); } catch { }
        }
    }

    [Fact]
    public void Scaffold_SuccessBannerNamesNextCdStep()
    {
        // `new` cannot move the operator's shell (child-process boundary),
        // so the banner must say so and name the follow-up explicitly.
        using var env = GlobalTestEnv.Enter();
        var oldUser = Environment.GetEnvironmentVariable("ATHERIZ_SUPERUSER_USERNAME");
        var oldPassword = Environment.GetEnvironmentVariable("ATHERIZ_SUPERUSER_PASSWORD");
        Environment.SetEnvironmentVariable("ATHERIZ_SUPERUSER_USERNAME", "hostadmin");
        Environment.SetEnvironmentVariable("ATHERIZ_SUPERUSER_PASSWORD", "hostPass123");
        var root = Path.Combine(Path.GetTempPath(), "atheriz_host_cdhint_" + Guid.NewGuid().ToString("N"));
        var folder = Path.Combine(root, "hostgame");
        var previous = Console.Out;
        var capture = new StringWriter();
        try
        {
            Console.SetOut(capture);
            Assert.True(GameTemplateGenerator.CreateGameFolder(folder, "hostgame", overwrite: true));
            var output = capture.ToString();
            Assert.Contains("land in it with: cd ", output, StringComparison.Ordinal);
        }
        finally
        {
            Console.SetOut(previous);
            Environment.SetEnvironmentVariable("ATHERIZ_SUPERUSER_USERNAME", oldUser);
            Environment.SetEnvironmentVariable("ATHERIZ_SUPERUSER_PASSWORD", oldPassword);
            try { Directory.Delete(root, recursive: true); } catch { }
        }
    }
}
