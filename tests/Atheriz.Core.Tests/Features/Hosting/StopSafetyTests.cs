using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Text;
using Atheriz.Core.Globals;
using Atheriz.Core.Settings;
using Atheriz.Core.Tests;
using Atheriz.Server.Cli;
using Atheriz.Server.Infrastructure;
using Atheriz.Core.Tests.Features.Regression;

namespace Atheriz.Core.Tests.Features.Hosting;

// `stop` must never terminate an unverified process, and a refused
// graceful-shutdown request must abort instead of escalating into signals.
[Collection("Ported")]
public class StopSafetyTests
{
    private static void SetEffectiveSettings(AtherizSettings? settings)
    {
        var f = typeof(StopHandler).GetField("_effectiveCache", BindingFlags.NonPublic | BindingFlags.Static);
        Assert.NotNull(f);
        f!.SetValue(null, settings);
    }

    private static async Task<string> InvokeShutdownRequest(string secretPath, int port, bool tlsOn = false)
    {
        var m = typeof(ShutdownClient).GetMethod("TryRequestShutdownAsync", BindingFlags.NonPublic | BindingFlags.Static);
        Assert.NotNull(m);
        var task = (Task)m!.Invoke(null, new object[] { port, secretPath, tlsOn })!;
        await task;
        var resultProp = task.GetType().GetProperty("Result");
        return resultProp!.GetValue(task)!.ToString()!;
    }

    private static int FreePort()
    {
        var l = new TcpListener(IPAddress.Loopback, 0);
        l.Start();
        int port = ((IPEndPoint)l.LocalEndpoint).Port;
        l.Stop();
        return port;
    }

