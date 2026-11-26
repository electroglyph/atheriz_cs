using System.Text.RegularExpressions;
using Microsoft.AspNetCore.StaticFiles;

namespace Atheriz.Server.Hosting;

public static partial class StaticFileConfig
{
    // Content-hashed bundle filename (e.g. app.ab12cd34.js): compiled once,
    // matched per static-file response for the immutable cache header.
    [GeneratedRegex(@"\.[0-9a-fA-F]{8,}\.[a-z0-9]+$", RegexOptions.IgnoreCase)]
    private static partial Regex HashedBundlePattern();

    // Shared no-cache trio for the three entry-HTML shapes (byte-identical).
    private static void SetNoCache(HttpResponse response)
    {
        response.Headers.CacheControl = "no-cache, no-store, must-revalidate";
        response.Headers.Pragma = "no-cache";
    }

    public static string? Configure(WebApplication app, AtherizSettings settings)
    {
        var staticCandidate = AssetPathResolver.ResolveWwwRoot(app.Environment.ContentRootPath, AppContext.BaseDirectory);
        if (staticCandidate is not null)
        {
            AtherizLogger.LogInformation($"Serving static files from: {staticCandidate}");
            var contentTypeProvider = new FileExtensionContentTypeProvider();
            contentTypeProvider.Mappings[".wasm"] = "application/wasm";
            var physicalProvider = new Microsoft.Extensions.FileProviders.PhysicalFileProvider(Path.GetFullPath(staticCandidate));
            // Default documents for directory URLs (e.g. /static/atheriz_draw/
            // serves atheriz_draw/index.html): without this the static
            // middleware passes directory paths through and they 404 at the
            // end of the pipeline. Only index.html is a default — never
            // default.htm-style fallbacks. Existing file URLs are untouched.
            var defaultFiles = new DefaultFilesOptions
            {
                FileProvider = physicalProvider,
                RequestPath = "/static",
            };
            defaultFiles.DefaultFileNames.Clear();
            defaultFiles.DefaultFileNames.Add("index.html");
            app.UseDefaultFiles(defaultFiles);
            app.UseStaticFiles(new StaticFileOptions
            {
                FileProvider = physicalProvider,
                RequestPath = "/static",
                ContentTypeProvider = contentTypeProvider,
                OnPrepareResponse = ctx =>
                {
                    var path = ctx.Context.Request.Path.Value ?? string.Empty;
                    // Merged immutable branches: the assets-prefix and hashed-
                    // bundle arms assigned the identical value. The wasm guard
                    // on the hash arm is load-bearing, not redundant — the old
                    // chain tested wasm BEFORE the hash, so a hashed .wasm
                    // outside assets/ served 86400, not immutable. Keeping the
                    // guard preserves header bytes for that overlap exactly.
                    bool immutable = path.StartsWith("/static/assets/", StringComparison.OrdinalIgnoreCase)
                        || (!path.EndsWith(".wasm", StringComparison.OrdinalIgnoreCase) && HashedBundlePattern().IsMatch(path));
                    // Stable server-log viewer name never changes across builds
                    // (unlike its hashed chunk neighbors), so it must not
                    // cache — same always-fresh rule as the entry HTML.
                    // Checked before the assets-immutable arm below.
                    if (path.Equals("/static/assets/serverlog.js", StringComparison.OrdinalIgnoreCase))
                    {
                        ctx.Context.Response.Headers.CacheControl = "no-cache, no-store, must-revalidate";
                        ctx.Context.Response.Headers.Pragma = "no-cache";
                    }
                    else if (immutable)
                        ctx.Context.Response.Headers.CacheControl = "public, max-age=31536000, immutable";
                    else if (path.EndsWith(".wasm", StringComparison.OrdinalIgnoreCase))
                        ctx.Context.Response.Headers.CacheControl = "public, max-age=86400";
                }
            });
            var drawEntrypoint = Path.Combine(staticCandidate, "atheriz_draw", "index.html");
            if (File.Exists(drawEntrypoint)) AtherizLogger.LogInformation("AtheriZ Draw available at /atheriz_draw/");
            else AtherizLogger.LogWarning("Warning: AtheriZ Draw build not found at /atheriz_draw/");
            if (File.Exists(Path.Combine(staticCandidate, "webclient", "index.html")))
                AtherizLogger.LogInformation("Webclient available at /webclient/index.html");
            else
                AtherizLogger.LogInformation("Webclient available at /webclient/index.html (fallback template if compiled missing)");
            try
            {
                var syncSummary = WebclientSyncChecker.CheckSync(Directory.GetCurrentDirectory(), app.Environment.ContentRootPath, null);
                if (syncSummary is not null)
                    AtherizLogger.LogWarning(WebclientSyncChecker.FormatWarning(syncSummary, Directory.GetCurrentDirectory(), app.Environment.ContentRootPath, null, null));
            }
            catch (Exception ex) { AtherizLogger.LogError($"Webclient sync check failed: {ex.Message}"); }
        }
        else
        {
            AtherizLogger.LogWarning($"Warning: Static directory not found: {Path.Combine(app.Environment.ContentRootPath, "wwwroot")}");
        }

        // Landing page is a template, never a static file: the Python
        // original serves web/templates/index.html via Jinja here, with
        // the game folder's web/templates overriding the shipped one.
        // (A stale Draw build once sat at wwwroot/index.html and this
        // branch served it at / — `deploy game` never writes a root
        // index.html, and the staged static dir has none either.)
        var startupTemplateCandidate = AssetPathResolver.ResolveTemplates(app.Environment.ContentRootPath, AppContext.BaseDirectory);

        app.MapGet("/", (HttpContext ctx) =>
        {
            SetNoCache(ctx.Response);
            // Template dir is resolved once at startup: per-request probing
            // costs several Directory.Exists calls on every landing hit.
            // A null startup result is retried per request so a later deploy
            // that creates the dir is still picked up; a found dir is reused
            // (deletion still falls back below via File.Exists).
            var templateCandidate = startupTemplateCandidate
                ?? AssetPathResolver.ResolveTemplates(app.Environment.ContentRootPath, AppContext.BaseDirectory);
            var idx = templateCandidate is not null ? Path.Combine(templateCandidate, "index.html") : null;
            if (idx is not null && File.Exists(idx)) return Results.File(idx, contentType: "text/html");
            return Results.Content($"<h1>{settings.ServerName}</h1><p><a href=\"/webclient/index.html\">Play</a></p>", "text/html");
        });
        app.MapGet("/webclient/index.html", (HttpContext ctx) =>
        {
            SetNoCache(ctx.Response);
            var compiled = staticCandidate is not null ? Path.Combine(staticCandidate, "webclient", "index.html") : null;
            if (compiled is not null && File.Exists(compiled)) return Results.File(compiled, contentType: "text/html");
            return Results.NotFound("Webclient not built — run webclient build and deploy.");
        });
        // Single registration: the bare pattern also matches the
        // trailing-slash spelling, and registering both throws
        // AmbiguousMatchException (HTTP 500) for either spelling.
        app.MapGet("/webclient", () => Results.Redirect("/webclient/index.html"));
        IResult ServeDraw(HttpContext ctx)
        {
            // Entry HTML is never cached (hashed bundles underneath are immutable).
            SetNoCache(ctx.Response);
            if (staticCandidate is not null)
            {
                var compiledDraw = Path.Combine(staticCandidate, "atheriz_draw", "index.html");
                if (File.Exists(compiledDraw)) return Results.File(compiledDraw, contentType: "text/html");
            }
            return Results.Content("AtheriZ Draw not built — run `npm run build` in webclient/ and deploy.", "text/html", statusCode: 404);
        }
        // Single registrations (same ambiguity rule as /webclient above):
        // the bare pattern covers both slash spellings, while the
        // index.html spelling needs its own pattern (extra path segment).
        app.MapGet("/atheriz_draw", ServeDraw);
        app.MapGet("/atheriz_draw/index.html", ServeDraw);
        app.MapGet("/health", () => Results.Json(new { status = "ok", server = settings.ServerName }));
        // Readiness probe: /health stays unconditional liveness (webclient relies on it);
        // /ready reports whether DoStartup ran to completion.
        app.MapGet("/ready", () => ServerLifecycle.StartupSucceeded
            ? Results.Json(new { status = "ok", server = settings.ServerName })
            : Results.Json(new { status = "starting", server = settings.ServerName }, statusCode: 503));
        // Public server-channel log for the landing page (opt-out via
        // ServerLogPublic — on by default).
        // Snapshot and stream carry identical FormatMessage bytes.
        app.MapGet("/server-log", (HttpContext ctx) =>
        {
            if (!settings.ServerLogPublic) return Results.NotFound();
            if (Atheriz.Core.Globals.GlobalServices.GetServerChannel() is not Atheriz.Core.Objects.Channel channel)
                return Results.NotFound("No server channel.");
            ctx.Response.Headers["X-Last-Seq"] = ServerLogEndpoints.SnapshotLastSeq(channel).ToString();
            return Results.Text(ServerLogEndpoints.SnapshotBody(channel), "text/plain");
        });
        app.MapGet("/server-log/stream", async (HttpContext ctx) =>
        {
            if (!settings.ServerLogPublic) { ctx.Response.StatusCode = 404; return; }
            if (Atheriz.Core.Globals.GlobalServices.GetServerChannel() is not Atheriz.Core.Objects.Channel channel)
            { ctx.Response.StatusCode = 404; return; }
            await ServerLogEndpoints.StreamAsync(ctx, channel, ctx.RequestAborted);
        });
        return staticCandidate;
    }
}
