using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.HttpOverrides;
using DeveUpdater.Core;
using DeveUpdater.Core.Index;
using DeveUpdater.Core.Publishing;
using DeveUpdater.Core.Uploading;
using DeveUpdater.Server;
using System.IO.Compression;

var builder = WebApplication.CreateBuilder(args);
var options = ServerOptions.FromConfiguration(builder.Configuration);
var runWatcher = !string.Equals(builder.Configuration["RUN_WATCHER"], "false", StringComparison.OrdinalIgnoreCase);
Directory.CreateDirectory(options.DataDirectory);
var signer = BuildSigner.LoadOrCreate(builder.Configuration["SIGNING_KEY_FILE"] is { Length: > 0 } keyFile ? keyFile : Path.Combine(options.DataDirectory, "server", "signing-key.pem"));
var catalog = new AppCatalog(options.DataDirectory, options.Settle, options.BlockSize, signer);

builder.Services.AddSingleton(options);
builder.Services.AddSingleton(signer);
builder.Services.AddSingleton(catalog);
builder.Services.AddSingleton(new SessionTracker(catalog.AppsDirectory));
var uploads = new UploadReceiver(catalog, signer);
builder.Services.AddSingleton(uploads);
var compressionJudge = new BlockCompression.Judge(options.BlockSize, CompressionLevel.Fastest);
var compressions = new SemaphoreSlim(Math.Max(2, Environment.ProcessorCount));
builder.Services.AddSingleton<DownloaderBuilder>();
builder.Services.AddSingleton<UploaderFiles>();
builder.Services.AddSingleton<StorageMeter>();
builder.Services.AddSingleton<DampfGate>();
builder.Services.AddSingleton<PublishService>();
if (runWatcher)
{
    builder.Services.AddHostedService(s => s.GetRequiredService<PublishService>());
    builder.Services.AddHostedService<DownloaderPrebuilder>();
}

builder.Services.ConfigureHttpJsonOptions(o =>
{
    o.SerializerOptions.TypeInfoResolverChain.Insert(0, DeveUpdaterJson.Default);
    o.SerializerOptions.TypeInfoResolverChain.Insert(1, ServerJson.Default);
});

var app = builder.Build();
foreach (string moved in catalog.Migrated)
{
    app.Logger.LogInformation("Moved to the folder layout of 1.0.19: {Moved}", moved);
}

// Behind a reverse proxy: first note where the request came from, with the proxy's headers as they arrived (for the
// session log), then let the proxy's headers set the scheme and host (for the address built into downloaders when
// PUBLIC_BASE_URL is not set) and the client address.
app.Use(async (context, next) =>
{
    context.Items[ClientAddresses.ItemKey] = ClientAddresses.From(context);
    await next();
});
var forwarded = new ForwardedHeadersOptions { ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto | ForwardedHeaders.XForwardedHost, ForwardLimit = null };
forwarded.KnownIPNetworks.Clear();
forwarded.KnownProxies.Clear();
app.UseForwardedHeaders(forwarded);
string dashboardHtml = Encoding.UTF8.GetString(Icons.ReadResource("Dashboard.index.html"));
string visitorJs = Encoding.UTF8.GetString(Icons.ReadResource("Dashboard.visitor.js"));

// Reads a small request body from anyone: at most max bytes (null when there is more).
static async Task<byte[]?> ReadSmallBodyAsync(HttpContext context, int max)
{
    var body = new byte[max + 1];
    int length = 0;
    for (int n; length < body.Length && (n = await context.Request.Body.ReadAsync(body.AsMemory(length), context.RequestAborted)) > 0;)
    {
        length += n;
    }

    return length > max ? null : body[..length];
}

// The dashboard is protected when ADMIN_PASSWORD is set; uploads need it (without it they are switched off);
// everything players need stays public.
app.Use(async (context, next) =>
{
    var path = context.Request.Path;
    bool admin = path.StartsWithSegments("/api/admin");
    if (admin && options.AdminPassword == null)
    {
        context.Response.StatusCode = StatusCodes.Status403Forbidden;
        await context.Response.WriteAsync("Uploads are switched off on this server: set ADMIN_PASSWORD to allow them.");
        return;
    }

    // Without a password the dashboard can be looked at, but nothing can be changed through it.
    bool dashboard = path == "/" || path.StartsWithSegments("/api/dashboard");
    if (dashboard && options.AdminPassword == null && !HttpMethods.IsGet(context.Request.Method) && !HttpMethods.IsHead(context.Request.Method))
    {
        context.Response.StatusCode = StatusCodes.Status403Forbidden;
        await context.Response.WriteAsync("Changes are switched off on this server: set ADMIN_PASSWORD to allow them.");
        return;
    }

    if ((admin || dashboard) && options.AdminPassword is { } password && !Dashboard.IsAuthorized(context, password))
    {
        context.Response.StatusCode = StatusCodes.Status401Unauthorized;
        context.Response.Headers.WWWAuthenticate = "Basic realm=\"DeveUpdater\", charset=\"UTF-8\"";
        return;
    }

    await next();
});

var api = app.MapGroup("/api");
api.MapGet("/key", () => Results.Text(Convert.ToBase64String(signer.PublicKey)));
// The list of every game: for whoever may see the dashboard (the admin password, when there is one) and for Dampf
// (signed in). The routes per game stay public: a game's own link is enough to get it.
api.MapGet("/apps", (HttpContext context, DampfGate dampf) =>
{
    if (options.AdminPassword is { } password && !Dashboard.IsAuthorized(context, password) && !dampf.IsSignedIn(context))
    {
        context.Response.Headers.WWWAuthenticate = "Basic realm=\"DeveUpdater\", charset=\"UTF-8\"";
        return Results.Text("The list of games needs the admin password, or Dampf's sign-in.", statusCode: StatusCodes.Status401Unauthorized);
    }

    return Results.Json(catalog.Games.Select(g => Dashboard.Info(g.Choose(null) ?? g.Main)).ToList(), DeveUpdaterJson.Default.ListAppInfo);
});

