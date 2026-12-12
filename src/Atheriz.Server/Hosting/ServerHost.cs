using System.Net;
using Atheriz.Core.Network;
using Atheriz.Core.Plugins;
using Atheriz.Server.Cli;
using Microsoft.AspNetCore.Authentication;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Atheriz.Server.Hosting;

// Foreground server startup shared by start/new/restart/reset. Returns the
// process exit code instead of exiting: the CLI applies it. Two builds:
// WebApplication when HTTP is on (routes, static files, admin), plain
// generic Host when off (telnet/game protocols only — Kestrel never starts,
// so no bind and no NullWebServer stand-in).
public static class ServerHost
{
    internal static void AddAtherizCore(IServiceCollection services, IConfiguration config)
    {
        services.Configure<AtherizSettings>(config.GetSection("Atheriz"));
        services.AddSingleton<IValidateOptions<AtherizSettings>, AtherizSettingsValidator>();
        services.AddOptions<AtherizSettings>().ValidateOnStart();
        // Overrides must be added to Configuration before Build so
        // IOptionsMonitor.CurrentValue reflects them; delegates read after Build.
        services.AddSingleton(sp => sp.GetRequiredService<IOptionsMonitor<AtherizSettings>>().CurrentValue);
        services.AddSingleton<ConnectionManager>(sp => new ConnectionManager(settings: sp.GetRequiredService<IOptionsMonitor<AtherizSettings>>().CurrentValue));
        services.AddSingleton<GameTokenService>();
        AdminAuthServices.AddAdminAuth(services);
        services.AddAuthentication()
            .AddScheme<AuthenticationSchemeOptions, GameAuthHandler>(GameAuthHandler.SchemeName, null);
    }

    internal static void MapWebSockets(WebApplication app, AtherizSettings settings)
    {
        if (!settings.WebsocketEnabled) return;
        // The handler needs the shared manager even when no Telnet listener starts.
        _ = app.Services.GetRequiredService<ConnectionManager>();
        app.Map("/ws", ctx => WebSocketHandler.HandleAsync(ctx, settings));
    }

    internal static void ApplyCliOverrides(ConfigurationManager config, int? port, string? host, int? telnetPort)
    {
        if (port is not null) config.AddInMemoryCollection(new Dictionary<string, string?> { ["Atheriz:WebserverPort"] = port.Value.ToString() });
        if (telnetPort is not null) config.AddInMemoryCollection(new Dictionary<string, string?> { ["Atheriz:TelnetPort"] = telnetPort.Value.ToString() });
        if (host is not null) config.AddInMemoryCollection(new Dictionary<string, string?> { ["Atheriz:WebserverInterface"] = host, ["Atheriz:TelnetInterface"] = host });
    }

    internal static bool EnsureDirs(AtherizSettings s)
    {
        try { Atheriz.Core.Utils.PathGuards.GuardSavePath(s.SavePath); } catch (InvalidOperationException ex) { Console.Error.WriteLine(ex.Message); return false; }
        try { Atheriz.Core.Utils.PathGuards.GuardSecretPath(s.SecretPath); } catch (InvalidOperationException ex) { Console.Error.WriteLine(ex.Message); return false; }
        Atheriz.Core.Utils.PathGuards.EnsureSaveDirectory(s.SavePath);
        Atheriz.Core.Utils.PathGuards.EnsureSecretDirectory(s.SecretPath);
        return true;
    }

    private static AtherizSettings? ResolveSettings(IServiceProvider services)
    {
        var settings = services.GetRequiredService<AtherizSettings>();
        var validator = services.GetRequiredService<IValidateOptions<AtherizSettings>>();
        var result = validator.Validate(null, settings);
        if (result.Failed)
        {
            Console.Error.WriteLine($"Settings validation failed: {result.FailureMessage}");
            return null;
        }
        return settings;
    }

    private static readonly Lock _shutdownLock = new();
    private static IDisposable? _stoppingReg;
    private static EventHandler? _exitHandler;
    private static ConsoleCancelEventHandler? _cancelHandler;

