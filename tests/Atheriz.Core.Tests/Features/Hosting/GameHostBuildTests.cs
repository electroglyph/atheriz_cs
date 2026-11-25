using Atheriz.Core.Plugins;
using Atheriz.Core.Settings;
using Atheriz.Core.Tests;

namespace Atheriz.Core.Tests.Features.Hosting;

[Collection("Ported")]
public class GameHostBuildTests
{
    [Fact]
    public void FindBuildProjects_IncludesHostAfterLibraryButLoadDiscoveryExcludesIt()
    {
        var root = StageProjects();
        try
        {
            var settings = new AtherizSettings { SavePath = Path.Combine(root, "save") };
            var loadProjects = PluginBuilder.FindGameProjects(settings);
            var buildProjects = PluginBuilder.FindBuildProjects(settings);

            Assert.Equal("game.csproj", Path.GetFileName(Assert.Single(loadProjects)));
            Assert.Equal(["game.csproj", "game.Host.csproj"], buildProjects.Select(Path.GetFileName));
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Fact]
    public void BuiltDllPath_MissingHostOutput_ReportsBuildNeeded()
    {
        var root = StageProjects();
        try
        {
            var host = Path.Combine(root, "game.Host.csproj");
            Assert.Null(PluginBuilder.BuiltDllPath(host));
            Assert.True(PluginBuilder.DllNeedsBuild(host, out var reason));
            Assert.Equal("no built dll", reason);
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Fact]
    public async Task BuildCoordinator_BuildsGameBeforeHostAndResolvesWebclient()
    {
        using var env = GlobalTestEnv.Enter();
        var root = StageProjects();
        try
        {
            var settings = new AtherizSettings { SavePath = Path.Combine(root, "save") };
            var projects = PluginBuilder.FindBuildProjects(settings);
            var built = new List<string>();
            var result = await BuildCoordinator.EnsureAllBuiltAsync(
                settings,
                engineRoot: root,
                gameProjects: projects,
                engineBuild: (_, _) => Task.FromResult(true),
                gameBuild: (project, _) =>
                {
                    built.Add(Path.GetFileName(project));
                    return Task.FromResult(true);
                },
                webclientBuild: (_, _, _) => Task.FromResult(new WebclientBuilder.WebclientBuildResult(true, false, "probe")),
                CancellationToken.None);

            Assert.True(result.Ok);
            Assert.Equal(["game.csproj", "game.Host.csproj"], built);
            Assert.Equal(2, result.GameBuilt);
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Fact]
    public async Task BuildCoordinator_FailedHostBuild_AbortsWithoutWebclient()
    {
        using var env = GlobalTestEnv.Enter();
        var root = StageProjects();
        try
        {
            var settings = new AtherizSettings { SavePath = Path.Combine(root, "save") };
            var projects = PluginBuilder.FindBuildProjects(settings);
            bool webclientCalled = false;
            var result = await BuildCoordinator.EnsureAllBuiltAsync(
                settings,
                engineRoot: root,
                gameProjects: projects,
                engineBuild: (_, _) => Task.FromResult(true),
                gameBuild: (project, _) => Task.FromResult(!project.EndsWith(".Host.csproj", StringComparison.OrdinalIgnoreCase)),
                webclientBuild: (_, _, _) =>
                {
                    webclientCalled = true;
                    return Task.FromResult(new WebclientBuilder.WebclientBuildResult(true, false, "probe"));
                },
                CancellationToken.None);

            Assert.False(result.Ok);
            Assert.Equal(1, result.GameBuilt);
            Assert.Contains("game.Host.csproj", result.Summary, StringComparison.Ordinal);
            Assert.False(webclientCalled);
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    private static string StageProjects()
    {
        var root = Path.Combine(Path.GetTempPath(), "atheriz_host_build_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        File.WriteAllText(Path.Combine(root, "game.csproj"), "<Project />");
        File.WriteAllText(Path.Combine(root, "game.Host.csproj"), "<Project />");
        return root;
    }
}