// Dampf (every game in one program): sign in once with the Dampf password, then the ticket gets the list of games.
api.MapPost("/dampf/sign-in", async (HttpContext context, DampfGate dampf) =>
{
    if (await ReadSmallBodyAsync(context, 4 << 10) is not { } body)
    {
        return Results.StatusCode(StatusCodes.Status413PayloadTooLarge);
    }

    DampfSignIn? request;
    try
    {
        request = JsonSerializer.Deserialize(body, DeveUpdaterJson.Default.DampfSignIn);
    }
    catch (JsonException)
    {
        request = null;
    }

    if (request?.Password is not { } password)
    {
        return Results.BadRequest("Not a sign-in.");
    }

    var (outcome, ticket) = await dampf.SignInAsync(password, ClientAddresses.Of(context).Player ?? "unknown", context.RequestAborted);
    return outcome switch
    {
        DampfGate.Outcome.Signed => Results.Json(new DampfTicket { Ticket = ticket! }, DeveUpdaterJson.Default.DampfTicket),
        DampfGate.Outcome.NoPassword => Results.Text("This server has no Dampf password yet; its owner sets DAMPF_PASSWORD.", statusCode: StatusCodes.Status503ServiceUnavailable),
        DampfGate.Outcome.TooMany => Results.Text("Too many wrong passwords from your address. Wait a minute and try again.", statusCode: StatusCodes.Status429TooManyRequests),
        _ => Results.Text("That is not the password.", statusCode: StatusCodes.Status401Unauthorized),
    };
});
api.MapGet("/dampf/games", (string? platform, HttpContext context, DampfGate dampf) =>
{
    if (!dampf.IsSignedIn(context))
    {
        context.Response.Headers.WWWAuthenticate = "Bearer realm=\"Dampf\"";
        return Results.Text(dampf.Enabled ? "Sign in to Dampf first: the password has changed or was never given." : "This server has no Dampf password yet; its owner sets DAMPF_PASSWORD.", statusCode: StatusCodes.Status401Unauthorized);
    }

    var games = catalog.Games.Select(g => Dashboard.InfoFor(catalog, g.Name, platform)).OfType<AppInfo>()
        .OrderBy(g => g.DisplayName, StringComparer.OrdinalIgnoreCase).ThenBy(g => g.Name, StringComparer.Ordinal).ToList();
    return Results.Json(games, DeveUpdaterJson.Default.ListAppInfo);
});
// ?platform=win-arm64: the build for that system (see Platforms.TryChoose); without it (an old downloader) the Windows
// x64 build. "empty" with the systems there are builds for when there is none for it.
api.MapGet("/apps/{name}", (string name, string? platform)
    => Dashboard.InfoFor(catalog, name, platform) is { } info ? Results.Json(info, DeveUpdaterJson.Default.AppInfo) : Results.NotFound());

// A build's index, signature and files. The URL names the build; once another build is live it answers 410 Gone, so
// a downloader that is half-way starts over (and keeps what it downloaded). Being immutable, they can be cached forever.
IResult? Build(string name, string fingerprint, HttpContext context, out PublishedBuild? build)
{
    build = null;
    if (catalog.FindGame(Platforms.SplitSlotKey(name).Game) is not { } game)
    {
        return Results.NotFound();
    }

    build = game.FindBuild(fingerprint)?.Build;
    if (build == null)
    {
        return Results.Text("This build is no longer the current one.", statusCode: StatusCodes.Status410Gone);
    }

    context.Response.Headers.CacheControl = "public, max-age=31536000, immutable";
    return null;
}

api.MapGet("/apps/{name}/builds/{fingerprint}/index", (string name, string fingerprint, HttpContext context)
    => Build(name, fingerprint, context, out var b) ?? Results.Bytes(b!.IndexBytes, "application/octet-stream"));
api.MapGet("/apps/{name}/builds/{fingerprint}/index.sig", (string name, string fingerprint, HttpContext context)
    => Build(name, fingerprint, context, out var b) ?? Results.Bytes(b!.Signature, "application/octet-stream"));
