using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using Atheriz.Server.Infrastructure;

namespace Atheriz.Core.Tests.Ported;

[Collection("Ported")]
[Trait("Category", "Slow")]
public class GeneratedGameHostIntegrationTests
{
    [Fact]
    public async Task GeneratedHostNew_UsesChildHostForForegroundAndBackground()
    {
        var root = Path.Combine(Path.GetTempPath(), "atheriz_generated_new_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var parent = Path.Combine(root, "parentgame");
        var env = new Dictionary<string, string>
        {
            ["ATHERIZ_SUPERUSER_USERNAME"] = "parentadmin",
            ["ATHERIZ_SUPERUSER_PASSWORD"] = "parentPass123",
        };
        var serverPids = new List<int>();
        try
        {
            Assert.True(WithEnvironment(env, () => GameTemplateGenerator.CreateGameFolder(parent, "parentgame", overwrite: true)));
            File.WriteAllText(Path.Combine(parent, "ParentSetup.cs"), """
                using Atheriz.Core;

                public sealed class ParentSetup : IGameSetup
                {
                    public void DoSetup(SetupOptions options)
                        => File.WriteAllText(Path.Combine(options.SavePath, "parent-setup.txt"), "parent");
                }
                """);
            await BuildHost(parent, "parentgame");

            foreach (var foreground in new[] { false, true })
            {
                var childName = foreground ? "foregroundchild" : "backgroundchild";
                var child = Path.Combine(root, childName);
                var port = FreePort();
                var telnetPort = FreePort();
                var arguments = new[] { "new", child, "--port", port.ToString(), "--telnet-port", telnetPort.ToString(), "--overwrite" };
                if (foreground) arguments = [.. arguments, "--foreground"];
                using var server = StartHost(parent, "parentgame", arguments, env);
                if (!foreground)
                    await server.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(150));

                Assert.True(await WaitForHealth(port, TimeSpan.FromSeconds(60)), Output(server, child));
                Assert.True(File.Exists(Path.Combine(child, "bin", "Release", "net11.0", $"{childName}.Host.dll")), "child host was not built");
                Assert.False(File.Exists(Path.Combine(child, "save", "parent-setup.txt")), "parent setup ran against the child world");
                var pid = ReadPid(child);
                serverPids.Add(pid);
                Assert.True(PidFile.IsServerProcess(pid), $"Could not identify the generated host at PID {pid}");
                if (OperatingSystem.IsLinux())
                    Assert.Contains($"{childName}.Host.dll", File.ReadAllText($"/proc/{pid}/cmdline").Replace('\0', ' '), StringComparison.Ordinal);
                if (foreground)
                {
                    await StopServer(server, pid, port);
                }
                else
                {
                    File.AppendAllText(Path.Combine(child, "CustomTypes.cs"), "\nthis is not valid C#;\n");
                    var stopOutput = OperatingSystem.IsWindows()
                        ? await RunProcessAsync("cmd.exe", ["/d", "/c", "atheriz.cmd", "stop", "--port", port.ToString()], child)
                        : await RunProcessAsync("bash", [Path.Combine(child, "atheriz.sh"), "stop", "--port", port.ToString()], child);
                    Assert.True(stopOutput.ExitCode == 0, stopOutput.Text);
                    var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(15);
                    while (DateTime.UtcNow < deadline && await IsListening(port))
                        await Task.Delay(200);
                    Assert.False(await IsListening(port), $"broken-source stop left a listener: {stopOutput.Text}");
                }
            }
        }
        finally
        {
            foreach (var pid in serverPids)
            {
                try { using var process = Process.GetProcessById(pid); process.Kill(); } catch { }
                await ProcessHelperWait(pid);
            }
            try { Directory.Delete(root, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task GeneratedHostNew_FailedChildBuildDoesNotStartParentHost()
    {
        var root = Path.Combine(Path.GetTempPath(), "atheriz_generated_failed_new_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var parent = Path.Combine(root, "parentgame");
        var child = Path.Combine(root, "childgame");
        var fakeEngine = Path.Combine(root, "engine");
        foreach (var project in new[] { "Atheriz.Core", "Atheriz.Server", "Atheriz.HookGen", "Atheriz.PluginGen" })
        {
            var directory = Path.Combine(fakeEngine, "src", project);
            Directory.CreateDirectory(directory);
            File.WriteAllText(Path.Combine(directory, $"{project}.csproj"), "<Project");
        }
        var env = new Dictionary<string, string>
        {
            ["ATHERIZ_SUPERUSER_USERNAME"] = "parentadmin",
            ["ATHERIZ_SUPERUSER_PASSWORD"] = "parentPass123",
        };
        var childEnv = new Dictionary<string, string>(env)
        {
            ["ATHERIZ_ROOT"] = fakeEngine,
        };
        var port = FreePort();
        var telnetPort = FreePort();
        try
        {
            Assert.True(WithEnvironment(env, () => GameTemplateGenerator.CreateGameFolder(parent, "parentgame", overwrite: true)));
            File.WriteAllText(Path.Combine(parent, "ParentSetup.cs"), """
                using Atheriz.Core;

                public sealed class ParentSetup : IGameSetup
                {
                    public void DoSetup(SetupOptions options)
                        => File.WriteAllText(Path.Combine(options.SavePath, "parent-setup.txt"), "parent");
                }
                """);
            await BuildHost(parent, "parentgame");

            using var process = StartHost(parent, "parentgame",
                ["new", child, "--port", port.ToString(), "--telnet-port", telnetPort.ToString(), "--overwrite"], childEnv);
            await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(150));

            Assert.NotEqual(0, process.ExitCode);
            Assert.False(File.Exists(Path.Combine(child, "save", "server.pid")), "parent host started against the child save");
            Assert.False(File.Exists(Path.Combine(child, "save", "parent-setup.txt")), "parent setup ran against the child world");
            Assert.False(await IsListening(port), "failed child build left a listener running");
        }
        finally
        {
            try
            {
                if (File.Exists(Path.Combine(child, "save", "server.pid")))
                {
                    var pid = ReadPid(child);
                    try { Process.GetProcessById(pid).Kill(); } catch { }
                    await ProcessHelperWait(pid);
                }
            }
            catch { }
            try { Directory.Delete(root, recursive: true); } catch { }
        }
    }

    private static async Task BuildHost(string gameFolder, string gameName)
    {
        var startInfo = new ProcessStartInfo("dotnet")
        {
            WorkingDirectory = gameFolder,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        startInfo.ArgumentList.Add("build");
        startInfo.ArgumentList.Add($"{gameName}.Host.csproj");
        startInfo.ArgumentList.Add("-c");
        startInfo.ArgumentList.Add("Release");
        startInfo.ArgumentList.Add("--nologo");
        using var process = Process.Start(startInfo)!;
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(150));
        Assert.True(process.ExitCode == 0, $"{await stdout}\n{await stderr}");
    }

    private static RunningHost StartHost(string gameFolder, string gameName, string[] arguments, Dictionary<string, string> env)
    {
        var startInfo = new ProcessStartInfo("dotnet")
        {
            WorkingDirectory = gameFolder,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        startInfo.ArgumentList.Add(Path.Combine(gameFolder, "bin", "Release", "net11.0", $"{gameName}.Host.dll"));
        foreach (var argument in arguments) startInfo.ArgumentList.Add(argument);
        foreach (var pair in env) startInfo.Environment[pair.Key] = pair.Value;
        var process = Process.Start(startInfo)!;
        var host = new RunningHost(process);
        process.OutputDataReceived += (_, e) => host.Append(e.Data);
        process.ErrorDataReceived += (_, e) => host.Append(e.Data);
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();
        return host;
    }

    private static async Task StopServer(RunningHost server, int pid, int port)
    {
        try { Process.GetProcessById(pid).Kill(); } catch { }
        await ProcessHelperWait(pid);
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(15);
        while (DateTime.UtcNow < deadline && await IsListening(port))
            await Task.Delay(200);
        Assert.False(await IsListening(port), Output(server, "server did not stop"));
    }

    private static async Task ProcessHelperWait(int pid)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(10);
        while (DateTime.UtcNow < deadline)
        {
            try { using var process = Process.GetProcessById(pid); }
            catch (ArgumentException) { return; }
            await Task.Delay(100);
        }
    }

    private static int ReadPid(string gameFolder)
    {
        var pidPath = Path.Combine(gameFolder, "save", "server.pid");
        Assert.True(File.Exists(pidPath), "server.pid was not created");
        Assert.True(int.TryParse(File.ReadLines(pidPath).FirstOrDefault(), out var pid), "server.pid was invalid");
        return pid;
    }

    private static async Task<bool> WaitForHealth(int port, TimeSpan timeout)
    {
        using var client = new HttpClient { Timeout = TimeSpan.FromSeconds(2) };
        var deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            try
            {
                using var response = await client.GetAsync($"http://localhost:{port}/health");
                if (response.IsSuccessStatusCode) return true;
            }
            catch { }
            await Task.Delay(200);
        }
        return false;
    }

    private static async Task<bool> IsListening(int port)
    {
        try
        {
            using var client = new TcpClient();
            var connect = client.ConnectAsync("127.0.0.1", port);
            var winner = await Task.WhenAny(connect, Task.Delay(500));
            return winner == connect && client.Connected;
        }
        catch { return false; }
    }

    private static int FreePort()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }

    private static T WithEnvironment<T>(IReadOnlyDictionary<string, string> values, Func<T> action)
    {
        var previous = values.Keys.ToDictionary(static key => key, static key => Environment.GetEnvironmentVariable(key));
        try
        {
            foreach (var pair in values) Environment.SetEnvironmentVariable(pair.Key, pair.Value);
            return action();
        }
        finally
        {
            foreach (var pair in previous) Environment.SetEnvironmentVariable(pair.Key, pair.Value);
        }
    }

    private static string Output(RunningHost server, string child)
    {
        var log = Path.Combine(child, "save", "server.log");
        return $"{server.Text}\n{(File.Exists(log) ? File.ReadAllText(log) : "")}";
    }

    private static async Task<(int ExitCode, string Text)> RunProcessAsync(string fileName, string[] arguments, string workingDirectory)
    {
        var startInfo = new ProcessStartInfo(fileName)
        {
            WorkingDirectory = workingDirectory,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        foreach (var argument in arguments) startInfo.ArgumentList.Add(argument);
        using var process = Process.Start(startInfo)!;
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(60));
        return (process.ExitCode, $"{await stdout}\n{await stderr}");
    }

    private sealed class RunningHost(Process process) : IDisposable
    {
        private readonly StringBuilder _text = new();
        public Process Process { get; } = process;
        public string Text { get { lock (_text) return _text.ToString(); } }
        public void Append(string? line)
        {
            if (line is not null) lock (_text) _text.AppendLine(line);
        }
        public Task WaitForExitAsync() => Process.WaitForExitAsync();
        public int ExitCode => Process.ExitCode;
        public void Dispose()
        {
            try { if (!Process.HasExited) Process.Kill(entireProcessTree: true); } catch { }
            try { Process.WaitForExit(5000); } catch { }
            Process.Dispose();
        }
    }
}
