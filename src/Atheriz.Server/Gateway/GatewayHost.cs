using System.IO.Pipes;
using Atheriz.Server.Cli;
using Atheriz.Server.Hosting;
using Yarp.ReverseProxy.Forwarder;

namespace Atheriz.Server.Gateway;

internal static class GatewayHost
{
    private static string Marker(AtherizSettings settings) => Path.Combine(settings.SavePath, "gateway.pid");
    private static string PipeName(int pid) => $"atheriz-gateway-{pid}";

    internal static async Task<int?> ControlAsync(string command)
    {
        var settings = StopHandler.EffectiveSettingsValue;
        if (PidFile.TryReadPid(Marker(settings)) is not int pid ||
            PidFile.TryReadPid(Path.Combine(settings.SavePath, "server.pid")) != pid) return null;
        try
        {
            using var client = new NamedPipeClientStream(".", PipeName(pid), PipeDirection.InOut,
                PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
            using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(5));
            await client.ConnectAsync(3000, deadline.Token);
            using var writer = new StreamWriter(client, leaveOpen: true) { AutoFlush = true };
            using var reader = new StreamReader(client, leaveOpen: true);
            await writer.WriteLineAsync(command);
            var result = await reader.ReadLineAsync(deadline.Token);
            Console.WriteLine(command == "stop" && result == "ok"
                ? "Graceful shutdown request accepted; the server will stop itself."
                : result);
            if (result != "ok") return 1;
            if (command == "stop")
            {
                try
                {
                    using var gateway = Process.GetProcessById(pid);
                    await gateway.WaitForExitAsync(deadline.Token);
                }
                catch (ArgumentException) { } // The gateway has already exited.
            }
            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"Gateway control failed: {ex.Message}");
            return 1;
        }
    }

    private static async Task ControlLoopAsync(Gateway gateway, CancellationTokenSource stopping)
    {
        // A second request must reach the single-flight check while a build is
        // running. Serializing the accept loop would queue a second restart.
        List<Task> clients = [];
        try
        {
            while (!stopping.IsCancellationRequested)
            {
                clients.RemoveAll(static task => task.IsCompleted);
                if (clients.Count >= 8)
                {
                    await Task.WhenAny(clients);
                    continue;
                }
                var pipe = new NamedPipeServerStream(PipeName(Environment.ProcessId), PipeDirection.InOut,
                    NamedPipeServerStream.MaxAllowedServerInstances, PipeTransmissionMode.Byte,
                    PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
                try { await pipe.WaitForConnectionAsync(stopping.Token); }
                catch { pipe.Dispose(); throw; }
                clients.Add(HandleControlAsync(pipe, gateway, stopping));
            }
        }
        catch (OperationCanceledException) when (stopping.IsCancellationRequested) { }
        finally { await Task.WhenAll(clients); }
    }

    private static async Task HandleControlAsync(NamedPipeServerStream pipe, Gateway gateway, CancellationTokenSource stopping)
    {
        using (pipe)
        {
            try
            {
                using var reader = new StreamReader(pipe, leaveOpen: true);
                using var writer = new StreamWriter(pipe, leaveOpen: true) { AutoFlush = true };
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(stopping.Token);
                timeout.CancelAfter(TimeSpan.FromSeconds(5));
                var command = await reader.ReadLineAsync(timeout.Token);
                var result = command switch
                {
                    "restart" => await gateway.RestartAsync(),
                    "stop" => null,
                    _ => "Unknown gateway command."
                };
                await writer.WriteLineAsync(result ?? "ok");
                if (command == "stop") await stopping.CancelAsync();
            }
            catch (Exception ex) when (ex is IOException or OperationCanceledException)
            {
                Console.Error.WriteLine(ex.Message);
            }
        }
    }

    internal static async Task<int> RunAsync(int? port, string? host, int? telnet)
    {
        if (DaemonDetach.IsDaemonChild) { DaemonDetach.TryDetachThisProcess(); DaemonCrashLog.Install(); }
        var builder = WebApplication.CreateBuilder();
        // Inherit only explicit overrides. A changed listener setting in a game
        // file must still be visible to the replacement compatibility check.
        if (port.HasValue) Environment.SetEnvironmentVariable("Atheriz__WebserverPort", port.Value.ToString());
        if (telnet.HasValue) Environment.SetEnvironmentVariable("Atheriz__TelnetPort", telnet.Value.ToString());
        if (host is not null)
        {
            Environment.SetEnvironmentVariable("Atheriz__WebserverInterface", host);
            Environment.SetEnvironmentVariable("Atheriz__TelnetInterface", host);
        }
        ServerHost.ApplyCliOverrides(builder.Configuration, port, host, telnet);
        ServerHost.AddAtherizCore(builder.Services, builder.Configuration);
        builder.Services.AddHttpForwarder();
        builder.WebHost.ConfigureKestrel((ctx, options) => KestrelConfig.ConfigureKestrel(options,
            ctx.Configuration.GetSection("Atheriz").Get<AtherizSettings>() ?? new()));
        await using var app = builder.Build();
        var settings = app.Services.GetRequiredService<AtherizSettings>();
        AtherizSettings.Global = settings;
        if (!ServerHost.EnsureDirs(settings)) return 1;
        if (settings.TelnetMaxLine > Frame.MaxBytes / 3 ||
            settings.WebsocketMaxPendingBytes > Frame.MaxBytes || settings.TelnetMaxPendingBytes > Frame.MaxBytes)
        {
            Console.Error.WriteLine("Configured transport limits exceed the gateway frame size.");
            return 1;
        }
        if (!PidFile.TryAcquire(settings.SavePath, out var claim, out string? reason, settings.WebserverPort))
        {
            Console.Error.WriteLine(reason);
            return 1;
        }
        using var owner = claim;
        using var stopping = CancellationTokenSource.CreateLinkedTokenSource(app.Lifetime.ApplicationStopping);
        var gateway = new Gateway(settings);
        using var client = new HttpMessageInvoker(new SocketsHttpHandler
        {
            UseCookies = false, AllowAutoRedirect = false, UseProxy = false
        });
        void Cancel(object? sender, ConsoleCancelEventArgs e) { e.Cancel = true; stopping.Cancel(); }
        Console.CancelKeyPress += Cancel;
        try
        {
            await gateway.StartAsync();
            if (settings.WebserverEnabled)
            {
                AdminToken.EnsureToken(settings.SecretPath);
                app.UseWebSockets(new WebSocketOptions { KeepAliveInterval = TimeSpan.FromSeconds(20) });
                app.UseAuthentication();
                app.UseAuthorization();
                if (settings.WebsocketEnabled) app.Map("/ws", gateway.WebAsync);
                app.MapGet("/health", () => Results.Json(new { status = "ok", server = settings.ServerName }));
                app.MapGet("/ready", () => gateway.Ready
                    ? Results.Json(new { status = "ok", server = settings.ServerName })
                    : Results.Json(new { status = "starting", server = settings.ServerName }, statusCode: 503));
                async Task<AdminResult> ReloadAsync(HttpContext ctx)
                {
                    if (AdminRoutes.IsBodyTooLarge(ctx)) return new AdminResult("error", "Request body too large.");
                    string? error = await gateway.RestartAsync();
                    return new AdminResult(error is null ? "ok" : "error", error);
                }
                app.MapPost("/_internal/restart", (Delegate)ReloadAsync).RequireAuthorization(AdminAuthServices.Policy);
                app.MapPost("/_internal/hot_reload", (Delegate)ReloadAsync).RequireAuthorization(AdminAuthServices.Policy);
                app.MapPost("/_internal/shutdown", (HttpContext ctx) =>
                {
                    if (AdminRoutes.IsBodyTooLarge(ctx)) return new AdminResult("error", "Request body too large.");
                    ctx.Response.OnCompleted(stopping.CancelAsync);
                    return new AdminResult("ok", null);
                }).RequireAuthorization(AdminAuthServices.Policy);
                var forwarder = app.Services.GetRequiredService<IHttpForwarder>();
                app.Map("/{**path}", (HttpContext ctx) => gateway.ProxyAsync(ctx, forwarder, client));
            }
            var control = ControlLoopAsync(gateway, stopping);

            var listener = settings.TelnetEnabled ? gateway.TelnetAsync(stopping.Token) : control;
            if (listener.IsCompleted) await listener;
            await File.WriteAllTextAsync(Marker(settings), Environment.ProcessId.ToString());
            if (settings.WebserverEnabled) await app.StartAsync();
            ServerHost.PrintBanners(settings);
            var finished = await Task.WhenAny(listener, control, Task.Delay(Timeout.InfiniteTimeSpan, stopping.Token));
            await finished;
            return 0;
        }
        catch (OperationCanceledException) when (stopping.IsCancellationRequested) { return 0; }
        finally
        {
            Console.CancelKeyPress -= Cancel;
            await stopping.CancelAsync();
            await gateway.StopAsync();
            if (settings.WebserverEnabled)
            {
                await app.StopAsync();
                AdminToken.DeleteToken(settings.SecretPath);
            }
            File.Delete(Marker(settings));
        }
    }
}
