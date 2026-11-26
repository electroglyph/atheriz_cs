using Atheriz.Server.Deployment;

namespace Atheriz.Core.Tests.Features.Hosting;

// A failed deployment must leave the working site alone: staging is only
// valid after every required input is known present, so cleaning the old
// output first can never delete good files before the failure aborts.
[Collection("Ported")]
public class DeployPreflightTests
{
    private static string NewDir(string prefix)
    {
        var dir = Path.Combine(Path.GetTempPath(), prefix + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static void StageGoodDeployment(string gameWebRoot)
    {
        var staticRoot = Path.Combine(gameWebRoot, "static");
        Directory.CreateDirectory(Path.Combine(staticRoot, "assets"));
        Directory.CreateDirectory(Path.Combine(staticRoot, "webclient"));
        File.WriteAllText(Path.Combine(staticRoot, "webclient", "index.html"), "GOOD");
        File.WriteAllText(Path.Combine(staticRoot, "assets", "a.bin"), "x");
    }

    [Fact]
    public async Task DeployGame_MissingEntryPage_PreservesWorkingSite()
    {
        var tmp = NewDir("wdep_preflight_");
        var gameWeb = Path.Combine(tmp, "web");
        StageGoodDeployment(gameWeb);
        // Bare dist (no webclient checkout above it, so no npm build): has
        // assets but neither entry page.
        var dist = Path.Combine(tmp, "dist");
        Directory.CreateDirectory(Path.Combine(dist, "assets"));
        File.WriteAllText(Path.Combine(dist, "assets", "a.bin"), "x");
        var template = Path.GetTempFileName();
        try
        {
            var rc = await WebDeployer.DeployGameAsync(
                dist, fontsDir: null, template, gameWeb, clean: true,
                new StringWriter(), new StringWriter());
            Assert.Equal(1, rc);
            Assert.Equal("GOOD", File.ReadAllText(Path.Combine(gameWeb, "static", "webclient", "index.html")));
            Assert.True(File.Exists(Path.Combine(gameWeb, "static", "assets", "a.bin")));
        }
        finally { try { Directory.Delete(tmp, true); } catch { } try { File.Delete(template); } catch { } }
    }

    [Fact]
    public async Task DeployGame_MissingTemplate_PreservesWorkingSite()
    {
        var tmp = NewDir("wdep_preflight_tpl_");
        var gameWeb = Path.Combine(tmp, "web");
        StageGoodDeployment(gameWeb);
        var dist = Path.Combine(tmp, "dist");
        Directory.CreateDirectory(Path.Combine(dist, "assets"));
        File.WriteAllText(Path.Combine(dist, "assets", "a.bin"), "x");
        Directory.CreateDirectory(Path.Combine(dist, "webclient"));
        File.WriteAllText(Path.Combine(dist, "webclient", "index.html"), "<html>new</html>");
        File.WriteAllText(Path.Combine(dist, "index.html"), "<html>draw</html>");
        try
        {
            var err = new StringWriter();
            var rc = await WebDeployer.DeployGameAsync(
                dist, fontsDir: null, Path.Combine(tmp, "missing-template.html"), gameWeb, clean: true,
                new StringWriter(), err);
            Assert.Equal(1, rc);
            Assert.Contains("template", err.ToString(), StringComparison.OrdinalIgnoreCase);
            Assert.Equal("GOOD", File.ReadAllText(Path.Combine(gameWeb, "static", "webclient", "index.html")));
            Assert.True(File.Exists(Path.Combine(gameWeb, "static", "assets", "a.bin")));
        }
        finally { try { Directory.Delete(tmp, true); } catch { } }
    }
}
