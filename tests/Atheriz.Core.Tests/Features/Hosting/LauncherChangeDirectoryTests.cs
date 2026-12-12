using System.Diagnostics;
using Atheriz.Server.Infrastructure;

namespace Atheriz.Core.Tests.Features.Hosting;

// `new` lands the shell in the created game on success, in every launcher:
// sourced .sh (bash/zsh), .cmd and .ps1 (which share the interactive
// interpreter), and the fish wrapper. An executed .sh cannot move its
// parent (child-process boundary) and only prints the follow-up.
[Collection("Ported")]
public class LauncherChangeDirectoryTests
{
    private static IDisposable SuperuserEnv(string user, string pass)
    {
        var oldUser = Environment.GetEnvironmentVariable("ATHERIZ_SUPERUSER_USERNAME");
        var oldPass = Environment.GetEnvironmentVariable("ATHERIZ_SUPERUSER_PASSWORD");
        Environment.SetEnvironmentVariable("ATHERIZ_SUPERUSER_USERNAME", user);
        Environment.SetEnvironmentVariable("ATHERIZ_SUPERUSER_PASSWORD", pass);
        return new RestoreEnv(oldUser, oldPass, Atheriz.Core.Globals.SaltProvider.CurrentSaltForTests);
    }

    private sealed class RestoreEnv(string? user, string? pass, string? salt) : IDisposable
    {
        public void Dispose()
        {
            Atheriz.Core.Globals.SaltProvider.Clear();
            if (salt is not null) Atheriz.Core.Globals.SaltProvider.SetSalt(salt);
            Environment.SetEnvironmentVariable("ATHERIZ_SUPERUSER_USERNAME", user);
            Environment.SetEnvironmentVariable("ATHERIZ_SUPERUSER_PASSWORD", pass);
        }
    }

    private static string FreshFolder(string prefix, string name)
    {
        var root = Path.Combine(Path.GetTempPath(), prefix + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        return Path.Combine(root, name);
    }

    private static string EngineRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        for (var i = 0; i < 12 && dir is not null; i++, dir = dir.Parent)
        {
            if (File.Exists(Path.Combine(dir.FullName, "atheriz.sh"))
                && File.Exists(Path.Combine(dir.FullName, "Directory.Build.props")))
                return dir.FullName;
        }
        throw new InvalidOperationException("engine checkout not found above test binaries");
    }

    [Fact]
    public void EngineLaunchers_LandShellOnNew()
    {
        var root = EngineRoot();
        var sh = File.ReadAllText(Path.Combine(root, "atheriz.sh"));
        Assert.Contains("__atheriz_land_in_new_game", sh, StringComparison.Ordinal);
        Assert.Contains("__atheriz_new_shell", sh, StringComparison.Ordinal);
        Assert.Contains("Entering a new", sh, StringComparison.Ordinal);
        Assert.Contains("ATHERIZ_SOURCED_CHILD", sh, StringComparison.Ordinal);
        Assert.Contains("BASH_SOURCE", sh, StringComparison.Ordinal);
        var cmd = File.ReadAllText(Path.Combine(root, "atheriz.cmd"));
        Assert.Contains("cd_after_new", cmd, StringComparison.Ordinal);
        Assert.Contains("cd /d", cmd, StringComparison.Ordinal);
        Assert.Contains(":run_new", cmd, StringComparison.Ordinal);
        var ps1 = File.ReadAllText(Path.Combine(root, "atheriz.ps1"));
        Assert.Contains("Move-ToNewGame", ps1, StringComparison.Ordinal);
        Assert.Contains("Set-Location", ps1, StringComparison.Ordinal);
        var fish = File.ReadAllText(Path.Combine(root, "atheriz.fish"));
        Assert.Contains("function atheriz", fish, StringComparison.Ordinal);
    }