api.MapGet("/apps/{name}/builds/{fingerprint}/files/{**path}", (string name, string fingerprint, string path, string? compress, HttpContext context, SessionTracker sessions) =>
{
    if (Build(name, fingerprint, context, out var build) is { } problem)
    {
        return problem;
    }

    if (build!.Index.Find(path) is not { } file)
    {
        return Results.NotFound();
    }

    context.Response.OnCompleted(() =>
    {
        sessions.AddServed(name, context.Response.ContentLength ?? 0);
        return Task.CompletedTask;
    });
    string full = BuildPaths.Combine(build.FilesDirectory, path);

    // "?compress=br": a file that shrinks noticeably (an .exe, DLLs; not Unreal's already compressed paks) is sent
    // Brotli-compressed, as a plain 200 with the range in a header, so that no proxy or cache mixes it up with the
    // raw bytes. Anything else gets the normal Range answer.
    if (compress == BlockCompression.Brotli && context.Request.GetTypedHeaders().Range is { Ranges.Count: 1 } range
        && range.Ranges.First() is { From: { } from } r && from < file.Size && compressionJudge.IsWorthIt(full))
    {
        long to = Math.Min(r.To ?? file.Size - 1, file.Size - 1);

        // At most what a downloader asks for at once (16 MiB), and a few at a time: when all are busy, the range is
        // simply sent as it is. Anyone can ask, so this must not be a way to fill the server's memory.
        if (to - from < 16L << 20 && compressions.Wait(0))
        {
            try
            {
                var raw = new byte[to - from + 1];
                using (var handle = File.OpenHandle(full, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                {
                    for (int read = 0, n; read < raw.Length; read += n)
                    {
                        n = RandomAccess.Read(handle, raw.AsSpan(read), from + read);
                        if (n == 0)
                        {
                            throw new IOException($"{path} is shorter than its build says.");
                        }
                    }
                }

                byte[] packed = BlockCompression.Compress(raw, CompressionLevel.Fastest);
                if (packed.Length < raw.Length)
                {
                    context.Response.Headers["X-DeveUpdater-Compressed"] = BlockCompression.Brotli;
                    context.Response.Headers["X-DeveUpdater-Range"] = $"bytes {from}-{to}/{file.Size}";
                    context.Response.Headers.CacheControl = "private, max-age=31536000"; // depends on the Range header: no shared caches
                    context.Response.Headers.Vary = "Range";
                    return Results.Bytes(packed, "application/octet-stream");
                }
            }
            finally
            {
                compressions.Release();
            }
        }
    }

    return Results.File(full, "application/octet-stream", enableRangeProcessing: true);
});

api.MapPost("/apps/{name}/sessions/{id}", async (string name, string id, HttpContext context, SessionTracker sessions) =>
{
    if (catalog.FindGame(name) == null)
    {
        return Results.NotFound();
    }

    if (id.Length is 0 or > 64 || !id.All(char.IsAsciiLetterOrDigit))
    {
        return Results.BadRequest("The session id must be 1–64 letters and digits.");
    }

    // A report is a few hundred bytes and comes from anyone: read at most 64 KB of it.
    if (await ReadSmallBodyAsync(context, 64 << 10) is not { } body)
    {
        return Results.StatusCode(StatusCodes.Status413PayloadTooLarge);
    }

    SessionReport? report;
    try
    {
        report = JsonSerializer.Deserialize(body, DeveUpdaterJson.Default.SessionReport);
    }
    catch (JsonException)
    {
        report = null;
    }

    if (report == null)
    {
        return Results.BadRequest("Not a session report.");
    }

    sessions.Report(name, id, report, ClientAddresses.Of(context));
    return Results.NoContent();
});

// What a downloader is built for: a game's, or Dampf (every game in one program, under the reserved name "dampf").
DownloaderTarget? TargetOf(string name, DownloaderBuilder downloaders)
    => name == Dampf.Name ? DownloaderBuilder.Dampf : catalog.FindGame(name) is { } g ? downloaders.TargetFor(g) : null;

// The game's downloaders (or Dampf's) and how far each is (for the download page, which shows one that is being built).
api.MapGet("/apps/{name}/downloaders", (string name, DownloaderBuilder downloaders) => TargetOf(name, downloaders) is { } t
    ? Results.Json(t.Rids.Select(r => new PublicDownloader(r, Dashboard.RidLabel(r), DownloaderBuilder.PublicState(downloaders.Status(t.Name, r)), downloaders.Progress(t.Name, r))).ToList(), ServerJson.Default.ListPublicDownloader)
    : Results.NotFound());

// Downloaders: the info (for self-update) only answers when the downloader is built; the download waits for the build.
api.MapGet("/apps/{name}/downloader/{rid}/info", async (string name, string rid, HttpContext context, DownloaderBuilder downloaders) =>
{
    if (TargetOf(name, downloaders) is not { } target || !downloaders.Available || !target.Rids.Contains(rid))
    {
        return Results.NotFound();
    }

    var job = downloaders.GetAsync(target, rid, Dashboard.ServerUrl(context, options), CancellationToken.None);
    await Task.WhenAny(job, Task.Delay(TimeSpan.FromSeconds(1)));
    return job.IsCompletedSuccessfully
        ? Results.Json(downloaders.Describe(target.Name, rid, job.Result), DeveUpdaterJson.Default.DownloaderInfo)
        : Results.Text("The downloader is being built; ask again in a few minutes.", statusCode: StatusCodes.Status503ServiceUnavailable);
});

app.MapGet("/download/{name}/{rid}", async (string name, string rid, HttpContext context, DownloaderBuilder downloaders) =>
{
    if (TargetOf(name, downloaders) is not { } a)
    {
        return Results.NotFound();
    }

    if (!downloaders.Available)
    {
        return Results.Text("This server cannot build downloaders (it has no DOWNLOADER_PROJECT).", statusCode: StatusCodes.Status503ServiceUnavailable);
    }

    try
    {
        var built = await downloaders.GetAsync(a, rid, Dashboard.ServerUrl(context, options), context.RequestAborted);
        return Results.File(built.Path, "application/octet-stream", built.FileName);
    }
    catch (ArgumentException e)
    {
        return Results.NotFound(e.Message);
    }
    catch (InvalidOperationException e)
    {
        return Results.Text(e.Message, statusCode: StatusCodes.Status500InternalServerError);
    }
});

app.MapGet("/get/{name}", (string name, DownloaderBuilder downloaders)
    => catalog.FindGame(name) is { } a ? Results.Content(Dashboard.GetPage(a, downloaders.RidsFor(a)), "text/html; charset=utf-8") : Results.NotFound());

// Dampf's page: the link to give players for every game at once. Its links are relative to /dampf.
app.MapGet("/dampf", (HttpContext context, DownloaderBuilder downloaders)
    => context.Request.Path.Value!.EndsWith('/')
        ? Results.Redirect("../dampf")
        : Results.Content(Dashboard.DampfPage(downloaders, options), "text/html; charset=utf-8"));
// Dampf's nameplate font (Alfa Slab One, SIL Open Font License), for its page.
var dampfFont = Icons.ReadResource("Dampf.slab.ttf");
app.MapGet("/dampf/slab.ttf", (HttpContext context) =>
{
    context.Response.Headers.CacheControl = "public, max-age=86400";
    return Results.Bytes(dampfFont, "font/ttf");
});
app.MapGet("/icon/{name}", (string name) =>
{
    if (name == Dampf.Name)
    {
        return Results.Bytes(Icons.DampfPng, "image/png");
    }

    if (catalog.FindGame(name) is not { } a)
    {
        return Results.NotFound();
    }

    var (ico, _) = Icons.For(a);
    return Icons.LargestPng(ico) is { } png ? Results.Bytes(png, "image/png") : Results.Bytes(ico, "image/x-icon");
});

// The command line tool (for uploading builds): a page on how to use it, and the program per system. Public, like the
// downloaders, so the link can go to whoever uploads builds: without the password it does nothing on this server.
app.MapGet("/uploader", (HttpContext context, UploaderFiles uploaders)
    => context.Request.Path.Value!.EndsWith('/') // its links are relative to /uploader
        ? Results.Redirect("../uploader")
        : Results.Content(Dashboard.UploaderPage(uploaders, catalog, options, context), "text/html; charset=utf-8"));
app.MapGet("/uploader/{rid}", (string rid, UploaderFiles uploaders) =>
{
    if (uploaders.Find(rid) is { } file)
    {
        return Results.File(file.Path, "application/octet-stream", file.FileName);
    }

    var all = uploaders.All;
    return Results.Text(
        all.Count == 0
            ? $"This server has no uploader files (they come with its Docker image). Get deveupdater from {UploaderFiles.ReleasesUrl}"
            : $"There is no uploader for {rid}; this server has it for {string.Join(", ", all.Select(u => u.Rid))}.",
        statusCode: StatusCodes.Status404NotFound);
});

// Uploads (password required; see UploadReceiver).
var admin = app.MapGroup("/api/admin");
admin.MapGet("/info", () => Results.Json(new ServerInfo { Version = DownloaderBuilder.Version, BlockSize = options.BlockSize }, DeveUpdaterJson.Default.ServerInfo));
admin.MapPost("/apps/{name}/uploads", async (string name, HttpContext context) =>
{
    if (context.Features.Get<Microsoft.AspNetCore.Http.Features.IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } limit)
    {
        limit.MaxRequestBodySize = 1L << 30; // the file list of a very large build is tens of MB
    }

    using var body = new MemoryStream();
    await context.Request.Body.CopyToAsync(body, context.RequestAborted);
    try
    {
        var session = await Task.Run(() => uploads.Start(name, body.ToArray()));
        return Results.Json(session.Status(), DeveUpdaterJson.Default.UploadStatus);
    }
    catch (Exception e) when (e is InvalidDataException or ArgumentException)
    {
        return Results.BadRequest(e.Message);
    }
    catch (InvalidOperationException e)
    {
        return Results.Conflict(e.Message);
    }
});
// The app's ignore list (the same for all its builds; {name} may be "{app}@{system}").
admin.MapGet("/apps/{name}/ignore", (string name)
    => Results.Text(catalog.FindGame(Platforms.SplitSlotKey(name).Game)?.Main.Store.Ignore.Text ?? string.Empty, "text/plain; charset=utf-8"));
admin.MapPost("/apps/{name}/uploads/preview", async (string name, HttpContext context) =>
{
    if (context.Features.Get<Microsoft.AspNetCore.Http.Features.IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } limit)
    {
        limit.MaxRequestBodySize = 1L << 30;
    }

    using var body = new MemoryStream();
    await context.Request.Body.CopyToAsync(body, context.RequestAborted);
    try
    {
        return Results.Json(await Task.Run(() => uploads.Preview(name, body.ToArray())), DeveUpdaterJson.Default.UploadPreview);
    }
    catch (Exception e) when (e is InvalidDataException or ArgumentException)
    {
        return Results.BadRequest(e.Message);
    }
});
admin.MapGet("/apps/{name}/uploads/{id}", (string name, string id)
    => uploads.Find(name, id) is { } s ? Results.Json(s.Status(), DeveUpdaterJson.Default.UploadStatus) : Results.NotFound());
