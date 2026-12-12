using System.Diagnostics;
using System.Reflection;
using System.Runtime.Versioning;
using Atheriz.Server.Infrastructure;

namespace Atheriz.Core.Tests.Features.Hosting;

[Collection("Ported")]
public class GameHostLauncherTests
{
    [Fact]
    public async Task Launcher_StopRunsBuiltHostWithoutBuildingGameSources()
    {
        if (!OperatingSystem.IsLinux()) return;

        var log = await RunLauncher("stop");

        Assert.Single(log);
        Assert.EndsWith("hostgame.Host.dll stop", log[0], StringComparison.Ordinal);
    }

    [Fact]
    public async Task Launcher_StartBuildsGameHostBeforeRunningIt()
    {
        if (!OperatingSystem.IsLinux()) return;

        var log = await RunLauncher("start");

        Assert.Equal(2, log.Length);
        Assert.Contains("build", log[0], StringComparison.Ordinal);
        Assert.EndsWith("hostgame.Host.dll start", log[1], StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("restart")]
    [InlineData("reload")]
    public async Task Launcher_LeavesBuildToRunningGateway(string command)
    {
        if (!OperatingSystem.IsLinux()) return;

        var log = await RunLauncher(command, gateway: true);
        Assert.EndsWith($"hostgame.Host.dll {command}", Assert.Single(log), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Launcher_RecognizesGatewayInCustomSaveDirectory()
    {
        if (!OperatingSystem.IsLinux()) return;

        var log = await RunLauncher("restart", gateway: true, saveDirectory: "another save");
        Assert.EndsWith("hostgame.Host.dll restart", Assert.Single(log), StringComparison.Ordinal);
    }

    [SupportedOSPlatform("linux")]
    private static async Task<string[]> RunLauncher(string command, bool gateway = false, string saveDirectory = "save")
    {
        var root = Path.Combine(Path.GetTempPath(), "atheriz_host_launcher_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        if (gateway)
        {
            Directory.CreateDirectory(Path.Combine(root, saveDirectory));
            File.WriteAllText(Path.Combine(root, saveDirectory, "gateway.pid"), Environment.ProcessId.ToString());
        }
        var outputDirectory = Path.Combine(root, "bin", "Release", "net11.0");
        Directory.CreateDirectory(outputDirectory);
        File.WriteAllText(Path.Combine(root, "hostgame.Host.csproj"), "<Project />");
        File.WriteAllText(Path.Combine(outputDirectory, "hostgame.Host.dll"), "probe");
        var logPath = Path.Combine(root, "dotnet.log");
        var dotnet = Path.Combine(root, "dotnet");
        File.WriteAllText(dotnet, """
            #!/usr/bin/env bash
            printf '%s\n' "$*" >> "$DOTNET_LOG"
            """);
        File.SetUnixFileMode(dotnet, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        var wrapperMethod = typeof(GameTemplateGenerator).GetMethod("ShWrapper", BindingFlags.NonPublic | BindingFlags.Static)!;
        var wrapper = (string)wrapperMethod.Invoke(null, [root, "hostgame"])!;
        var wrapperPath = Path.Combine(root, "atheriz.sh");
        File.WriteAllText(wrapperPath, wrapper);
        File.SetUnixFileMode(wrapperPath, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        try
        {
            var startInfo = new ProcessStartInfo("bash")
            {
                WorkingDirectory = root,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            startInfo.ArgumentList.Add(wrapperPath);
            startInfo.ArgumentList.Add(command);
            startInfo.Environment["PATH"] = root + Path.PathSeparator + Environment.GetEnvironmentVariable("PATH");
            if (saveDirectory != "save") startInfo.Environment["Atheriz__SavePath"] = saveDirectory;
            startInfo.Environment["DOTNET_LOG"] = logPath;
            using var process = Process.Start(startInfo)!;
            var stdout = process.StandardOutput.ReadToEndAsync();
            var stderr = process.StandardError.ReadToEndAsync();
            await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
            Assert.True(process.ExitCode == 0, $"{await stdout}\n{await stderr}");
            return File.ReadAllLines(logPath);
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); } catch { }
        }
    }
}
