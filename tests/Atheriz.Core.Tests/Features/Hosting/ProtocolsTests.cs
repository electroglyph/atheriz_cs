using Atheriz.Core.Network;
using Atheriz.Core.Settings;
using Atheriz.Server.Hosting;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Atheriz.Core.Tests.Features.Hosting;

// Protocol service wiring: the telnet listener is a hosted service exactly
// when telnet is enabled. Replaces the old string-allowlist Setup pins.
[Collection("Ported")]
public sealed class ProtocolsTests
{
    [Fact]
    public async Task MapWebSockets_TelnetDisabled_InitializesSharedConnectionManager()
    {
        using var env = GlobalTestEnv.Enter();
        var builder = WebApplication.CreateBuilder();
        builder.Configuration["Atheriz:SavePath"] = env.TempPath;
        builder.Configuration["Atheriz:SecretPath"] = Path.Combine(env.TempPath, "secret");
        builder.Configuration["Atheriz:TelnetEnabled"] = "false";
        builder.Configuration["Atheriz:WebsocketEnabled"] = "true";
        ServerHost.AddAtherizCore(builder.Services, builder.Configuration);
        Protocols.AddAtherizProtocols(builder.Services, builder.Configuration);
        await using var app = builder.Build();
        ConnectionManager.GlobalInstance = null;
        try
        {
            ServerHost.MapWebSockets(app, app.Services.GetRequiredService<AtherizSettings>());
            var manager = ConnectionManager.GlobalInstance;
            Assert.NotNull(manager);
            Assert.Same(manager, app.Services.GetRequiredService<ConnectionManager>());
        }
        finally
        {
            ConnectionManager.GlobalInstance?.Atp.Dispose();
            ConnectionManager.GlobalInstance = null;
        }
    }

    private static ServiceCollection ServicesWithFlag(bool telnetEnabled, out IConfiguration config)
    {
        var services = new ServiceCollection();
        config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["Atheriz:TelnetEnabled"] = telnetEnabled ? "true" : "false" })
            .Build();
        return services;
    }

    [Fact]
    public void AddAtherizProtocols_RegistersTelnetWhenEnabled()
    {
        var services = ServicesWithFlag(true, out var config);
        Protocols.AddAtherizProtocols(services, config);
        Assert.Contains(services, d => d.ServiceType == typeof(IHostedService));
    }

    [Fact]
    public void AddAtherizProtocols_SkipsTelnetWhenDisabled()
    {
        var services = ServicesWithFlag(false, out var config);
        Protocols.AddAtherizProtocols(services, config);
        Assert.DoesNotContain(services, d => d.ServiceType == typeof(IHostedService));
    }
}