    private static void RegisterShutdown(IHostApplicationLifetime lifetime, AtherizSettings settings, PidFile? pidFile, bool withToken)
    {
        // Single owner: every run used to append another
        // ApplicationStopping/ProcessExit/CancelKeyPress registration with no
        // unregister, so a second host in one process fired N x DoShutdown,
        // N x pidFile.Release and deleted a different generation's token per
        // stale closure. Re-registering replaces the previous owner's hooks.
        Action stopping = () =>
        {
            try { ServerLifecycle.DoShutdown(settings); } catch { }
            try { pidFile?.Release(); } catch { }
            if (withToken) try { AdminToken.DeleteToken(settings.SecretPath); } catch { }
            Console.WriteLine("Server stopped.");
        };
        EventHandler onExit = (s, e) =>
        {
            try { pidFile?.Release(); } catch { }
            if (withToken) try { AdminToken.DeleteToken(settings.SecretPath); } catch { }
        };
        ConsoleCancelEventHandler onCancel = (s, e) => { e.Cancel = true; lifetime.StopApplication(); };
        lock (_shutdownLock)
        {
            if (_stoppingReg is not null) { try { _stoppingReg.Dispose(); } catch { } _stoppingReg = null; }
            if (_exitHandler is not null) { try { AppDomain.CurrentDomain.ProcessExit -= _exitHandler; } catch { } _exitHandler = null; }
            if (_cancelHandler is not null) { try { Console.CancelKeyPress -= _cancelHandler; } catch { } _cancelHandler = null; }
            _stoppingReg = lifetime.ApplicationStopping.Register(stopping);
            _exitHandler = onExit;
            AppDomain.CurrentDomain.ProcessExit += _exitHandler;
            _cancelHandler = onCancel;
            Console.CancelKeyPress += _cancelHandler;
        }
    }

    public static async Task<int> RunForegroundAsync(int? portOverride, string? hostOverride, int? telnetOverride, IGameBootstrap? bootstrap = null)
    {
        // Fail closed before claiming: an unparseable interface must never
        // bind a fallback (Kestrel and telnet both require literal IPs).
        // Shared gate with the background parent (DaemonSpawner.IsSafeHost).
        if (!DaemonSpawner.IsSafeHost(hostOverride))
        {
            Console.Error.WriteLine($"Invalid --host value: {hostOverride}");
            return 2;
        }
        // Captured before detach: TryDetachThisProcess clears the marker.
        bool daemon = DaemonDetach.IsDaemonChild;
        if (daemon) { DaemonDetach.TryDetachThisProcess(); DaemonCrashLog.Install(); }
        // Branch on pre-CLI configuration: no flag overrides WebserverEnabled.
        if (!StopHandler.EffectiveSettingsValue.WebserverEnabled)
            return await RunHeadlessAsync(portOverride, hostOverride, telnetOverride, bootstrap).ConfigureAwait(false);

        var builder = WebApplication.CreateBuilder();
        if (daemon) builder.Logging.ClearProviders();
        AddAtherizCore(builder.Services, builder.Configuration);
        ApplyCliOverrides(builder.Configuration, portOverride, hostOverride, telnetOverride);
        builder.Host.ConfigureHostOptions(o => o.ShutdownTimeout = TimeSpan.FromSeconds(5));
        builder.WebHost.ConfigureKestrel((ctx, opts) => KestrelConfig.ConfigureKestrel(opts, ctx.Configuration.GetSection("Atheriz").Get<AtherizSettings>() ?? AtherizSettings.Global));
        Protocols.AddAtherizProtocols(builder.Services, builder.Configuration);
        var app = builder.Build();
        var settings = ResolveSettings(app.Services);
        if (settings is null) return 1;
        AtherizSettings.Global = settings;
        try { Atheriz.Core.AtherizLogger.ApplySettings(settings); } catch { }
        if (daemon) { try { Atheriz.Core.AtherizLogger.LogInformation($"Daemon detach: {DaemonDetach.DetachNote}."); } catch { } }
        if (!EnsureDirs(settings)) return 1;
        if (!PidFile.TryAcquire(settings.SavePath, out var pidFile, out var pidReason, settings.WebserverPort)) { Console.WriteLine(pidReason ?? "Failed to acquire PID file."); return 1; }
        Console.WriteLine($"PID {Environment.ProcessId} acquired at {Path.Combine(settings.SavePath, "server.pid")}");
        try { _ = AdminToken.EnsureToken(settings.SecretPath); }
        catch (Exception ex) { Console.Error.WriteLine($"Failed to ensure admin token: {ex}"); pidFile?.Release(); return 1; }
        Console.WriteLine($"Admin token ensured at {Path.Combine(settings.SecretPath, "admin.token")}");
        try { ServerLifecycle.DoStartup(settings, bootstrap); }
        catch (Exception ex) { Console.Error.WriteLine($"Startup tasks failed: {ex}"); pidFile?.Release(); AdminToken.DeleteToken(settings.SecretPath); return 1; }
        app.UseWebSockets(new WebSocketOptions { KeepAliveInterval = TimeSpan.FromSeconds(20) });
        StaticFileConfig.Configure(app, settings);
        MapWebSockets(app, settings);
        app.UseAuthentication();
        app.UseAuthorization();
        app.MapAdminRoutes(settings);
        app.MapGameAdminRoutes();
        ConfiguredProtocols.Register(app, settings);
        if (!daemon) PrintBanners(settings);
        var lifetime = app.Services.GetRequiredService<IHostApplicationLifetime>();
        RegisterShutdown(lifetime, settings, pidFile, withToken: true);
        await app.RunAsync().ConfigureAwait(false);
        return 0;
    }