    // Minimal one-shot HTTP responder for /_internal/* admin endpoints.
    private static async Task ServeOneAdminReplyAsync(TcpListener listener, string json, int timeoutMs = 10000)
    {
        using var cts = new CancellationTokenSource(timeoutMs);
        using var client = await listener.AcceptTcpClientAsync(cts.Token);
        using var stream = client.GetStream();
        var buf = new byte[8192];
        // Headers are ASCII, so the char offset of the header end equals its
        // byte offset; the body is then drained by byte count.
        using var raw = new MemoryStream();
        int headerEnd = -1;
        int contentLength = 0;
        while (headerEnd < 0)
        {
            int n = await stream.ReadAsync(buf, cts.Token);
            if (n <= 0) break;
            raw.Write(buf, 0, n);
            var s = Encoding.ASCII.GetString(raw.ToArray());
            int end = s.IndexOf("\r\n\r\n", StringComparison.Ordinal);
            if (end >= 0)
            {
                headerEnd = end + 4;
                foreach (var line in s[..end].Split("\r\n"))
                    if (line.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase) &&
                        int.TryParse(line["Content-Length:".Length..].Trim(), out var cl))
                        contentLength = cl;
            }
        }
        if (headerEnd >= 0)
        {
            int remaining = contentLength - ((int)raw.Length - headerEnd);
            while (remaining > 0)
            {
                int n = await stream.ReadAsync(buf, cts.Token);
                if (n <= 0) break;
                remaining -= n;
            }
        }
        var body = Encoding.UTF8.GetBytes(json);
        var header = $"HTTP/1.1 200 OK\r\nContent-Type: application/json\r\nContent-Length: {body.Length}\r\nConnection: close\r\n\r\n";
        await stream.WriteAsync(Encoding.UTF8.GetBytes(header), cts.Token);
        await stream.WriteAsync(body, cts.Token);
        await stream.FlushAsync(cts.Token);
    }

    [Fact]
    public void IsServerProcess_RejectsOwnTestHost()
    {
        // Guard the premise: /proc/self/cmdline must not name the server assembly.
        var cmdlinePath = "/proc/self/cmdline";
        if (!File.Exists(cmdlinePath)) return; // non-Linux: nothing to prove
        var cmdline = File.ReadAllText(cmdlinePath);
        Assert.DoesNotContain("Atheriz.Server.dll", cmdline);
        // The old bare-"Atheriz"-substring rule accepted the test host (its
        // command line names the test assembly); the strict rule must not.
        Assert.False(PidFile.IsServerProcess(Environment.ProcessId));
    }

    [Fact]
    public void IsServerProcess_RejectsUnrelatedProcess()
    {
        Process? sleeper = null;
        try { sleeper = Process.Start(new ProcessStartInfo { FileName = "sleep", Arguments = "30", UseShellExecute = false }); }
        catch { return; } // no sleep(1): nothing to prove
        try
        {
            Assert.NotNull(sleeper);
            Assert.False(PidFile.IsServerProcess(sleeper!.Id));
        }
        finally { try { sleeper?.Kill(); sleeper?.Dispose(); } catch { } }
    }

    [Fact]
    public void IsServerProcess_RejectsNonexistentPid()
    {
        Assert.False(PidFile.IsServerProcess(int.MaxValue));
    }

    [Fact]
    public void IsServerProcess_AcceptsTypedHostDllCmdline()
    {
        // Game servers run as `dotnet <Game>.Host.dll ...`; exec -a fakes
        // that cmdline without needing a real game build. exec replaces
        // the wrapper itself, so the marker lands on the wrapper's own
        // cmdline — poll it directly instead of scanning for children.
        if (!OperatingSystem.IsLinux()) return; // /proc cmdline is Linux-only
        const string source = "/bin/sleep";
        if (!File.Exists(source)) return; // no sleep(1): nothing to prove
        Process? proc = null;
        try
        {
            try
            {
                proc = Process.Start(new ProcessStartInfo
                {
                    FileName = "bash",
                    Arguments = "-c \"exec -a fakegame.Host.dll /bin/sleep 30\"",
                    UseShellExecute = false,
                });
            }
            catch { return; } // cannot spawn: nothing to prove
            Assert.NotNull(proc);
            var deadline = DateTime.UtcNow.AddSeconds(10);
            bool appeared = false;
            while (DateTime.UtcNow < deadline)
            {
                try
                {
                    var cmdline = File.ReadAllText($"/proc/{proc!.Id}/cmdline");
                    if (cmdline.Contains("fakegame.Host.dll", StringComparison.Ordinal)) { appeared = true; break; }
                }
                catch { }
                Thread.Sleep(100);
            }
            Assert.True(appeared, "host-cmdline sleeper never appeared");
            Assert.True(PidFile.IsServerProcess(proc!.Id));
        }
        finally
        {
            try { proc?.Kill(); proc?.Dispose(); } catch { }
        }
    }

    [Fact]
    public void IsServerProcess_RejectsBareHostSubstring()
    {
        // No dot, no trust: `myhost.dll` must not pass. Same own-cmdline
        // polling as the accept case above: exec replaces the wrapper.
        if (!OperatingSystem.IsLinux()) return; // /proc cmdline is Linux-only
        const string source = "/bin/sleep";
        if (!File.Exists(source)) return; // no sleep(1): nothing to prove
        Process? proc = null;
        try
        {
            try
            {
                proc = Process.Start(new ProcessStartInfo
                {
                    FileName = "bash",
                    Arguments = "-c \"exec -a myhost.dll /bin/sleep 30\"",
                    UseShellExecute = false,
                });
            }
            catch { return; } // cannot spawn: nothing to prove
            Assert.NotNull(proc);
            var deadline = DateTime.UtcNow.AddSeconds(10);
            bool appeared = false;
            while (DateTime.UtcNow < deadline)
            {
                try
                {
                    var cmdline = File.ReadAllText($"/proc/{proc!.Id}/cmdline");
                    if (cmdline.Contains("myhost.dll", StringComparison.Ordinal)) { appeared = true; break; }
                }
                catch { }
                Thread.Sleep(100);
            }
            Assert.True(appeared, "impostor sleeper never appeared");
            Assert.False(PidFile.IsServerProcess(proc!.Id));
        }
        finally
        {
            try { proc?.Kill(); proc?.Dispose(); } catch { }
        }
    }

    [Fact]
    public void IsServerProcess_RejectsAtherizPrefixedImpostor()
    {
        // A live binary merely named `atheriz*` is not the server: the gate
        // must demand the exact module name or command-line evidence.
        if (!OperatingSystem.IsLinux()) return; // module + cmdline checks are Linux-only
        const string source = "/bin/sleep";
        if (!File.Exists(source)) return; // no sleep(1): nothing to prove
        var dir = Path.Combine(Path.GetTempPath(), "atheriz_impostor_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var impostor = Path.Combine(dir, "atherizfake_probe");
        try { File.Copy(source, impostor); }
        catch { try { Directory.Delete(dir, true); } catch { } return; }
        if (OperatingSystem.IsLinux())
        {
            try
            {
                var mode = File.GetUnixFileMode(impostor);
                File.SetUnixFileMode(impostor, mode | UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute);
            }
            catch { try { Directory.Delete(dir, true); } catch { } return; }
        }
        Process? proc = null;
        try
        {
            try { proc = Process.Start(new ProcessStartInfo { FileName = impostor, Arguments = "30", UseShellExecute = false }); }
            catch { return; } // staged copy is not executable: nothing to prove
            Assert.NotNull(proc);
            Assert.False(PidFile.IsServerProcess(proc!.Id));
        }
        finally
        {
            try { proc?.Kill(); proc?.Dispose(); } catch { }
            try { Directory.Delete(dir, true); } catch { }
        }
    }

    [Fact]
    public void IsPortListening_MatchesBoundListener()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        try
        {
            int port = ((IPEndPoint)listener.LocalEndpoint).Port;
            Assert.True(PidFile.IsPortListening(port));
        }
        finally { listener.Stop(); }
    }

    [Fact]
    public void LocateServerPidFile_PrefersSaveDirFile()
    {
        var dir = Path.Combine(Path.GetTempPath(), "atheriz_locate_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var pidPath = Path.Combine(dir, "server.pid");
            File.WriteAllText(pidPath, "1234");
            Assert.Equal(pidPath, PidFile.LocateServerPidFile(FreePort(), dir));
        }
        finally { try { Directory.Delete(dir, true); } catch { } }
    }

    [Fact]
    public async Task TryRequestShutdown_UnreachableWithoutTokenOrServer()
    {
        var dir = Path.Combine(Path.GetTempPath(), "atheriz_nosrv_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var origOut = Console.Out;
            Console.SetOut(new StringWriter());
            try { Assert.Equal("Unreachable", await InvokeShutdownRequest(dir, FreePort())); }
            finally { Console.SetOut(origOut); }
        }
        finally { try { Directory.Delete(dir, true); } catch { } }
    }

    [Fact]
    public async Task TryRequestShutdown_AuthRejectedOnLiveRefusal()
    {
        var dir = Path.Combine(Path.GetTempPath(), "atheriz_refuse_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "admin.token"), "wrong-token");
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        try
        {
            var serve = ServeOneAdminReplyAsync(listener, """{"status":"error","message":"Invalid token."}""");
            var origOut = Console.Out;
            string outcome;
            Console.SetOut(new StringWriter());
            try { outcome = await InvokeShutdownRequest(dir, port); }
            finally { Console.SetOut(origOut); }
            await serve;
            Assert.Equal("AuthRejected", outcome);
        }
        finally { listener.Stop(); try { Directory.Delete(dir, true); } catch { } }
    }

    [Fact]
    public async Task TryRequestShutdown_AcceptedOnOk()
    {
        var dir = Path.Combine(Path.GetTempPath(), "atheriz_ok_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "admin.token"), "token");
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        try
        {
            var serve = ServeOneAdminReplyAsync(listener, """{"status":"ok","message":"Shutdown tasks queued."}""");
            var origOut = Console.Out;
            string outcome;
            Console.SetOut(new StringWriter());
            try { outcome = await InvokeShutdownRequest(dir, port); }
            finally { Console.SetOut(origOut); }
            await serve;
            Assert.Equal("Accepted", outcome);
        }
        finally { listener.Stop(); try { Directory.Delete(dir, true); } catch { } }
    }

    [Fact]
    public async Task StopAsync_WithOverridePort_IgnoresOtherConfiguredListener()
    {
        var directory = Directory.CreateTempSubdirectory("atheriz_stop_");
        using var configured = new TcpListener(IPAddress.Loopback, 0);
        using var target = new TcpListener(IPAddress.Loopback, 0);
        try
        {
            configured.Start();
            target.Start();
            int configuredPort = ((IPEndPoint)configured.LocalEndpoint).Port;
            int targetPort = ((IPEndPoint)target.LocalEndpoint).Port;
            File.WriteAllText(Path.Combine(directory.FullName, "admin.token"), "test-token");
            File.WriteAllText(Path.Combine(directory.FullName, "server.pid"), int.MaxValue.ToString());
            SetEffectiveSettings(new AtherizSettings
            {
                SavePath = directory.FullName,
                SecretPath = directory.FullName,
                WebserverPort = configuredPort,
            });

            var response = ServeOneAdminReplyAsync(target, """{"status":"ok"}""");
            var stop = StopHandler.StopAsync(targetPort);
            await response;
            target.Stop();

            Assert.Equal(0, await stop.WaitAsync(TimeSpan.FromSeconds(5)));
        }
        finally
        {
            SetEffectiveSettings(null);
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task Create_WithLiveServerAnsweringError_DoesNotTouchDatabase()
    {
        // any HTTP answer — even {status:"error"} — proves a live server
        // owns this world: print its message and return, never create offline.
        using var env = GlobalTestEnv.Enter();
        var before = ObjectRegistry.Count;
        var dir = Path.Combine(Path.GetTempPath(), "atheriz_crefuse_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "admin.token"), "token");
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var settings = new AtherizSettings { SavePath = dir, SecretPath = dir, WebserverPort = port };
        SetEffectiveSettings(settings);
        var sb = new StringWriter();
        var origOut = Console.Out;
        Console.SetOut(sb);
        try
        {
            var serve = ServeOneAdminReplyAsync(listener, """{"status":"error","message":"account_name, char_name and password are required."}""");
            await CreateHandler.CreateAsync("liveacc", "LiveChar", "supersecret123", null);
            await serve;
        }
        finally
        {
            Console.SetOut(origOut);
            SetEffectiveSettings(null);
            listener.Stop();
            try { Directory.Delete(dir, true); } catch { }
        }
        Assert.Contains("account_name, char_name and password are required.", sb.ToString());
        Assert.Equal(before, ObjectRegistry.Count);
    }

    [Fact]
    public void HandleStop_VerifiesIdentityBeforeKill()
    {
        // Structural pin: the pid-file path holds the verified per-PID
        // gates (identity + port hold) before signalling, a refused
        // graceful request aborts rather than escalates, and no listener
        // scan discovers victims — a listening port without an owner is
        // reported.
        var src = SourceScan.Read("src", "Atheriz.Server", "Cli", "StopHandler.cs");
        Assert.Contains("IsServerProcess(pid)", src);
        Assert.Contains("IsProcessListeningOnPort(pid", src);
        Assert.Contains("AuthRejected", src);
        Assert.DoesNotContain("TryFindPidListeningOnPort", src);
    }

    [Fact]
    public void ReleaseIfOwner_DeletesOnlyMatchingPid()
    {
        // A stale stop handle must never remove a live successor's pid file.
        var dir = Path.Combine(Path.GetTempPath(), "atheriz-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var pf = Path.Combine(dir, "server.pid");
            File.WriteAllText(pf, "11111");
            Assert.True(PidFile.ReleaseIfOwner(pf, 11111));
            Assert.False(File.Exists(pf));
            File.WriteAllText(pf, "22222");
            Assert.False(PidFile.ReleaseIfOwner(pf, 11111));
            Assert.Equal("22222", File.ReadAllText(pf).Trim());
            Assert.False(PidFile.ReleaseIfOwner(Path.Combine(dir, "missing.pid"), 11111));
        }
        finally { try { Directory.Delete(dir, true); } catch { } }
    }

    [Fact]
    public void HandleStop_NoRawPidDeletes()
    {
        // Structural pin: every pid-file delete in stop goes through the
        // owner-verified release, never a raw File.Delete.
        var src = SourceScan.Read("src", "Atheriz.Server", "Cli", "StopHandler.cs");
        Assert.DoesNotContain("File.Delete(pidFilePath)", src);
        Assert.DoesNotContain("File.Delete(pf)", src);
        Assert.Contains("ReleaseIfOwner", src);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void PerPidPortCheck_AttributesListenerToHolderOnly(bool useIpv6)
    {
        // A bound port is attributed to its holder and to nobody else.
        if (useIpv6 && !Socket.OSSupportsIPv6) return;
        var listener = new TcpListener(useIpv6 ? IPAddress.IPv6Loopback : IPAddress.Loopback, 0);
        listener.Start();
        try
        {
            var port = ((IPEndPoint)listener.LocalEndpoint).Port;
            Assert.True(PidFile.IsProcessListeningOnPort(Environment.ProcessId, port));
            Assert.False(PidFile.IsProcessListeningOnPort(int.MaxValue, port));
        }
        finally { listener.Stop(); }
    }

    [Fact]
    public void PerPidPortCheck_FailClosedNeverGlobal()
    {
        // Structural pin: the per-PID check must fail closed (false) when
        // verification is unavailable — never degrade to the global port
        // check, which would let `stop` signal an unverified process.
        var src = SourceScan.Read("src", "Atheriz.Server", "Infrastructure", "PidFile.cs");
        var start = src.IndexOf("public static bool IsProcessListeningOnPort", StringComparison.Ordinal);
        var end = src.IndexOf("public static string LocateServerPidFile", StringComparison.Ordinal);
        var body = src.Substring(start, end - start);
        Assert.DoesNotContain("return IsPortListening(port)", body);
        Assert.Contains("if (!tablesRead) return false", body);
    }

}