admin.MapPut("/apps/{name}/uploads/{id}/files/{file:int}/blocks/{first:int}", async (string name, string id, int file, int first, HttpContext context) =>
{
    if (uploads.Find(name, id) is not { } session)
    {
        return Results.NotFound();
    }

    try
    {
        var body = context.Request.Headers.ContentEncoding.ToString() == BlockCompression.Brotli ? BlockCompression.Decompress(context.Request.Body) : context.Request.Body;
        await using (body)
        {
            await uploads.ReceiveAsync(session, file, first, body, context.RequestAborted);
        }

        return Results.NoContent();
    }
    catch (InvalidDataException e)
    {
        return Results.BadRequest(e.Message);
    }
    catch (InvalidOperationException e)
    {
        return Results.Conflict(e.Message);
    }
});
admin.MapPost("/apps/{name}/uploads/{id}/finish", (string name, string id)
    => uploads.Find(name, id) is { } s ? Results.Json(uploads.Finish(s), DeveUpdaterJson.Default.UploadStatus) : Results.NotFound());
admin.MapDelete("/apps/{name}/uploads/{id}", (string name, string id) =>
{
    if (uploads.Find(name, id) is not { } s)
    {
        return Results.NotFound();
    }

    try
    {
        uploads.Cancel(s);
        return Results.NoContent();
    }
    catch (InvalidOperationException e)
    {
        return Results.Conflict(e.Message);
    }
});

// The dashboard.
app.MapGet("/", () => Results.Content(dashboardHtml, "text/html; charset=utf-8"));
app.MapGet("/favicon.ico", () => Results.Bytes(Icons.Default, "image/x-icon"));
// Which download suits the visitor's PC (for the dashboard and the player page, so public).
app.MapGet("/visitor.js", () => Results.Content(visitorJs, "text/javascript; charset=utf-8"));
app.MapGet("/api/dashboard", (SessionTracker sessions, DownloaderBuilder downloaders, UploaderFiles uploaders, StorageMeter storage)
    => Results.Json(Dashboard.Build(catalog, sessions, downloaders, uploaders, storage, options), ServerJson.Default.DashboardModel));
// The ignore list (.dupignore), edited in the dashboard; saving applies it to the current build right away.
app.MapGet("/api/dashboard/{name}/ignore", (string name)
    => catalog.FindGame(name) is { } a ? Results.Text(a.Main.Store.Ignore.Text, "text/plain; charset=utf-8") : Results.NotFound());
app.MapPut("/api/dashboard/{name}/ignore", async (string name, HttpContext context) =>
{
    if (catalog.FindGame(name) is not { } a)
    {
        return Results.NotFound();
    }

    using var reader = new StreamReader(context.Request.Body, Encoding.UTF8);
    string text = await reader.ReadToEndAsync(context.RequestAborted);
    if (text.Length > 64 * 1024)
    {
        return Results.BadRequest("The ignore list is longer than 64 KB.");
    }

    a.Main.Store.SaveIgnore(text);
    int leftOut = await Task.Run(() => a.Slots.Sum(slot => Math.Max(0, catalog.ApplySettingsNow(slot))));
    string message = leftOut > 0
        ? $"Saved. {leftOut:N0} files of the current build are ignored now and left out of it (players keep their copies)."
        : "Saved. It applies to the next build; nothing in the current build matches it.";
    return Results.Text(message, "text/plain; charset=utf-8");
});
app.MapGet("/api/dashboard/{name}/sessions.csv", (string name, SessionTracker sessions) => Results.Text(Dashboard.Csv(sessions.Recent(name, 500)), "text/csv"));

app.Run();

/// <summary>The server's entry point (public for the integration tests).</summary>
public partial class Program;