    private const string HeadlessBanner = "Web server disabled (WebserverEnabled=false); HTTP, webclient, WebSocket and admin routes are off. Telnet and game protocols still run.";

    // No-HTTP build: generic host, telnet/game protocols only.
    internal static async Task<int> RunHeadlessAsync(int? portOverride, string? hostOverride, int? telnetOverride, IGameBootstrap? bootstrap = null)
    {
        // Captured before detach: TryDetachThisProcess clears the marker.
        bool daemon = DaemonDetach.IsDaemonChild;
        if (daemon) { DaemonDetach.TryDetachThisProcess(); DaemonCrashLog.Install(); }
        var builder = Host.CreateApplicationBuilder();
        if (daemon) builder.Logging.ClearProviders();
        AddAtherizCore(builder.Services, builder.Configuration);
        ApplyCliOverrides(builder.Configuration, portOverride, hostOverride, telnetOverride);
        builder.Services.Configure<HostOptions>(o => o.ShutdownTimeout = TimeSpan.FromSeconds(5));
        Protocols.AddAtherizProtocols(builder.Services, builder.Configuration);
        var host = builder.Build();
        var settings = ResolveSettings(host.Services);
        if (settings is null) return 1;
        AtherizSettings.Global = settings;
        try { Atheriz.Core.AtherizLogger.ApplySettings(settings); } catch { }
        if (daemon) { try { Atheriz.Core.AtherizLogger.LogInformation($"Daemon detach: {DaemonDetach.DetachNote}."); } catch { } }
        if (!EnsureDirs(settings)) return 1;
        if (!PidFile.TryAcquire(settings.SavePath, out var pidFile, out var pidReason, settings.WebserverPort)) { Console.WriteLine(pidReason ?? "Failed to acquire PID file."); return 1; }
        Console.WriteLine($"PID {Environment.ProcessId} acquired at {Path.Combine(settings.SavePath, "server.pid")}");
        try { ServerLifecycle.DoStartup(settings, bootstrap); }
        catch (Exception ex) { Console.Error.WriteLine($"Startup tasks failed: {ex}"); pidFile?.Release(); return 1; }
        ConfiguredProtocols.Register(host, settings);
        if (!daemon) PrintBanners(settings);
        var lifetime = host.Services.GetRequiredService<IHostApplicationLifetime>();
        RegisterShutdown(lifetime, settings, pidFile, withToken: false);
        await host.RunAsync().ConfigureAwait(false);
        return 0;
    }

