using Atheriz.Core.Plugins;
using Atheriz.Server.Hosting;

namespace Atheriz.Server.Cli;

public static class NewHandler
{
    public static async Task<int> NewAsync(string folder, int? port, string? host, int? telnetPort, bool overwrite, bool foreground = true, IGameBootstrap? bootstrap = null)
    {
        var folderAbs = Path.GetFullPath(folder);
        bool existed = Directory.Exists(folderAbs);
        string? webclientRoot = null;
        WebclientBuilder.WebclientBuildResult? webclient = null;
        if (EngineBuilder.TryResolveEngineRoot(out var engineRoot) && engineRoot is not null
            && WebclientBuilder.TryResolveWebclientRoot(engineRoot, out webclientRoot) && webclientRoot is not null)
        {
            webclient = await WebclientBuilder.EnsureBuiltAsync(webclientRoot).ConfigureAwait(false);
            if (!webclient.Ok)
            {
                Console.Error.WriteLine(webclient.Message);
                return 1;
            }
        }
        if (!TryCreateFolder(folder, overwrite, out folderAbs, setupWorld: bootstrap is null)) return 1;

        if (webclientRoot is not null && webclient is not null)
        {
            var deployed = WebclientBuilder.StageGameIfNeeded(webclientRoot, Path.Combine(folderAbs, "web"), webclient);
            if (!deployed.Ok)
            {
                Console.Error.WriteLine(deployed.Message);
                return 1;
            }
            Console.WriteLine($"Webclient: {deployed.Message}.");
        }

        if (bootstrap is not null)
            return await StartGeneratedGameAsync(folderAbs, port, host, telnetPort, overwrite, foreground, existed, bootstrap).ConfigureAwait(false);

        if (!foreground) return await DaemonSpawner.SpawnStart(folderAbs, port, host, telnetPort).ConfigureAwait(false);

        // Foreground start resolves the game folder from the process CWD: only
        // this process moves there — the operator's shell stays where it
        // was, so name the follow-up explicitly instead of implying a cd.
        Console.WriteLine($"\nStarting server from '{folder}' (land there with: cd '{folder}')...");
        try { Directory.SetCurrentDirectory(folderAbs); } catch (Exception ex) { Console.Error.WriteLine($"Failed to change directory: {ex.Message}"); return 1; }
        StopHandler.InvalidateEffectiveSettings();
        Console.WriteLine("Starting server...");
        return await ServerHost.RunForegroundAsync(port, host, telnetPort).ConfigureAwait(false);
    }

    private static async Task<int> StartGeneratedGameAsync(
        string folderAbs,
        int? port,
        string? host,
        int? telnetPort,
        bool overwrite,
        bool foreground,
        bool existed,
        IGameBootstrap bootstrap)
    {
        if (!DaemonSpawner.IsSafeHost(host))
        {
            Console.Error.WriteLine($"Invalid --host value: {host}");
            return 2;
        }
        if (!Infrastructure.GameTemplateGenerator.TryResolveSetupCredentials(existed && overwrite, out var username, out var password)
            || !Infrastructure.GameTemplateGenerator.ValidateSetupCredentials(username, password))
            return 1;

        var gameName = Path.GetFileName(folderAbs.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
        var hostProject = Path.Combine(folderAbs, $"{gameName}.Host.csproj");
        if (!await PluginBuilder.BuildAsync(hostProject, CancellationToken.None).ConfigureAwait(false))
        {
            Console.Error.WriteLine("error: game host build failed; the child server was not started");
            return 1;
        }
        var hostDll = Path.Combine(folderAbs, "bin", "Release", "net11.0", $"{gameName}.Host.dll");
        if (!File.Exists(hostDll))
        {
            Console.Error.WriteLine($"error: game host build did not produce {hostDll}");
            return 1;
        }

        var setupEnvironment = new Dictionary<string, string>
        {
            ["ATHERIZ_SUPERUSER_USERNAME"] = username!,
            ["ATHERIZ_SUPERUSER_PASSWORD"] = password!,
        };
        if (await DaemonSpawner.RunAsync(folderAbs, hostDll, ["setup"], setupEnvironment).ConfigureAwait(false) != 0)
            return 1;

        Console.WriteLine("Starting server...");
        if (!foreground)
            return await DaemonSpawner.SpawnStart(folderAbs, port, host, telnetPort, hostDll).ConfigureAwait(false);

        var arguments = new List<string> { "start", "--foreground" };
        if (port is not null) { arguments.Add("--port"); arguments.Add(port.Value.ToString()); }
        if (host is not null) { arguments.Add("--host"); arguments.Add(host); }
        if (telnetPort is not null) { arguments.Add("--telnet-port"); arguments.Add(telnetPort.Value.ToString()); }
        return await DaemonSpawner.RunAsync(folderAbs, hostDll, arguments).ConfigureAwait(false);
    }

    public static bool TryCreateFolder(string folder, bool overwrite, out string folderAbs)
        => TryCreateFolder(folder, overwrite, out folderAbs, setupWorld: true);

    private static bool TryCreateFolder(string folder, bool overwrite, out string folderAbs, bool setupWorld)
    {
        var gameName = Path.GetFileName(folder.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
        if (string.IsNullOrWhiteSpace(gameName)) gameName = folder;
        folderAbs = Path.GetFullPath(folder);
        return Infrastructure.GameTemplateGenerator.CreateGameFolder(folderAbs, gameName, overwrite, setupWorld);
    }
}