namespace DeveUpdater.Server
{
    /// <summary>
    /// The dashboard's view of the server: one row per app, and the uploader to download. <see cref="DampfPasswordSet"/>
    /// says whether Dampf (every game in one program) can sign in; <see cref="Problems"/> are the server's problems that
    /// belong to no game.
    /// </summary>
    public sealed record DashboardModel(
        string Version,
        string DataDirectory,
        double SettleSeconds,
        bool DownloadersAvailable,
        IReadOnlyList<DashboardApp> Apps,
        bool UploadsEnabled,
        IReadOnlyList<DashboardUploader> Uploaders,
        DashboardStorage? Storage = null,
        bool DampfPasswordSet = false,
        IReadOnlyList<string>? Problems = null);

    public sealed record DashboardApp(
        string Name,
        string DisplayName,
        string Activity,
        string? ActivityText,
        string? Problem,
        double? PublishProgress,
        string? Fingerprint,
        DateTimeOffset? PublishedAt,
        long TotalSize,
        int FileCount,
        string? Launch,
        string IconSource,
        long ServedToday,
        int IgnoreRules,
        IReadOnlyList<SessionEntry> Live,
        IReadOnlyList<SessionEntry> Recent,
        IReadOnlyList<DashboardDownloader> Downloaders,
        IReadOnlyList<DashboardBuild> Builds,
        DashboardStorage? Storage = null);

    /// <summary>
    /// The disk space of builds: <see cref="BuildBytes"/> as separate copies, <see cref="StoredBytes"/> on disk (data
    /// that builds share is stored once), <see cref="SavedBytes"/> the difference. Measured is false where the operating
    /// system cannot tell (then nothing counts as shared).
    /// </summary>
    public sealed record DashboardStorage(long BuildBytes, long StoredBytes, long SavedBytes, bool Measured)
    {
        public static DashboardStorage Of(StorageUse use) => new(use.BuildBytes, use.StoredBytes, use.SavedBytes, use.Measured);

        public static DashboardStorage? Sum(IEnumerable<DashboardStorage?> all)
        {
            var known = all.OfType<DashboardStorage>().ToList();
            return known.Count == 0 ? null : new(known.Sum(s => s.BuildBytes), known.Sum(s => s.StoredBytes), known.Sum(s => s.SavedBytes), known.All(s => s.Measured));
        }
    }

    /// <summary>One of an app's builds: its default build (Platform null) or one system's.</summary>
    public sealed record DashboardBuild(
        string? Platform,
        string Label,
        string Activity,
        string? ActivityText,
        double? Progress,
        string? Fingerprint,
        DateTimeOffset? PublishedAt,
        long TotalSize,
        int FileCount,
        string? Launch,
        string? Problem,
        long SharedBytes = 0);

    public sealed record DashboardDownloader(string Rid, string Label, string Url, string Status, double? Progress = null);

    /// <summary>A downloader as the public download page sees it (see <see cref="DownloaderBuilder.PublicState"/>).</summary>
    public sealed record PublicDownloader(string Rid, string Label, string State, double? Progress);

    public sealed record DashboardUploader(string Rid, string Label, string Url, string FileName, long Size);

    [JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonSerializable(typeof(DashboardModel))]
    [JsonSerializable(typeof(SessionEntry))]
    [JsonSerializable(typeof(ClientAddresses))]
    [JsonSerializable(typeof(BuiltDownloader))]
    [JsonSerializable(typeof(List<DashboardUploader>))]
    [JsonSerializable(typeof(List<PublicDownloader>))]
    public sealed partial class ServerJson : JsonSerializerContext;

    /// <summary>Builds the dashboard data, the player download page and the CSV export.</summary>
    public static class Dashboard
    {
        /// <summary>
        /// What <c>api/apps/{name}?platform=…</c> answers: the build for that system (on Windows on ARM otherwise the
        /// x64 one; see <see cref="Platforms.TryChoose"/>), or "empty" with the reason and the systems there are builds
        /// for (<see cref="AppInfo.Systems"/>), so that the downloader can offer one of those. "{app}@{system}" names one
        /// build exactly. Null when the app does not exist.
        /// </summary>
        public static AppInfo? InfoFor(AppCatalog catalog, string name, string? platform)
        {
            if (name.Contains('@'))
            {
                return catalog.Find(name) is { } exact ? Info(exact) with { Systems = catalog.FindGame(exact.Game)?.Systems } : null;
            }

            if (catalog.FindGame(name) is not { } game)
            {
                return null;
            }

            string? wanted = Platforms.TryParse(platform, out var parsed) ? parsed : null;
            var chosen = game.Choose(wanted);
            var info = (chosen != null ? Info(chosen) : Info(game.Main)) with { Systems = game.Systems };
            if (chosen == null)
            {
                info = info with
                {
                    Status = "empty",
                    Fingerprint = null,
                    TotalSize = 0,
                    FileCount = 0,
                    PublishedAt = null,
                    Platform = wanted,
                    Activity = game.Published.Count == 0
                        ? info.Activity
                        : $"There is no {Platforms.Label(wanted)} build of {game.DisplayName} yet (there is one for {string.Join(", ", game.Published.Select(s => Platforms.Label(s.Platform)))}).",
                };
            }

            // The system's own build is on its way (its first upload): wait for it rather than install another.
            if (wanted != null && chosen?.Platform != wanted && game.Slots.FirstOrDefault(s => s.Platform == wanted) is { Upload.State: UploadState.Receiving or UploadState.Finishing } coming)
            {
                info = info with { NewBuildComing = true, NewBuildProgress = Info(coming).NewBuildProgress };
            }

            return info;
        }

        public static AppInfo Info(AppState a)
        {
            var current = a.Store.Current;
            return new AppInfo
            {
                Name = a.Game,
                DisplayName = a.DisplayName,
                Status = current != null ? "ready" : "empty",
                Fingerprint = current?.Fingerprint,
                Platform = a.Platform,
                TotalSize = current?.Index.TotalSize ?? 0,
                FileCount = current?.Index.Files.Count ?? 0,
                PublishedAt = current?.Record.PublishedAt,
                Activity = a.ActivityText,
                Ignore = a.Store.Ignore is { Count: > 0 } ignore ? ignore.Text : null,
                NewBuildComing = a.Upload is { State: UploadState.Receiving or UploadState.Finishing },
                NewBuildProgress = a.Upload is { State: UploadState.Receiving or UploadState.Finishing } && a.PublishTotal > 0 ? Math.Clamp((double)a.PublishDone / a.PublishTotal, 0, 1) : null,
            };
        }