    [Fact]
    public void Scaffold_PerGameLaunchersLandShellOnNew()
    {
        var folder = FreshFolder("atheriz_land_", "landgame");
        using (SuperuserEnv("landadmin", "landPass123"))
        {
            try
            {
                Assert.True(GameTemplateGenerator.CreateGameFolder(folder, "landgame", overwrite: true));
                var sh = File.ReadAllText(Path.Combine(folder, "atheriz.sh"));
                Assert.Contains("__atheriz_land_in_new_game", sh, StringComparison.Ordinal);
                Assert.Contains("__atheriz_new_shell", sh, StringComparison.Ordinal);
                Assert.Contains("Entering a new", sh, StringComparison.Ordinal);
                Assert.Contains("BASH_SOURCE", sh, StringComparison.Ordinal);
                var cmd = File.ReadAllText(Path.Combine(folder, "atheriz.cmd"));
                Assert.Contains("cd_after_new", cmd, StringComparison.Ordinal);
                Assert.Contains("cd /d", cmd, StringComparison.Ordinal);
                Assert.Contains(":run_new", cmd, StringComparison.Ordinal);
                var ps1 = File.ReadAllText(Path.Combine(folder, "atheriz.ps1"));
                Assert.Contains("Move-ToNewGame", ps1, StringComparison.Ordinal);
                Assert.Contains("Set-Location", ps1, StringComparison.Ordinal);
                var fish = Path.Combine(folder, "atheriz.fish");
                Assert.True(File.Exists(fish), "no per-game atheriz.fish");
                Assert.Contains("function atheriz", File.ReadAllText(fish), StringComparison.Ordinal);
            }
            finally { try { Directory.Delete(Path.GetDirectoryName(folder)!, recursive: true); } catch { } }
        }
    }

