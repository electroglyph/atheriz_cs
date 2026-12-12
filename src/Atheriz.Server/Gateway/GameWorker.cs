using System.IO.Pipes;
using System.Net;
using Atheriz.Core.Commands.LoggedIn;
using Atheriz.Core.Network;
using Atheriz.Core.Persistence;
using Atheriz.Core.Plugins;
using Atheriz.Server.Hosting;

namespace Atheriz.Server.Gateway;

internal static class GameWorker
{
    internal static string Describe(AtherizSettings s) => JsonSerializer.Serialize(new
    {
        Version = 1, Host = AppDomain.CurrentDomain.FriendlyName,
        Save = Path.GetFullPath(AtherizDbContextFactory.ResolveSavePath(s)),
        s.WebserverEnabled, s.WebserverInterface, s.WebserverPort, s.WebsocketEnabled,
        s.TelnetEnabled, s.TelnetInterface, s.TelnetPort, s.TelnetTlsEnabled, s.SslCertFile, s.SslKeyFile,
        s.WebsocketMaxMessageSize, s.TelnetMaxLine, s.ConnectionInputQueueLimit, s.MaxTotalConnections,
        s.MaxConnectionsPerIp, s.TelnetMaxPendingBytes, s.TelnetMaxPendingSends,
        s.WebsocketMaxPendingBytes, s.WebsocketMaxPendingSends
    });

    internal static async Task<int> RunAsync(string read, string write, IGameBootstrap? bootstrap)
    {
        using var pipe = new PipeLink(new AnonymousPipeClientStream(PipeDirection.In, read),
            new AnonymousPipeClientStream(PipeDirection.Out, write));
        var writer = pipe.WriteAsync();
        var builder = WebApplication.CreateBuilder();
        ServerHost.AddAtherizCore(builder.Services, builder.Configuration);
        builder.WebHost.ConfigureKestrel(options => options.Listen(IPAddress.Loopback, 0));
        await using var app = builder.Build();
        var settings = app.Services.GetRequiredService<AtherizSettings>();
        AtherizSettings.Global = settings;
        pipe.Send(Frame.Json(Kind.Hello, 0, Describe(settings)));
        Frame activate;
        try { activate = await pipe.ReceiveAsync(); }
        catch (EndOfStreamException) { return 0; }
        if (activate.Kind != Kind.Activate) return 1;
        AtherizLogger.ApplySettings(settings);
        var pool = GlobalServices.GetAsyncThreadPool();
        var manager = GlobalServices.GetConnectionManager(settings, pool);
        var connections = new WorkerConnections(manager, pipe, app.Services.GetRequiredService<GameTokenService>());
        var bindings = new Dictionary<long, Binding>();
        HashSet<long> closed = [];
        while (true)
        {
            var item = await pipe.ReceiveAsync();
            if (item.Kind == Kind.EndRestore) break;
            if (item.Kind == Kind.Close) closed.Add(item.Id);
            else if (item.Kind == Kind.Snapshot) bindings.Add(item.Id, item.Read<Binding>());
            else throw new InvalidDataException("Invalid startup sequence.");
        }
        void Restore()
        {
            foreach (var (id, session) in bindings)
                connections.Open(id, session.Peer, session);
        }
        bool replacing = activate.Id != 0;
        pool.PauseTicks(replacing);
        ServerLifecycle.DoStartup(settings, bootstrap, replacing ? Restore : null);
        bindings.Clear();
        foreach (var id in closed) await connections.DispatchAsync(new(Kind.Close, id));
        if (closed.Count != 0) await pool.DrainAsync().WaitAsync(TimeSpan.FromSeconds(10));
        closed.Clear();
        pool.PauseTicks(false);
        RestartCommand.GatewayRestart = player => pipe.Send(Frame.Json(Kind.Restart, 0, player.Id));
        if (settings.WebserverEnabled)
        {
            app.Use(async (ctx, next) =>
            {
                if (!IPAddress.TryParse(ctx.Request.Headers["X-Forwarded-For"], out var peer))
                {
                    ctx.Response.StatusCode = 400;
                    return;
                }
                ctx.Connection.RemoteIpAddress = peer;
                ctx.Request.Scheme = ctx.Request.Headers["X-Forwarded-Proto"].ToString();
                if (ctx.Request.Headers["X-Forwarded-Host"].FirstOrDefault() is { } host)
                    ctx.Request.Host = HostString.FromUriComponent(host);
                await next(ctx);
            });
            StaticFileConfig.Configure(app, settings);
            app.UseAuthentication();
            app.UseAuthorization();
            app.MapAdminRoutes(settings);
            app.MapGameAdminRoutes();
            await app.StartAsync();
        }
        ConfiguredProtocols.Register(app, settings);
        AtherizLogger.LogInformation($"Gateway worker {Environment.ProcessId} ready.");
        pipe.Send(Frame.Json(Kind.Ready, 0, settings.WebserverEnabled ? app.Urls.Single() : ""));
        bool reserved = false;
        while (!writer.IsCompleted)
        {
            Frame request;
            try { request = await pipe.ReceiveAsync(); }
            catch (EndOfStreamException) { return 1; }
            switch (request.Kind)
            {
                case Kind.Reserve:
                    if (!connections.CanRestart)
                    {
                        pipe.Send(Frame.Json(Kind.Refused, request.Id, "A prompt, guest session or puppet transition is active."));
                        break;
                    }
                    reserved = PluginReloader.ReserveForRestart();
                    pipe.Send(reserved ? new(Kind.Reserved, request.Id)
                        : Frame.Json(Kind.Refused, request.Id, "Reload in progress."));
                    break;
                case Kind.Release:
                    if (reserved) PluginReloader.ExitGate();
                    reserved = false;
                    break;
                case Kind.Check:
                    pipe.Send(new(manager.ShouldRefusePreSpawn(request.Text) ? Kind.Rejected : Kind.Accepted, request.Id));
                    break;
                case Kind.Open:
                    connections.Open(request.Id, request.Read<PeerInfo>());
                    break;
                case Kind.Pause:
                    manager.SuspendSweeps(true);
                    pool.PauseTicks(true);
                    try
                    {
                        await pool.DrainAsync().WaitAsync(TimeSpan.FromSeconds(10));
                        connections.CheckSessions();
                        var records = connections.Capture().ToArray();
                        var errors = CheckpointWriter.WriteCheckpoint(settings, "restart", forceNodes: true,
                            includeTime: settings.TimeSystemEnabled);
                        if (errors.Count > 0)
                            throw new IOException(string.Join(", ", errors.Select(e => e.Name + " " + e.Message)));
                        foreach (var record in records) pipe.Send(record);
                        pipe.Send(Frame.Json(Kind.Prepared, request.Id, records.Length));
                    }
                    catch (Exception ex)
                    {
                        AtherizLogger.LogError($"Restart deferred: {ex.Message}");
                        pipe.Send(Frame.Json(Kind.Refused, request.Id, ex.Message));
                    }
                    break;
                case Kind.Resume:
                    manager.SuspendSweeps(false);
                    pool.PauseTicks(false);
                    pipe.Send(new(Kind.Resumed, request.Id));
                    break;
                case Kind.Result:
                    var requester = request.Id == 0 ? null : ObjectRegistry.GetSingle(checked((int)request.Id));
                    ReloadCommand.Announce(request.Text, requester);
                    break;
                case Kind.Stop:
                    ServerLifecycle.DoShutdown(settings);
                    return 0;
                case Kind.Commit:
                    return 0;
                default:
                    await connections.DispatchAsync(request);
                    break;
            }
        }
        await writer;
        return 1;
    }
}
