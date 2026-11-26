using Atheriz.Server.Hosting;
using Atheriz.Server.Infrastructure;
using Microsoft.AspNetCore.Http;

namespace Atheriz.Core.Tests.Features.Hosting;

public class HostAntiPatternTests
{
    [Fact]
    public void DecodeMessage_PreservesAsciiAndMultibyte()
    {
        using var ms = new MemoryStream();
        var expected = "hello wörld ✓";
        var bytes = System.Text.Encoding.UTF8.GetBytes(expected);
        ms.Write(bytes, 0, bytes.Length);
        Assert.Equal(expected, WebSocketHandler.DecodeMessage(ms));
    }

    [Fact]
    public void DecodeMessage_EmptyStream_DecodesEmpty()
    {
        using var ms = new MemoryStream();
        Assert.Equal("", WebSocketHandler.DecodeMessage(ms));
    }

    [Fact]
    public async Task WriteFrame_SingleLineMatchesSplitContract()
    {
        var ctx = new DefaultHttpContext();
        ctx.Response.Body = new MemoryStream();
        await ServerLogEndpoints.WriteFrameAsync(ctx.Response, 7, 12345, "single line", default);
        ctx.Response.Body.Seek(0, SeekOrigin.Begin);
        var body = await new StreamReader(ctx.Response.Body).ReadToEndAsync();
        Assert.Equal("id: 7\ndata: 12345 single line\n\n", body);
    }

    [Fact]
    public async Task WriteFrame_MultiLineKeepsPerLineBytes()
    {
        var ctx = new DefaultHttpContext();
        ctx.Response.Body = new MemoryStream();
        await ServerLogEndpoints.WriteFrameAsync(ctx.Response, 8, 99, "a\nb", default);
        ctx.Response.Body.Seek(0, SeekOrigin.Begin);
        var body = await new StreamReader(ctx.Response.Body).ReadToEndAsync();
        Assert.Equal("id: 8\ndata: 99 a\ndata: 99 b\n\n", body);
    }

    [Fact]
    public async Task WriteFrame_TrailingNewlineKeepsEmptyTail()
    {
        var ctx = new DefaultHttpContext();
        ctx.Response.Body = new MemoryStream();
        await ServerLogEndpoints.WriteFrameAsync(ctx.Response, 9, 1, "a\n", default);
        ctx.Response.Body.Seek(0, SeekOrigin.Begin);
        var body = await new StreamReader(ctx.Response.Body).ReadToEndAsync();
        Assert.Equal("id: 9\ndata: 1 a\ndata: 1 \n\n", body);
    }

