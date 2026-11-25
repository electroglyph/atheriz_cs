using Atheriz.Core.Tests;
using Atheriz.Server.Infrastructure;

namespace Atheriz.Core.Tests.Features.Hosting;

[Collection("Ported")]
public class GameHostScaffoldTests
{
    [Fact]
    public void Scaffold_EmitsTypedGameHostProjectAndEntryPoint()
    {
        using var env = GlobalTestEnv.Enter();
        var oldUser = Environment.GetEnvironmentVariable("ATHERIZ_SUPERUSER_USERNAME");
        var oldPassword = Environment.GetEnvironmentVariable("ATHERIZ_SUPERUSER_PASSWORD");
        Environment.SetEnvironmentVariable("ATHERIZ_SUPERUSER_USERNAME", "hostadmin");
        Environment.SetEnvironmentVariable("ATHERIZ_SUPERUSER_PASSWORD", "hostPass123");
        var root = Path.Combine(Path.GetTempPath(), "atheriz_host_scaffold_" + Guid.NewGuid().ToString("N"));
        var folder = Path.Combine(root, "hostgame");
        try
        {
            Assert.True(GameTemplateGenerator.CreateGameFolder(folder, "hostgame", overwrite: true));

            var project = File.ReadAllText(Path.Combine(folder, "hostgame.Host.csproj"));
            Assert.Contains("<OutputType>Exe</OutputType>", project, StringComparison.Ordinal);
            Assert.Contains("<EnableDefaultCompileItems>false</EnableDefaultCompileItems>", project, StringComparison.Ordinal);
            Assert.Contains("<Compile Include=\"HostProgram.cs\" />", project, StringComparison.Ordinal);
            Assert.Contains("hostgame.csproj", project, StringComparison.Ordinal);
            Assert.Contains("Atheriz.Core.csproj", project, StringComparison.Ordinal);
            Assert.Contains("Atheriz.Server.csproj", project, StringComparison.Ordinal);
            Assert.Contains("<FrameworkReference Include=\"Microsoft.AspNetCore.App\" />", project, StringComparison.Ordinal);

            var gameProject = File.ReadAllText(Path.Combine(folder, "hostgame.csproj"));
            Assert.Contains("<Compile Remove=\"HostProgram.cs\" />", gameProject, StringComparison.Ordinal);

            var program = File.ReadAllText(Path.Combine(folder, "HostProgram.cs"));
            Assert.Contains("new GeneratedGameBootstrap()", program, StringComparison.Ordinal);
            Assert.Contains("AtherizCli.InvokeAsync", program, StringComparison.Ordinal);

            var launcher = File.ReadAllText(Path.Combine(folder, "atheriz.sh"));
            Assert.Contains("hostgame.Host.csproj", launcher, StringComparison.Ordinal);
            Assert.Contains("hostgame.Host.dll", launcher, StringComparison.Ordinal);
        }
        finally
        {
            Environment.SetEnvironmentVariable("ATHERIZ_SUPERUSER_USERNAME", oldUser);
            Environment.SetEnvironmentVariable("ATHERIZ_SUPERUSER_PASSWORD", oldPassword);
            try { Directory.Delete(root, recursive: true); } catch { }
        }
    }
}
