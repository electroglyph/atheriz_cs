using Atheriz.Core.Tests;
using Atheriz.Server.Infrastructure;

namespace Atheriz.Core.Tests.Features.Hosting;

[Collection("Ported")]
public sealed class ScaffoldXmlEscapeTests
{
    [Fact]
    public void Scaffold_EscapesAmpersandInEnginePaths_ProducesValidProjectXml()
    {
        using var env = GlobalTestEnv.Enter();
        var oldUser = Environment.GetEnvironmentVariable("ATHERIZ_SUPERUSER_USERNAME");
        var oldPassword = Environment.GetEnvironmentVariable("ATHERIZ_SUPERUSER_PASSWORD");
        var oldRoot = Environment.GetEnvironmentVariable("ATHERIZ_ROOT");
        var engineBase = Path.Combine(Path.GetTempPath(), "atheriz_engamp_" + Guid.NewGuid().ToString("N") + "_a&b");
        var engineRoot = Path.Combine(engineBase, "engine");
        var gameBase = Path.Combine(Path.GetTempPath(), "atheriz_gameamp_" + Guid.NewGuid().ToString("N"));
        var folder = Path.Combine(gameBase, "hostgame");
        foreach (var project in new[] { "Atheriz.Core", "Atheriz.Server", "Atheriz.HookGen", "Atheriz.PluginGen" })
        {
            var directory = Path.Combine(engineRoot, "src", project);
            Directory.CreateDirectory(directory);
            File.WriteAllText(Path.Combine(directory, $"{project}.csproj"), "<Project />");
        }
        Environment.SetEnvironmentVariable("ATHERIZ_SUPERUSER_USERNAME", "escapeadmin");
        Environment.SetEnvironmentVariable("ATHERIZ_SUPERUSER_PASSWORD", "escapePass123");
        Environment.SetEnvironmentVariable("ATHERIZ_ROOT", engineRoot);
        try
        {
            Assert.True(GameTemplateGenerator.CreateGameFolder(folder, "hostgame", overwrite: true));
            foreach (var name in new[] { "hostgame.csproj", "hostgame.Host.csproj" })
            {
                var text = File.ReadAllText(Path.Combine(folder, name));
                System.Xml.Linq.XDocument.Parse(text);
                Assert.Contains("&amp;", text, StringComparison.Ordinal);
            }
        }
        finally
        {
            Environment.SetEnvironmentVariable("ATHERIZ_SUPERUSER_USERNAME", oldUser);
            Environment.SetEnvironmentVariable("ATHERIZ_SUPERUSER_PASSWORD", oldPassword);
            Environment.SetEnvironmentVariable("ATHERIZ_ROOT", oldRoot);
            try { Directory.Delete(engineBase, recursive: true); } catch { }
            try { Directory.Delete(gameBase, recursive: true); } catch { }
        }
    }

    [Fact]
    public void Scaffold_EscapesAngleBracketsAndQuotes_ProducesValidProjectXml()
    {
        using var env = GlobalTestEnv.Enter();
        var oldUser = Environment.GetEnvironmentVariable("ATHERIZ_SUPERUSER_USERNAME");
        var oldPassword = Environment.GetEnvironmentVariable("ATHERIZ_SUPERUSER_PASSWORD");
        var oldRoot = Environment.GetEnvironmentVariable("ATHERIZ_ROOT");
        var engineBase = Path.Combine(Path.GetTempPath(), "atheriz_engxml_" + Guid.NewGuid().ToString("N") + "_a<b>\"'c");
        var engineRoot = Path.Combine(engineBase, "engine");
        var gameBase = Path.Combine(Path.GetTempPath(), "atheriz_gamexml_" + Guid.NewGuid().ToString("N"));
        var folder = Path.Combine(gameBase, "hostgame");
        foreach (var project in new[] { "Atheriz.Core", "Atheriz.Server", "Atheriz.HookGen", "Atheriz.PluginGen" })
        {
            var directory = Path.Combine(engineRoot, "src", project);
            Directory.CreateDirectory(directory);
            File.WriteAllText(Path.Combine(directory, $"{project}.csproj"), "<Project />");
        }
        Environment.SetEnvironmentVariable("ATHERIZ_SUPERUSER_USERNAME", "escapeadmin");
        Environment.SetEnvironmentVariable("ATHERIZ_SUPERUSER_PASSWORD", "escapePass123");
        Environment.SetEnvironmentVariable("ATHERIZ_ROOT", engineRoot);
        try
        {
            Assert.True(GameTemplateGenerator.CreateGameFolder(folder, "hostgame", overwrite: true));
            foreach (var name in new[] { "hostgame.csproj", "hostgame.Host.csproj" })
            {
                var text = File.ReadAllText(Path.Combine(folder, name));
                var document = System.Xml.Linq.XDocument.Parse(text);
                Assert.NotNull(document.Root);
            }
        }
        finally
        {
            Environment.SetEnvironmentVariable("ATHERIZ_SUPERUSER_USERNAME", oldUser);
            Environment.SetEnvironmentVariable("ATHERIZ_SUPERUSER_PASSWORD", oldPassword);
            Environment.SetEnvironmentVariable("ATHERIZ_ROOT", oldRoot);
            try { Directory.Delete(engineBase, recursive: true); } catch { }
            try { Directory.Delete(gameBase, recursive: true); } catch { }
        }
    }
}