    [Fact]
    public async Task SourcedNewIgnoresOtherGamesOnDirectorySearchPath()
    {
        if (!OperatingSystem.IsLinux()) return;
        var root = Directory.CreateTempSubdirectory("atheriz-cd-").FullName;
        try
        {
            string destination = Directory.CreateDirectory(Path.Combine(root, "world")).FullName;
            var other = Directory.CreateDirectory(Path.Combine(root, "other")).FullName;
            Directory.CreateDirectory(Path.Combine(other, "world"));
            string dotnet = Path.Combine(root, "dotnet");
            await File.WriteAllTextAsync(dotnet, "#!/bin/sh\nexit 0\n");
            File.SetUnixFileMode(dotnet, UnixFileMode.UserRead | UnixFileMode.UserExecute);
            Dictionary<string, string> env = new()
            {
                ["CDPATH"] = other,
                ["PATH"] = root + Path.PathSeparator + Environment.GetEnvironmentVariable("PATH")
            };
            var (exit, output, error) = await RunBashAsync(
                $"source \"{EngineRoot()}/atheriz.sh\" new -p 1234 world && pwd", root, env, TimeSpan.FromSeconds(10));
            Assert.True(exit == 0, error);
            Assert.Equal(destination, output.Trim());
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public async Task AccountCreationForwardsArgumentsWithUnstagedWebAssets()
    {
        if (!OperatingSystem.IsLinux()) return;
        var root = Directory.CreateTempSubdirectory("atheriz-create-").FullName;
        try
        {
            File.Copy(Path.Combine(EngineRoot(), "atheriz.sh"), Path.Combine(root, "atheriz.sh"));
            Directory.CreateDirectory(Path.Combine(root, "webclient", "src"));
            var publish = Directory.CreateDirectory(Path.Combine(root, "publish"));
            File.WriteAllText(Path.Combine(publish.FullName, "Atheriz.Server.dll"), "");
            string dotnet = Path.Combine(root, "dotnet");
            await File.WriteAllTextAsync(dotnet, "#!/bin/sh\nshift\nprintf '%s\\n' \"$@\"\nexit 7\n");
            File.SetUnixFileMode(dotnet, UnixFileMode.UserRead | UnixFileMode.UserExecute);
            var (exit, output, _) = await RunBashAsync("bash ./atheriz.sh create player 'two words' pass", root,
                new() { ["PATH"] = root + Path.PathSeparator + Environment.GetEnvironmentVariable("PATH") },
                TimeSpan.FromSeconds(10));
            Assert.Equal(7, exit);
            Assert.Equal(["create", "player", "two words", "pass"], output.Split('\n', StringSplitOptions.RemoveEmptyEntries));
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public async Task GeneratedFishLauncherFollowsItsSiblingAfterChangingDirectory()
    {
        if (!OperatingSystem.IsLinux() || !await HasFishAsync()) return;

        var folder = FreshFolder("atheriz_fish_", "fishgame");
        using var env = SuperuserEnv("fishadmin", "fishPass123");
        try
        {
            Assert.True(GameTemplateGenerator.CreateGameFolder(folder, "fishgame", overwrite: true));
            var caller = Directory.CreateDirectory(Path.Combine(folder, "caller")).FullName;
            Directory.CreateDirectory(Path.Combine(folder, "world"));
            Directory.CreateDirectory(Path.Combine(caller, "world"));
            await File.WriteAllTextAsync(Path.Combine(folder, "atheriz.sh"),
                "#!/bin/sh\ntest \"$ATHERIZ_SOURCED_CHILD\" = 1\n");
            var (exit, output) = await RunFishAsync("""
                source ./atheriz.fish
                cd caller
                set -gx CDPATH ..
                atheriz new world; or exit 1
                pwd
                """, folder, new());
            Assert.True(exit == 0, output);
            Assert.Equal(Path.Combine(caller, "world"), output.Trim());
        }
        finally { Directory.Delete(Path.GetDirectoryName(folder)!, true); }
    }

    [Fact]
    public async Task PowerShellForwardsShortPortOptionToServer()
    {
        string shell = OperatingSystem.IsWindows() ? "powershell.exe" : "pwsh";
        if (!OperatingSystem.IsWindows() && !(Environment.GetEnvironmentVariable("PATH") ?? "")
            .Split(Path.PathSeparator).Any(dir => File.Exists(Path.Combine(dir, shell)))) return;

        var info = new ProcessStartInfo(shell, ["-NoProfile", "-File", Path.Combine(EngineRoot(), "atheriz.ps1"),
            "new", "-p", "1234", "--help"])
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        using var process = Process.Start(info)!;
        var output = process.StandardOutput.ReadToEndAsync();
        var error = process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(30));
        Assert.True(process.ExitCode == 0, await error);
        Assert.Contains("--telnet-port", await output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task FishWrapper_NewMovesIntoCreatedGame()
    {
        if (!OperatingSystem.IsLinux()) return;
        if (!await HasFishAsync()) return;

        var root = EngineRoot();
        var tmp = Path.Combine(Path.GetTempPath(), "atheriz_fishland_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tmp);
        try
        {
            // Stub launcher: creates exactly the folder the test names via
            // STUB_DIR, so the wrapper's own parse-and-cd is what is pinned.
            File.Copy(Path.Combine(root, "atheriz.fish"), Path.Combine(tmp, "atheriz.fish"));
            var stub = Path.Combine(tmp, "atheriz.sh");
            await File.WriteAllTextAsync(stub, "#!/usr/bin/env bash\nmkdir -p \"$STUB_DIR\"\nexit \"${STUB_EXIT:-0}\"\n");
            File.SetUnixFileMode(stub, UnixFileMode.UserExecute | UnixFileMode.UserRead | UnixFileMode.UserWrite);

            var landed = await FishPwdAsync(tmp, tmp, ["new", "fished"], Path.Combine(tmp, "fished"));
            Assert.Equal(Path.Combine(tmp, "fished"), landed);

            var flagged = await FishPwdAsync(tmp, tmp, ["new", "--port", "1234", "--telnet-port", "5678", "flagfish"], Path.Combine(tmp, "flagfish"));
            Assert.Equal(Path.Combine(tmp, "flagfish"), flagged);

            var failed = await FishFailPwdAsync(tmp, tmp, ["new", "doomed"]);
            Assert.Equal(tmp, failed);
        }
        finally { try { Directory.Delete(tmp, recursive: true); } catch { } }

        async Task<string> FishPwdAsync(string engineRoot, string workdir, string[] argv, string stubDir)
        {
            var script = $"source \"{engineRoot}/atheriz.fish\"; cd \"{workdir}\"; atheriz {string.Join(' ', argv)}; set -l arc $status; pwd; exit $arc";
            var (exit, text) = await RunFishAsync(script, workdir,
                new Dictionary<string, string> { ["STUB_DIR"] = stubDir });
            Assert.True(exit == 0, text);
            return text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Last();
        }

        async Task<string> FishFailPwdAsync(string engineRoot, string workdir, string[] argv)
        {
            var script = $"source \"{engineRoot}/atheriz.fish\"; cd \"{workdir}\"; atheriz {string.Join(' ', argv)}; set -l arc $status; pwd; exit $arc";
            var (exit, text) = await RunFishAsync(script, workdir,
                new Dictionary<string, string> { ["STUB_DIR"] = Path.Combine(workdir, "doomed"), ["STUB_EXIT"] = "1" });
            Assert.True(exit == 1, text);
            return text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Last();
        }
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task SourcedShNew_LandsShellInCreatedGame()
    {
        // End to end through the real engine launcher: sourcing runs `new`
        // in a child and the parent shell ends up inside the game folder.
        if (!OperatingSystem.IsLinux()) return;

        var root = EngineRoot();
        var work = Path.Combine(Path.GetTempPath(), "atheriz_sourcednew_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(work);
        var child = Path.Combine(work, "sourcedchild");
        var port = FreePort();
        var telnetPort = FreePort();
        var env = new Dictionary<string, string>
        {
            ["ATHERIZ_SUPERUSER_USERNAME"] = "sourcedadmin",
            ["ATHERIZ_SUPERUSER_PASSWORD"] = "sourcedPass123",
        };
        try
        {
            var script = $"source \"{root}/atheriz.sh\" new \"{child}\" --port {port} --telnet-port {telnetPort}; pwd";
            var (exit, stdout, stderr) = await RunBashAsync(script, work, env, TimeSpan.FromMinutes(4));
            Assert.True(exit == 0, stdout + "\n" + stderr);
            Assert.Equal(child, stdout.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Last());
            Assert.True(Directory.Exists(child), "sourced `new` did not create the game folder");
        }
        finally
        {
            try { await RunBashAsync($"\"{root}/atheriz.sh\" stop --port {port}", child, env, TimeSpan.FromSeconds(60)); } catch { }
            try
            {
                var pidPath = Path.Combine(child, "save", "server.pid");
                if (File.Exists(pidPath) && int.TryParse(File.ReadLines(pidPath).FirstOrDefault(), out var pid))
                    try { using var process = Process.GetProcessById(pid); process.Kill(); } catch { }
            }
            catch { }
            try { Directory.Delete(work, recursive: true); } catch { }
        }
    }

    private static async Task<bool> HasFishAsync()
    {
        try
        {
            using var process = Process.Start(new ProcessStartInfo("fish", "--version")
            {
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            })!;
            await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
            return process.ExitCode == 0;
        }
        catch { return false; }
    }

    private static async Task<(int ExitCode, string Text)> RunFishAsync(string script, string workingDirectory, Dictionary<string, string> env)
    {
        var startInfo = new ProcessStartInfo("fish", ["-c", script])
        {
            WorkingDirectory = workingDirectory,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        foreach (var pair in env) startInfo.Environment[pair.Key] = pair.Value;
        using var process = Process.Start(startInfo)!;
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync().WaitAsync(TimeSpan.FromMinutes(2));
        return (process.ExitCode, $"{await stdout}\n{await stderr}");
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task ExecutedShNew_WithoutTtySkipsSubshell()
    {
        // End to end through the real engine launcher without a terminal:
        // the game is created and the command returns instead of execing
        // an interactive subshell. stdin is a closed pipe here, never a
        // tty, so the tty guard is what is pinned.
        if (!OperatingSystem.IsLinux()) return;

        var root = EngineRoot();
        var work = Path.Combine(Path.GetTempPath(), "atheriz_execnew_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(work);
        var child = Path.Combine(work, "execchild");
        var port = FreePort();
        var telnetPort = FreePort();
        var env = new Dictionary<string, string>
        {
            ["ATHERIZ_SUPERUSER_USERNAME"] = "execadmin",
            ["ATHERIZ_SUPERUSER_PASSWORD"] = "execPass123",
        };
        try
        {
            var (exit, stdout, stderr) = await RunBashAsync($"\"{root}/atheriz.sh\" new \"{child}\" --port {port} --telnet-port {telnetPort}", work, env, TimeSpan.FromMinutes(4));
            var text = stdout + "\n" + stderr;
            Assert.True(exit == 0, text);
            Assert.True(Directory.Exists(child), "executed `new` did not create the game folder");
            Assert.DoesNotContain("Entering a new", text, StringComparison.Ordinal);
        }
        finally
        {
            try { await RunBashAsync($"\"{root}/atheriz.sh\" stop --port {port}", child, env, TimeSpan.FromSeconds(60)); } catch { }
            try
            {
                var pidPath = Path.Combine(child, "save", "server.pid");
                if (File.Exists(pidPath) && int.TryParse(File.ReadLines(pidPath).FirstOrDefault(), out var pid))
                    try { using var process = Process.GetProcessById(pid); process.Kill(); } catch { }
            }
            catch { }
            try { Directory.Delete(work, recursive: true); } catch { }
        }
    }

    private static async Task<(int ExitCode, string Stdout, string Stderr)> RunBashAsync(string script, string workingDirectory, Dictionary<string, string> env, TimeSpan timeout)
    {
        var startInfo = new ProcessStartInfo("bash", ["-c", script])
        {
            WorkingDirectory = workingDirectory,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = true,
        };
        foreach (var pair in env) startInfo.Environment[pair.Key] = pair.Value;
        using var process = Process.Start(startInfo)!;
        process.StandardInput.Close();
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync().WaitAsync(timeout);
        return (process.ExitCode, await stdout, await stderr);
    }

    private static int FreePort()
    {
        var listener = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
        listener.Start();
        var port = ((System.Net.IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }
}