    internal static void PrintBanners(AtherizSettings settings)
    {
        foreach (var line in FormatBannerLines(settings)) Console.WriteLine(line);
    }

    // Shared banner text with the background parent (DaemonSpawner prints
    // these while the detached child stays silent): same lines in both.
    /// <summary>Startup banner lines for the configured server.</summary>
    public static string[] FormatBannerLines(AtherizSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        var lines = settings.WebserverEnabled ? FormatWebBannerLines(settings) : [HeadlessBanner];
        if (settings.TelnetEnabled)
            lines.Add($"Telnet server available at {FormatEndpoint(settings.TelnetInterface, settings.TelnetPort)}");
        return [.. lines];
    }

    private static List<string> FormatWebBannerLines(AtherizSettings settings)
    {
        var lines = new List<string>();
        var endpoint = FormatEndpoint(settings.WebserverInterface, settings.WebserverPort);
        var scheme = "http";
        if (!string.IsNullOrEmpty(settings.SslCertFile) && File.Exists(settings.SslCertFile ?? string.Empty))
        {
            // Claim https only when the cert actually loads; with
            // AllowInsecureTlsFallback the plaintext fallback serves http.
            try { Atheriz.Core.Utils.TlsCertLoader.Load(settings.SslCertFile!, settings.SslKeyFile)?.Dispose(); scheme = "https"; }
            catch when (settings.AllowInsecureTlsFallback) { scheme = "http"; }
        }
        lines.Add($"Web server listening on {ToLink($"{scheme}://{endpoint}")}");
        lines.Add($"Webclient available at {ToLink($"{scheme}://{endpoint}/webclient/index.html")}");
        // The WebSocket endpoint is shown with the http(s) scheme, not
        // ws(s): terminals linkify http(s) on sight but ignore ws(s), and a
        // plain GET on /ws answers 400, so the link is both clickable and
        // a live-server check. The webclient builds its ws(s) URL from this
        // same host/port/path.
        if (settings.WebsocketEnabled) lines.Add($"WebSocket server available at {ToLink($"{scheme}://{endpoint}/ws")}");
        if (!string.IsNullOrEmpty(settings.SslCertFile))
        {
            lines.Add($"SSL is enabled (cert: {settings.SslCertFile})");
            if (!File.Exists(settings.SslCertFile)) lines.Add($"WARNING: SSL cert file not found: {settings.SslCertFile}");
            if (!string.IsNullOrEmpty(settings.SslKeyFile)) { lines.Add($"SSL status: separate key file ({settings.SslKeyFile})"); if (!File.Exists(settings.SslKeyFile)) lines.Add($"WARNING: SSL key file not found: {settings.SslKeyFile}"); }
            else lines.Add("SSL status: combined PEM (private key embedded)");
        }
        else lines.Add("SSL is disabled (set SSL_CERTFILE to enable)");
        return lines;
    }

    private static string FormatEndpoint(string? host, int port)
    {
        var displayHost = ToConnectHost(host);
        return displayHost.Contains(':') ? $"[{displayHost}]:{port}" : $"{displayHost}:{port}";
    }

    // Bind-any addresses are not dialable, so banners show loopback: the
    // printed links connect locally instead of to 0.0.0.0 or ::.
    internal static string ToConnectHost(string? host)
    {
        if (string.IsNullOrWhiteSpace(host)) return "127.0.0.1";
        var trimmed = host.Trim();
        if (IPAddress.TryParse(trimmed, out var ip))
        {
            if (ip.Equals(IPAddress.Any)) return "127.0.0.1";
            if (ip.Equals(IPAddress.IPv6Any)) return "::1";
        }
        return trimmed;
    }

    // OSC 8 hyperlink: terminals linkify http(s) on sight, so wrapping
    // keeps the visible text identical while making the URL clickable even
    // where the terminal would otherwise only linkify a bare domain.
    // Terminals without OSC 8 fall back to showing the plain URL text.
    internal static string ToLink(string url) => $"\x1b]8;;{url}\x1b\\{url}\x1b]8;;\x1b\\";
}
