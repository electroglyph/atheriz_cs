using Atheriz.Core.Plugins;

namespace Atheriz.Server.Cli;

public static class RestartHandler
{
    // A running gateway handles its own worker swap. Direct servers restart in direct mode.
    public static async Task<int> RestartAsync(
        int? port,
        string? host,
        int? telnetPort,
        bool foreground = true,
        Func<AtherizSettings, CancellationToken, Task<BuildCoordinator.BuildAllResult>>? buildAll = null,
        IGameBootstrap? bootstrap = null,
        Func<int?, Task<StopOutcome>>? stopAsync = null)
    {
        if (stopAsync is null && buildAll is null && await Gateway.GatewayHost.ControlAsync("restart") is int result) return result;
        // Build-first, before stopping anything: restart exists to pull in
        // engine changes, and a failed build must leave the old server
        // running instead of taking it down with nothing to replace it.
        var buildSettings = StopHandler.EffectiveSettingsValue;
        var build = await (buildAll ?? ((s, ct) => BuildCoordinator.EnsureAllBuiltAsync(s, cancellationToken: ct)))(
            buildSettings, CancellationToken.None).ConfigureAwait(false);
        if (!build.Ok)
        {
            Console.Error.WriteLine($"{build.Summary} The server was left running.");
            return 1;
        }
        Console.WriteLine(build.Summary);
        var sw = Stopwatch.StartNew();
        // Capture the mode before shutdown removes the PID file. With no
        // running server, restart uses the same default as start.
        bool direct = Infrastructure.PidFile.IsLiveClaim(Path.Combine(buildSettings.SavePath, "server.pid"), out _);
        var stop = stopAsync ?? (port => StopHandler.StopDetailedAsync(port));
        var stopResult = await stop(port).ConfigureAwait(false);
        if (stopResult.AuthRejected)
        {
            // The live server refused the shutdown request: abort here, never
            // wait on and SIGKILL a server we were not authorized to stop.
            Console.WriteLine("Restart aborted: the running server refused the shutdown request; not touching the live server.");
            return 1;
        }
        // The stop above ran against cached settings; re-read so the waits
        // below see post-stop configuration, not a stale cache.
        StopHandler.InvalidateEffectiveSettings();
        int portVal = port ?? StopHandler.EffectiveSettingsValue.WebserverPort;
        var savePath2 = StopHandler.EffectiveSettingsValue.SavePath;
        var pidPath2 = Path.Combine(savePath2, "server.pid");
        // Only a claim that still names one of our live servers is worth
        // waiting on: a dead pid, or a number the OS recycled onto an
        // unrelated process, must not park the restart on that process.
        var oldClaim = Infrastructure.PidFile.TryReadClaim(pidPath2);
        if (oldClaim is Infrastructure.PidClaim claim && Infrastructure.PidFile.ClaimNamesLiveServer(claim))
        {
            int oldPid = claim.Pid;
            bool exited = await ProcessHelper.WaitForPidExitAsync(oldPid).ConfigureAwait(false);
            if (!exited)
            {
                // Grace expired and the old server is stuck: escalate, but
                // only after re-verifying the file still holds this claim —
                // it may have been replaced mid-wait.
                bool ours = false;
                try { ours = Infrastructure.PidFile.TryReadClaim(pidPath2) == claim && Infrastructure.PidFile.ClaimNamesLiveServer(claim); } catch { }
                if (ours)
                {
                    try { using var stuck = Process.GetProcessById(oldPid); try { stuck.Kill(entireProcessTree: false); } catch { } } catch { }
                    exited = await ProcessHelper.WaitForPidExitAsync(oldPid).ConfigureAwait(false);
                }
                if (!exited && ours)
                {
                    Console.WriteLine($"Old server (PID {oldPid}) did not stop; aborting restart.");
                    return 1;
                }
            }
        }
        else await Task.Delay(500).ConfigureAwait(false);

        // Wait for the old server to release the ports before binding the
        // replacement, so the new bind does not race the old listener. The
        // webserver port alone is not enough: the replacement claims
        // its pid before the telnet bind, so an old server still holding
        // telnet throws mid-startup on a claimed pid.
        if (!await WaitForPortFreeAsync(portVal, TimeSpan.FromSeconds(10)).ConfigureAwait(false))
        {
            Console.WriteLine($"Error: port {portVal} still listening after stop; aborting restart.");
            return 1;
        }
        int telnetVal = telnetPort ?? StopHandler.EffectiveSettingsValue.TelnetPort;
        if (StopHandler.EffectiveSettingsValue.TelnetEnabled && !await WaitForPortFreeAsync(telnetVal, TimeSpan.FromSeconds(10)).ConfigureAwait(false))
        {
            Console.WriteLine($"Error: telnet port {telnetVal} still listening after stop; aborting restart.");
            return 1;
        }

        Console.WriteLine($"Restart took {sw.Elapsed.TotalMilliseconds:F2}ms");
        if (!foreground)
            return await DaemonSpawner.SpawnStart(Directory.GetCurrentDirectory(), port, host, telnetPort, gateway: !direct).ConfigureAwait(false);
        if (direct)
            return await Hosting.ServerHost.RunForegroundAsync(port, host, telnetPort, bootstrap).ConfigureAwait(false);
        return await Gateway.GatewayHost.RunAsync(port, host, telnetPort).ConfigureAwait(false);
    }

    // Bounded quiet poll for a port to reach a state: same socket-probe
    // count, same 100 ms cadence — only the desired state differs.
    internal static async Task<bool> WaitForPortStateAsync(int port, TimeSpan timeout, bool wantUp)
    {
        var sw = Stopwatch.StartNew();
        while (sw.Elapsed < timeout && Infrastructure.PidFile.IsPortListening(port) != wantUp)
            await Task.Delay(100).ConfigureAwait(false);
        return Infrastructure.PidFile.IsPortListening(port) == wantUp;
    }

    // Bounded poll for a port to become free (old listener released).
    internal static Task<bool> WaitForPortFreeAsync(int port, TimeSpan timeout)
        => WaitForPortStateAsync(port, timeout, wantUp: false);
}