        /// <summary>The address players reach the server at: PUBLIC_BASE_URL, or the address of this request.</summary>
        public static Uri ServerUrl(HttpContext context, ServerOptions options)
            => options.PublicBaseUrl ?? new Uri($"{context.Request.Scheme}://{context.Request.Host}{context.Request.PathBase}/");

        public static string RidLabel(string rid) => Platforms.Label(rid);

        private static double? Progress(AppState a)
            => a.Activity is AppActivity.Publishing or AppActivity.Uploading && a.PublishTotal > 0 ? Math.Clamp((double)a.PublishDone / a.PublishTotal, 0, 1) : null;

        /// <summary>
        /// One card per app. With builds for several systems, the top line shows the one that is busy (named), and
        /// <see cref="DashboardApp.Builds"/> lists them all.
        /// </summary>
        private static DashboardApp Card(GameView game, SessionTracker sessions, DownloaderBuilder downloaders, StorageMeter storage)
        {
            var disk = storage.For(game);
            var shown = game.Slots.Where(s => s.Store.Current != null || s.Activity != AppActivity.Idle).ToList();
            if (shown.Count == 0)
            {
                shown.Add(game.Main);
            }

            string Named(AppState s, string text) => $"{Platforms.Label(s.Platform)}: {text}";
            var display = shown.FirstOrDefault(s => s.Store.Current != null) ?? shown[0];
            var busy = shown.FirstOrDefault(s => s.Activity != AppActivity.Idle) ?? display;
            var problem = shown.FirstOrDefault(s => s.Problem != null);
            var current = display.Store.Current;
            return new DashboardApp(
                game.Name,
                game.DisplayName,
                busy.Activity.ToString(),
                busy.ActivityText is { } text ? Named(busy, text) : null,
                problem?.Problem is { } p ? Named(problem, p) : game.Problem,
                Progress(busy),
                current?.Fingerprint,
                current?.Record.PublishedAt,
                current?.Index.TotalSize ?? 0,
                current?.Index.Files.Count ?? 0,
                current?.Index.Launch,
                Icons.For(game).Source,
                sessions.ServedToday(game.Name),
                game.Main.Store.Ignore.Count,
                sessions.Active(game.Name),
                sessions.Recent(game.Name, 25),
                downloaders.RidsFor(game).Select(r => new DashboardDownloader(r, RidLabel(r), $"download/{game.Name}/{r}", downloaders.Status(game.Name, r), downloaders.Progress(game.Name, r))).ToList(),
                shown.Select(s => new DashboardBuild(
                    s.Platform,
                    Platforms.Label(s.Platform),
                    s.Activity.ToString(),
                    s.ActivityText,
                    Progress(s),
                    s.Store.Current?.Fingerprint,
                    s.Store.Current?.Record.PublishedAt,
                    s.Store.Current?.Index.TotalSize ?? 0,
                    s.Store.Current?.Index.Files.Count ?? 0,
                    s.Store.Current?.Index.Launch,
                    s.Problem,
                    disk?.SharedBytesOf(s.Store.Current) ?? 0)).ToList(),
                disk is { } d ? DashboardStorage.Of(d.Use) : null);
        }

        public static DashboardModel Build(AppCatalog catalog, SessionTracker sessions, DownloaderBuilder downloaders, UploaderFiles uploaders, StorageMeter storage, ServerOptions options)
        {
            var apps = catalog.Games.Select(g => Card(g, sessions, downloaders, storage)).ToList();
            return new(
                DownloaderBuilder.Version,
                options.DataDirectory,
                options.Settle.TotalSeconds,
                downloaders.Available,
                apps,
                options.AdminPassword != null,
                uploaders.All.Select(u => new DashboardUploader(u.Rid, RidLabel(u.Rid), $"uploader/{u.Rid}", u.FileName, u.Size)).ToList(),
                DashboardStorage.Sum(apps.Select(a => a.Storage)),
                options.DampfPassword != null,
                catalog.Problems);
        }

        public static string Csv(IEnumerable<SessionEntry> entries)
        {
            var csv = new StringBuilder("started,ended,state,from,to,build_bytes,bytes_to_download,bytes_downloaded,blocks_total,blocks_local,blocks_downloaded,files_changed,duration_s,client_version,player_ip,direct_ip,forwarded_for,message,platform\n");
            foreach (var e in entries)
            {
                var r = e.Report;
                csv.Append(System.Globalization.CultureInfo.InvariantCulture, $"{e.Started:O},{e.LastSeen:O},{Cell(r.State)},{Cell(r.FromFingerprint)},{Cell(r.ToFingerprint)},{r.BuildBytes},{r.BytesToDownload},{r.BytesDownloaded},{r.BlocksTotal},{r.BlocksLocal},{r.BlocksToDownload},{r.FilesChanged},{r.DurationMs / 1000.0:0.0},{Cell(r.ClientVersion)},{Cell(e.Addresses?.Player)},{Cell(e.Addresses?.Direct)},{Cell(e.Addresses?.ForwardedFor)},{Cell(r.Message)},{Cell(r.Platform)}\n");
            }

            return csv.ToString();
        }

        /// <summary>A text cell: quoted, and never something a spreadsheet would run as a formula (the texts come from downloaders).</summary>
        private static string Cell(string? text)
        {
            text ??= string.Empty;
            if (text.Length > 0 && text[0] is '=' or '+' or '-' or '@' or '\t' or '\r')
            {
                text = "'" + text;
            }

            return "\"" + text.Replace("\"", "\"\"", StringComparison.Ordinal) + "\"";
        }

