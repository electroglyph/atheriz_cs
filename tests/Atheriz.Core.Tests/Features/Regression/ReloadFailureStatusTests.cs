using System.Net;
using System.Text.Json;
using Atheriz.Core.Settings;
using Atheriz.Server.Hosting;
using Atheriz.Server.Infrastructure;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;

namespace Atheriz.Core.Tests.Features.Regression;

[Collection("Ported")]
public class ReloadFailureStatusTests
{
    [Fact]
    public async Task ReloadRoute_CompilationFailureReportsErrorInSuccessfulHttpResponse()
    {
        using var env = GlobalTestEnv.Enter();
        var save = Path.Combine(env.TempPath, "save");
        Directory.CreateDirectory(save);
        var settings = new AtherizSettings { SavePath = save, SecretPath = Path.Combine(env.TempPath, "secret") };
        var token = AdminToken.EnsureToken(settings.SecretPath);
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { ContentRootPath = env.TempPath });
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Services.AddSingleton(settings);
        AdminAuthServices.AddAdminAuth(builder.Services);
        await using var app = builder.Build();
        app.MapAdminRoutes(settings);
        app.UseAuthentication();
        app.UseAuthorization();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await app.StartAsync(deadline.Token);
        using var client = new HttpClient { BaseAddress = new Uri(Assert.Single(app.Urls)) };

        async Task<string?> ReadStatus()
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, "/_internal/hot_reload");
            request.Headers.Add("X-Admin-Token", token);
            using var response = await client.SendAsync(request, deadline.Token);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync(deadline.Token));
            return body.RootElement.GetProperty("status").GetString();
        }

        Assert.Equal("ok", await ReadStatus());
        File.WriteAllText(Path.Combine(env.TempPath, "broken.csproj"), "<Project><broken>");
        Assert.Equal("error", await ReadStatus());
    }
}