    [Fact]
    public void StaticIndexFastPath_IgnoresOtherFiles()
    {
        using var env = GlobalTestEnv.Enter();
        var tmp = Path.Combine(Path.GetTempPath(), $"hostap_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tmp);
        try
        {
            var engineWeb = Path.Combine(tmp, "engine", "web");
            var game = Path.Combine(tmp, "game");
            Directory.CreateDirectory(Path.Combine(engineWeb, "static", "webclient"));
            Directory.CreateDirectory(Path.Combine(engineWeb, "templates", "webclient"));
            Directory.CreateDirectory(Path.Combine(game, "web", "static", "webclient"));
            Directory.CreateDirectory(Path.Combine(game, "web", "templates", "webclient"));
            File.WriteAllText(Path.Combine(engineWeb, "static", "webclient", "index.html"), "<html>same</html>");
            File.WriteAllText(Path.Combine(game, "web", "static", "webclient", "index.html"), "<html>same</html>");
            File.WriteAllText(Path.Combine(engineWeb, "templates", "webclient", "index.html"), "<t/>");
            File.WriteAllText(Path.Combine(game, "web", "templates", "webclient", "index.html"), "<t/>");
            // Differing non-index files must not affect the static verdict.
            File.WriteAllText(Path.Combine(engineWeb, "static", "webclient", "other.js"), "a");
            File.WriteAllText(Path.Combine(game, "web", "static", "webclient", "other.js"), "b");
            var summary = WebclientSyncChecker.CheckSync(game, Path.Combine(tmp, "engine"), engineWeb);
            Assert.Null(summary);
        }
        finally { try { Directory.Delete(tmp, true); } catch { } }
    }

    [Fact]
    public void StaticIndexFastPath_ReportsDifferingIndex()
    {
        using var env = GlobalTestEnv.Enter();
        var tmp = Path.Combine(Path.GetTempPath(), $"hostap_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tmp);
        try
        {
            var engineWeb = Path.Combine(tmp, "engine", "web");
            var game = Path.Combine(tmp, "game");
            Directory.CreateDirectory(Path.Combine(engineWeb, "static", "webclient"));
            Directory.CreateDirectory(Path.Combine(engineWeb, "templates", "webclient"));
            Directory.CreateDirectory(Path.Combine(game, "web", "static", "webclient"));
            Directory.CreateDirectory(Path.Combine(game, "web", "templates", "webclient"));
            File.WriteAllText(Path.Combine(engineWeb, "static", "webclient", "index.html"), "<html>a</html>");
            File.WriteAllText(Path.Combine(game, "web", "static", "webclient", "index.html"), "<html>b</html>");
            File.WriteAllText(Path.Combine(engineWeb, "templates", "webclient", "index.html"), "<t/>");
            File.WriteAllText(Path.Combine(game, "web", "templates", "webclient", "index.html"), "<t/>");
            var summary = WebclientSyncChecker.CheckSync(game, Path.Combine(tmp, "engine"), engineWeb);
            Assert.NotNull(summary);
            Assert.Contains("index.html", summary["static"]["different"]);
            Assert.Empty(summary["static"]["extra"]);
        }
        finally { try { Directory.Delete(tmp, true); } catch { } }
    }

    [Fact]
    public void CollectFiles_PrunesExcludedDirs()
    {
        using var env = GlobalTestEnv.Enter();
        var tmp = Path.Combine(Path.GetTempPath(), $"hostap_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tmp);
        try
        {
            var engineWeb = Path.Combine(tmp, "engine", "web");
            var game = Path.Combine(tmp, "game");
            Directory.CreateDirectory(Path.Combine(engineWeb, "templates", "webclient"));
            Directory.CreateDirectory(Path.Combine(engineWeb, "static", "webclient"));
            Directory.CreateDirectory(Path.Combine(game, "web", "templates", "webclient"));
            Directory.CreateDirectory(Path.Combine(game, "web", "static", "webclient"));
            File.WriteAllText(Path.Combine(engineWeb, "templates", "webclient", "index.html"), "<t/>");
            File.WriteAllText(Path.Combine(game, "web", "templates", "webclient", "index.html"), "<t/>");
            File.WriteAllText(Path.Combine(engineWeb, "static", "webclient", "index.html"), "<html>x</html>");
            File.WriteAllText(Path.Combine(game, "web", "static", "webclient", "index.html"), "<html>x</html>");
            // Excluded-tree files must not surface as extras.
            var excludedGame = Path.Combine(game, "web", "templates", "webclient", ".git");
            Directory.CreateDirectory(excludedGame);
            File.WriteAllText(Path.Combine(excludedGame, "junk.txt"), "junk");
            var excludedEngine = Path.Combine(engineWeb, "templates", "webclient", ".git");
            Directory.CreateDirectory(excludedEngine);
            File.WriteAllText(Path.Combine(excludedEngine, "junk.txt"), "junk");
            var summary = WebclientSyncChecker.CheckSync(
                game, Path.Combine(tmp, "engine"), engineWeb, null, [".git"]);
            Assert.Null(summary);
        }
        finally { try { Directory.Delete(tmp, true); } catch { } }
    }

    [Fact]
    public void GameFolderRejectsInvalidIdentifier()
    {
        Assert.False(GameTemplateGenerator.CreateGameFolder(
            Path.Combine(Path.GetTempPath(), $"hostap_{Guid.NewGuid():N}", "9bad"),
            "9bad", overwrite: true, setupWorld: false));
    }
}