        /// <summary>
        /// The public page on how to upload builds with deveupdater: the downloads (Windows and Linux; the page picks x64
        /// or ARM), and the commands with this server's address filled in. Never the password: that is ******.
        /// </summary>
        public static string UploaderPage(UploaderFiles uploaders, AppCatalog catalog, ServerOptions options, HttpContext context)
        {
            static string Html(string text) => System.Net.WebUtility.HtmlEncode(text);
            string server = ServerUrl(context, options).AbsoluteUri;
            var files = uploaders.All.Select(u => new DashboardUploader(u.Rid, RidLabel(u.Rid), $"uploader/{u.Rid}", u.FileName, u.Size)).ToList();
            string downloads = files.Count == 0
                ? $"<p class=\"none\">This server has no uploader files (they come with its Docker image). Get deveupdater from the <a href=\"{UploaderFiles.ReleasesUrl}\">latest release</a> instead.</p>"
                : $"""
                    <div class="downloads" id="downloads"></div>
                    <noscript><p>{string.Join(" · ", files.Select(f => $"<a href=\"{Html(f.Url)}\">{Html(f.Label)}</a>"))}</p></noscript>
                    <p class="also" id="also"></p>
                    <script type="application/json" id="uploaders">{JsonSerializer.Serialize(files, ServerJson.Default.ListDashboardUploader)}</script>
                    """;
            var names = catalog.Games.Select(a => $"<code class=\"i\">{Html(a.Name)}</code>").ToList();
            return UploaderTemplate
                .Replace("{{downloads}}", downloads, StringComparison.Ordinal)
                .Replace("{{games}}", names.Count == 0 ? "" : " (now: " + string.Join(", ", names) + ")", StringComparison.Ordinal)
                .Replace("{{server}}", Html(server), StringComparison.Ordinal)
                .Replace("{{version}}", Html(DownloaderBuilder.Version), StringComparison.Ordinal);
        }

        private static readonly string UploaderTemplate = Encoding.UTF8.GetString(Icons.ReadResource("Dashboard.uploader.html"));

        private static readonly string DampfTemplate = Encoding.UTF8.GetString(Icons.ReadResource("Dashboard.dampf.html"));

        private static readonly string Locomotive = Encoding.UTF8.GetString(Icons.ReadResource("Dampf.locomotive.svg"));

        /// <summary>
        /// Dampf's public page (/dampf): the locomotive, and Dampf for every system (the visitor's own first), each
        /// built when first asked for. Says so when the server has no Dampf password yet (Dampf cannot sign in then).
        /// </summary>
        public static string DampfPage(DownloaderBuilder downloaders, ServerOptions options)
        {
            static string Html(string text) => System.Net.WebUtility.HtmlEncode(text);
            var target = DownloaderBuilder.Dampf;
            string buttons = string.Concat(target.Rids.Select(r =>
                $"<a class=\"btn\" data-rid=\"{r}\" data-label=\"{Html(RidLabel(r))}\" data-state=\"{Html(DownloaderBuilder.PublicState(downloaders.Status(target.Name, r)))}\" href=\"download/{target.Name}/{r}\" title=\"Download Dampf for {Html(RidLabel(r))}\">Download for {Html(RidLabel(r))}</a>"));
            string notice = (options.DampfPassword == null
                    ? "<p class=\"notice\">Dampf is not switched on here yet: the server's owner still has to set a Dampf password (DAMPF_PASSWORD).</p>"
                    : string.Empty)
                + (!downloaders.Available
                    ? "<p class=\"notice\">This server cannot build Dampf (it has no DOWNLOADER_PROJECT): the downloads below will not work.</p>"
                    : string.Empty);
            return DampfTemplate
                .Replace("{{locomotive}}", Locomotive[Locomotive.IndexOf("<svg", StringComparison.Ordinal)..], StringComparison.Ordinal)
                .Replace("{{buttons}}", buttons, StringComparison.Ordinal)
                .Replace("{{notice}}", notice, StringComparison.Ordinal)
                .Replace("{{version}}", Html(DownloaderBuilder.Version), StringComparison.Ordinal);
        }

        /// <summary>A small public page with the app's icon and its downloader per system: the link you give players.</summary>
        public static string GetPage(GameView a, IReadOnlyList<string> rids)
        {
            string name = System.Net.WebUtility.HtmlEncode(a.DisplayName);
            var buttons = string.Concat(rids.Select(r =>
                $"<a class=\"btn\" data-rid=\"{r}\" href=\"../download/{Uri.EscapeDataString(a.Name)}/{r}\" title=\"Download the {System.Net.WebUtility.HtmlEncode(name)} downloader for {RidLabel(r)}. Run it to install the game and keep it up to date.\">Download for {RidLabel(r)}</a>"));
            return $$"""
                <!doctype html><html lang="en"><head><meta charset="utf-8"><meta name="viewport" content="width=device-width, initial-scale=1">
                <title>{{name}}</title><link rel="icon" href="../icon/{{Uri.EscapeDataString(a.Name)}}">
                <style>
                  :root { color-scheme: light dark; --accent: #087F8C; }
                  body { font-family: "Segoe UI", system-ui, sans-serif; margin: 0; min-height: 100vh; display: grid; place-items: center; background: Canvas; color: CanvasText; }
                  main { text-align: center; padding: 32px 16px; max-width: 520px; }
                  img { width: 96px; height: 96px; }
                  h1 { margin: 16px 0 8px; font-weight: 600; }
                  p { opacity: .75; line-height: 1.5; }
                  .btn { display: inline-block; margin: 8px; padding: 12px 22px; border-radius: 6px; border: 2px solid var(--accent); background: var(--accent); color: white; text-decoration: none; font-weight: 600; }
                  .btn.other { background: transparent; color: var(--accent); padding: 8px 16px; font-weight: 500; }
                  #buttons { display: flex; flex-wrap: wrap; justify-content: center; align-items: center; }
                  .below { flex-basis: 100%; margin: -2px 0 6px; font-size: 13px; opacity: .75; }
                  .btn .state { display: block; margin-top: 4px; font-size: 12px; font-weight: 400; }
                  .btn .bar { display: block; height: 4px; margin-top: 6px; border-radius: 2px; overflow: hidden; background: color-mix(in srgb, currentColor 25%, transparent); }
                  .btn .bar > span { display: block; height: 100%; background: currentColor; transition: width 1.4s linear; }
                  .spin { display: inline-block; width: 8px; height: 8px; margin-right: 6px; vertical-align: -1px; border: 2px solid currentColor; border-right-color: transparent; border-radius: 50%; animation: spin .8s linear infinite; }
                  @keyframes spin { to { transform: rotate(360deg); } }
                  #note { min-height: 1.5em; font-size: 14px; }
                  .dampf { margin-top: 28px; font-size: 14px; }
                  .dampf a { color: var(--accent); }
                </style></head><body><main>
                <img src="../icon/{{Uri.EscapeDataString(a.Name)}}" alt="">
                <h1>{{name}}</h1>
                <p>Download the downloader and run it. It installs {{name}}, keeps it up to date (downloading only what changed) and starts it.</p>
                <div id="buttons" data-app="{{System.Net.WebUtility.HtmlEncode(a.Name)}}">{{buttons}}</div>
                <p id="note"></p>
                <p class="dampf"><a href="../dampf">Want every game in one app? Get Dampf</a></p>
                <script src="../visitor.js"></script>
                <script>
                // The download for the player's PC first, the others smaller (see visitor.js). When none of them runs on
                // it, they all stay as they are.
                (async () => {
                  const buttons = [...document.querySelectorAll('#buttons [data-rid]')];
                  const suggestion = suggestDownload(buttons.map(b => b.dataset.rid), await visitorSystem());
                  if (!suggestion) return;
                  const mine = buttons.find(b => b.dataset.rid === suggestion.rid);
                  mine.parentElement.prepend(mine);
                  buttons.forEach(b => b.classList.toggle('other', b !== mine));
                  const below = document.createElement('div');
                  below.className = 'below';
                  below.textContent = suggestion.emulated ? 'Your PC has an ARM processor: this version runs on it too.' : '';
                  mine.after(below);
                })();

                // A downloader the server is still building shows how far it is. Clicking one that is not ready starts
                // its build and the download, once it is ready (without script the link simply waits for it).
                (() => {
                  const box = document.getElementById('buttons'), note = document.getElementById('note');
                  const api = `../api/apps/${encodeURIComponent(box.dataset.app)}`;
                  let wanted = null, timer = null;
                  async function poll() {
                    let list = [];
                    try { list = await (await fetch(`${api}/downloaders`, { cache: 'no-store' })).json(); } catch { }
                    let busy = false;
                    for (const d of list) {
                      const b = box.querySelector(`[data-rid="${d.rid}"]`);
                      if (!b) continue;
                      b.dataset.state = d.state;
                      const preparing = d.state === 'building' || d.state === 'waiting' || (wanted === d.rid && d.state !== 'ready' && d.state !== 'failed');
                      let s = b.querySelector('.state');
                      if (preparing) {
                        busy = true;
                        if (!s) { s = document.createElement('span'); s.className = 'state'; b.append(s); }
                        const pct = d.progress == null ? null : Math.round(d.progress * 100);
                        s.innerHTML = `<span class="spin"></span>${d.state === 'waiting' ? 'Waiting for its turn…' : 'Being prepared' + (pct == null ? '…' : ` · ${pct}%`)}<span class="bar"><span style="width:${pct ?? 3}%"></span></span>`;
                      } else if (s) {
                        s.remove();
                      }
                      if (wanted === d.rid && d.state === 'ready') { wanted = null; note.textContent = 'Your download is starting.'; location.href = b.href; }
                      if (wanted === d.rid && d.state === 'failed') { wanted = null; note.textContent = 'This download could not be prepared. Try again in a minute.'; }
                    }
                    clearTimeout(timer);
                    if (busy) timer = setTimeout(poll, 1500);
                  }
                  box.addEventListener('click', e => {
                    const b = e.target.closest('[data-rid]');
                    if (!b || !['building', 'waiting', 'not built yet', 'failed'].includes(b.dataset.state)) return;
                    e.preventDefault();
                    wanted = b.dataset.rid;
                    note.textContent = `Preparing the download for ${b.textContent.replace(/Being prepared.*|Waiting.*/, '').replace('Download for ', '').trim()}: it starts by itself when it is ready (about a minute).`;
                    fetch(`${api}/downloader/${b.dataset.rid}/info`, { cache: 'no-store' }).catch(() => { }).finally(poll);
                  });
                  poll();
                })();
                </script>
                </main></body></html>
                """;
        }

        public static bool IsAuthorized(HttpContext context, string password)
        {
            string header = context.Request.Headers.Authorization.ToString();
            if (!header.StartsWith("Basic ", StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            try
            {
                string decoded = Encoding.UTF8.GetString(Convert.FromBase64String(header[6..].Trim()));
                string given = decoded[(decoded.IndexOf(':') + 1)..];
                return CryptographicOperations.FixedTimeEquals(SHA256.HashData(Encoding.UTF8.GetBytes(given)), SHA256.HashData(Encoding.UTF8.GetBytes(password)));
            }
            catch (FormatException)
            {
                return false;
            }
        }
    }

    /// <summary>
    /// With PUBLIC_BASE_URL set, builds every app's downloaders in the background (at start and after each publish or upload),
    /// and Dampf for every system (at start), so the first player does not wait for the build. Without it the address is only known from a request, so
    /// downloaders are built on first download.
    /// </summary>
    public sealed class DownloaderPrebuilder(AppCatalog catalog, DownloaderBuilder downloaders, ServerOptions options, PublishService publisher, UploadReceiver uploads, ILogger<DownloaderPrebuilder> log) : BackgroundService
    {
        protected override async Task ExecuteAsync(CancellationToken stoppingToken)
        {
            if (!downloaders.Available || options.PublicBaseUrl is not { } url)
            {
                return;
            }

            var pending = System.Threading.Channels.Channel.CreateUnbounded<string>();
            publisher.Published += a => pending.Writer.TryWrite(a.Game);
            uploads.Published += a => pending.Writer.TryWrite(a.Game);
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(10), stoppingToken);
                foreach (var g in catalog.Games.Where(g => g.Published.Count > 0))
                {
                    pending.Writer.TryWrite(g.Name);
                }

                // Dampf (every game in one program) for every system, after the games' downloaders: a new server version
                // is a new Dampf, which players' Dampfs update themselves to.
                pending.Writer.TryWrite(Dampf.Name);
                await foreach (var name in pending.Reader.ReadAllAsync(stoppingToken))
                {
                    var target = name == Dampf.Name ? DownloaderBuilder.Dampf : catalog.FindGame(name) is { } g ? downloaders.TargetFor(g) : null;
                    if (target == null)
                    {
                        continue;
                    }

                    foreach (var rid in target.Rids)
                    {
                        try
                        {
                            await downloaders.GetAsync(target, rid, url, stoppingToken);
                        }
                        catch (Exception e) when (e is not OperationCanceledException)
                        {
                            log.LogWarning("Prebuilding the {Rid} downloader of {App} failed: {Message}", rid, target.Name, e.Message);
                        }
                    }
                }
            }
            catch (OperationCanceledException)
            {
            }
        }
    }
}
