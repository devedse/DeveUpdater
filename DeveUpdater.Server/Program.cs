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
builder.Services.AddSingleton<DampfNews>();
builder.Services.AddSingleton<PublishService>();
if (runWatcher)
{
    builder.Services.AddHostedService(s => s.GetRequiredService<PublishService>());
    builder.Services.AddHostedService<DampfNewsWatcher>();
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

app.Services.GetRequiredService<DownloaderBuilder>().RemoveOldBuilds();

// Behind a reverse proxy: first note where the request came from, with the proxy's headers as they arrived (for the
// session log), then let the proxy's headers set the scheme and host (for the address put into Dampf when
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

// Three passwords. ADMIN_PASSWORD: the web UI (the dashboard: hiding and showing games, everything there), only for the
// server's owner. UPLOADER_PASSWORD: uploads (api/admin/…, an older name), for whoever uploads builds; the admin password
// works there too. Without either, uploads are switched off. DAMPF_PASSWORD: the players' (see the gate below).
// Everything else players need stays public.
bool IsAdmin(HttpContext context) => options.AdminPassword is { } password && Dashboard.IsAuthorized(context, password);
bool IsUploader(HttpContext context) => options.UploaderPassword is { } password && Dashboard.IsAuthorized(context, password);
app.Use(async (context, next) =>
{
    var path = context.Request.Path;
    bool uploads = path.StartsWithSegments("/api/admin");
    if (uploads && options.UploaderPassword == null && options.AdminPassword == null)
    {
        context.Response.StatusCode = StatusCodes.Status403Forbidden;
        await context.Response.WriteAsync("Uploads are switched off on this server: set UPLOADER_PASSWORD to allow them.");
        return;
    }

    // Without the admin password the dashboard can be looked at, but nothing can be changed through it.
    bool dashboard = path == "/" || path.StartsWithSegments("/api/dashboard");
    if (dashboard && options.AdminPassword == null && !HttpMethods.IsGet(context.Request.Method) && !HttpMethods.IsHead(context.Request.Method))
    {
        context.Response.StatusCode = StatusCodes.Status403Forbidden;
        await context.Response.WriteAsync("Changes are switched off on this server: set ADMIN_PASSWORD to allow them.");
        return;
    }

    if ((dashboard && options.AdminPassword != null && !IsAdmin(context)) || (uploads && !IsAdmin(context) && !IsUploader(context)))
    {
        context.Response.StatusCode = StatusCodes.Status401Unauthorized;
        context.Response.Headers.WWWAuthenticate = "Basic realm=\"DeveUpdater\", charset=\"UTF-8\"";
        return;
    }

    await next();
});

// The games are only for Dampf (signed in with the Dampf password) and the admin: without one of them nothing about a
// game answers (its info, builds, files, icon, sessions), not even whether it exists. Open: Dampf itself (its page,
// icon and downloads), and the update the games' old downloaders still ask for (which is Dampf; see below). Hidden
// games too: hiding is about what Dampf shows (only in its hidden mode, K, F and C), not about who may have them.
app.Use(async (context, next) =>
{
    if (DampfGate.IsGameRoute(context.Request.Path) && !context.RequestServices.GetRequiredService<DampfGate>().IsSignedIn(context) && !IsAdmin(context))
    {
        context.Response.StatusCode = StatusCodes.Status401Unauthorized;
        await context.Response.WriteAsync("The games on this server are for Dampf: sign in with the Dampf password.");
        return;
    }

    await next();
});

var api = app.MapGroup("/api");
api.MapGet("/key", () => Results.Text(Convert.ToBase64String(signer.PublicKey)));
// The list of every game: for whoever may see the dashboard (the admin password, when there is one) and for Dampf
// (signed in). Like every route of a game (see the gate above).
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
// Hidden games only with ?all=true (Dampf asks for them, and shows them in its hidden mode; an older Dampf does not know
// them, so it does not get them).
api.MapGet("/dampf/games", (string? platform, bool? all, HttpContext context, DampfGate dampf) =>
{
    if (!dampf.IsSignedIn(context))
    {
        context.Response.Headers.WWWAuthenticate = "Bearer realm=\"Dampf\"";
        return Results.Text(dampf.Enabled ? "Sign in to Dampf first: the password has changed or was never given." : "This server has no Dampf password yet; its owner sets DAMPF_PASSWORD.", statusCode: StatusCodes.Status401Unauthorized);
    }

    var games = catalog.Games.Where(g => all == true || !g.Hidden)
        .Select(g => Dashboard.InfoFor(catalog, g.Name, platform) is { } info ? info with { Icon = Icons.Stamp(g), Sound = Icons.SoundStamp(g), Hidden = g.Hidden } : null).OfType<AppInfo>()
        .OrderBy(g => g.DisplayName, StringComparer.OrdinalIgnoreCase).ThenBy(g => g.Name, StringComparer.Ordinal).ToList();
    return Results.Json(games, DeveUpdaterJson.Default.ListAppInfo);
});
// Dampf's news: answered as soon as something Dampf shows changes (a new build, an upload getting further, a new game,
// a new name or icon), or after a while without news; Dampf asks again right away. ?since= the number it knows.
api.MapGet("/dampf/news", async (long? since, HttpContext context, DampfGate dampf, DampfNews news) =>
{
    if (!dampf.IsSignedIn(context))
    {
        context.Response.Headers.WWWAuthenticate = "Bearer realm=\"Dampf\"";
        return Results.Text(dampf.Enabled ? "Sign in to Dampf first: the password has changed or was never given." : "This server has no Dampf password yet; its owner sets DAMPF_PASSWORD.", statusCode: StatusCodes.Status401Unauthorized);
    }

    long version = since is { } known ? await news.WaitAsync(known, context.RequestAborted) : news.Version;
    return Results.Json(new DampfNewsInfo { Version = version }, DeveUpdaterJson.Default.DampfNewsInfo);
});
// ?platform=win-arm64: the build for that system (see Platforms.TryChoose); without it (an old downloader) the Windows
// x64 build. "empty" with the systems there are builds for when there is none for it.
api.MapGet("/apps/{name}", (string name, string? platform)
    => Dashboard.InfoFor(catalog, name, platform) is { } info ? Results.Json(info, DeveUpdaterJson.Default.AppInfo) : Results.NotFound());

// A game's own sound (for Dampf, signed in: like every route of a game).
api.MapGet("/apps/{name}/sound", (string name)
    => catalog.FindGame(name) is { } game && File.Exists(Icons.SoundPath(game)) ? Results.File(Icons.SoundPath(game), "audio/wav") : Results.NotFound());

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

// The only downloader there is: Dampf (every game in one program). The games' own downloaders are retired: one that
// asks for its update (by its game's name, any name, so this says nothing about which games there are) gets Dampf,
// signed for its name, and so turns into Dampf. Without a name like a game's: nothing.
DownloaderTarget? TargetOf(string name) => name == Dampf.Name || AppCatalog.IsValidName(name) ? DownloaderBuilder.Dampf : null;

// Dampf's downloads and how far each is (for its page, which shows one that is being built).
api.MapGet("/apps/{name}/downloaders", (string name, DownloaderBuilder downloaders) => name == Dampf.Name
    ? Results.Json(DownloaderBuilder.Dampf.Rids.Select(r => new PublicDownloader(r, Dashboard.RidLabel(r), DownloaderBuilder.PublicState(downloaders.Status(Dampf.Name, r)), downloaders.Progress(Dampf.Name, r))).ToList(), ServerJson.Default.ListPublicDownloader)
    : Results.NotFound());

// The info (for self-update) answers once Dampf with this server's details is made (a moment); the download waits for it.
api.MapGet("/apps/{name}/downloader/{rid}/info", async (string name, string rid, HttpContext context, DownloaderBuilder downloaders) =>
{
    if (TargetOf(name) is not { } target || !downloaders.Available || !target.Rids.Contains(rid))
    {
        return Results.NotFound();
    }

    var job = downloaders.GetAsync(target, rid, Dashboard.ServerUrl(context, options), CancellationToken.None);
    await Task.WhenAny(job, Task.Delay(TimeSpan.FromSeconds(5)));
    return job.IsCompletedSuccessfully
        ? Results.Json(downloaders.Describe(name, rid, job.Result), DeveUpdaterJson.Default.DownloaderInfo)
        : Results.Text("The downloader is being built; ask again in a few minutes.", statusCode: StatusCodes.Status503ServiceUnavailable);
});

app.MapGet("/download/{name}/{rid}", async (string name, string rid, HttpContext context, DownloaderBuilder downloaders) =>
{
    if (TargetOf(name) is not { } a)
    {
        return Results.NotFound();
    }

    if (!downloaders.Available)
    {
        return Results.Text("This server has no Dampf to hand out: it comes with the server's Docker image (DAMPF_DIR).", statusCode: StatusCodes.Status503ServiceUnavailable);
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

// A game's old download page (from before Dampf): to Dampf's page, for any name (which says nothing about the games).
app.MapGet("/get/{name}", (string name) => Results.Redirect("../dampf"));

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
        : Results.Content(Dashboard.UploaderPage(uploaders, options, context), "text/html; charset=utf-8"));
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
// A game's settings for whoever uploads it (they may have no access to the server's files): the name players see,
// the program that starts the build of a system, and the icon. Saved into apps/{game}/ (settings.json, icon.ico), like
// writing those files by hand, and applied to the current builds right away. {name} may be "{game}@{system}".
string? GameNameOf(string name) => Platforms.SplitSlotKey(name).Game is var game && AppCatalog.IsValidName(game) && !AppCatalog.IsReservedName(game) ? game : null;
string SettingsFileOf(string game) => Path.Combine(options.DataDirectory, "apps", game, "settings.json");
async Task ApplySettingsAsync(string game)
{
    if (catalog.FindGame(game) is { } g)
    {
        await Task.Run(() =>
        {
            foreach (var slot in g.Slots)
            {
                catalog.ApplySettingsNow(slot);
            }
        });
    }
}

admin.MapGet("/apps/{name}/settings", (string name) =>
{
    if (GameNameOf(name) is not { } game)
    {
        return Results.BadRequest(AppCatalog.InvalidSlotKeyMessage(name));
    }

    var settings = AppSettings.Load(SettingsFileOf(game), out var problem);
    return problem != null ? Results.Conflict(problem) : Results.Json(settings, DeveUpdaterJson.Default.AppSettings);
});
admin.MapPut("/apps/{name}/settings", async (string name, HttpContext context) =>
{
    if (GameNameOf(name) is not { } game)
    {
        return Results.BadRequest(AppCatalog.InvalidSlotKeyMessage(name));
    }

    AppSettingsChange? change;
    try
    {
        change = await JsonSerializer.DeserializeAsync(context.Request.Body, DeveUpdaterJson.Default.AppSettingsChange, context.RequestAborted);
    }
    catch (JsonException e)
    {
        return Results.BadRequest("Not the settings: " + e.Message);
    }

    if (change == null)
    {
        return Results.BadRequest("No settings.");
    }

    string? displayName = change.DisplayName?.Trim();
    if (displayName is { } shown && (shown.Length is 0 or > 100 || shown.Any(char.IsControl)))
    {
        return Results.BadRequest("The name players see is 1 to 100 characters long, on one line.");
    }

    string? launch = change.Launch?.Replace('\\', '/').Trim().TrimStart('/');
    if (launch is { } program && (program.Length is 0 or > 400 || program.Split('/').Any(part => part is "" or "." or "..") || program.Contains(':') || program.Any(char.IsControl)))
    {
        return Results.BadRequest($"The program to start is a path in the build, like MyGame.exe or Binaries/Win64/MyGame.exe; not {change.Launch}.");
    }

    if (launch != null && change.Platform is { } platform && !Platforms.IsValid(platform))
    {
        return Results.BadRequest($"{platform} is not a system: win-x64, win-arm64, linux-x64 or linux-arm64.");
    }

    string file = SettingsFileOf(game);
    var settings = AppSettings.Load(file, out var problem);
    if (problem != null)
    {
        return Results.Conflict($"The game's settings.json on the server cannot be read, so it is left as it is: fix or remove it there first. ({problem})");
    }

    if (displayName != null)
    {
        settings = settings with { DisplayName = displayName };
    }

    if (change.Hidden is { } hidden)
    {
        if (!hidden && settings.Hidden == true && !IsAdmin(context))
        {
            return Results.Text("Only the server's admin can show a hidden game again (in the dashboard, or with the admin password).", statusCode: StatusCodes.Status403Forbidden);
        }

        settings = settings with { Hidden = hidden ? true : null };
    }

    if (launch != null)
    {
        if (change.Platform is { } system)
        {
            var platforms = new Dictionary<string, AppSettings>(settings.Platforms ?? []);
            platforms[system] = (platforms.GetValueOrDefault(system) ?? new AppSettings()) with { Launch = launch };
            settings = settings with { Platforms = platforms };
        }
        else
        {
            settings = settings with { Launch = launch };
        }
    }

    Directory.CreateDirectory(Path.GetDirectoryName(file)!);
    string temporary = file + ".new";
    await File.WriteAllTextAsync(temporary, JsonSerializer.Serialize(settings, DeveUpdaterJson.Default.AppSettings), context.RequestAborted);
    File.Move(temporary, file, overwrite: true);
    await ApplySettingsAsync(game);
    return Results.Json(settings, DeveUpdaterJson.Default.AppSettings);
});
admin.MapPut("/apps/{name}/icon", async (string name, HttpContext context) =>
{
    if (GameNameOf(name) is not { } game)
    {
        return Results.BadRequest(AppCatalog.InvalidSlotKeyMessage(name));
    }

    if (await ReadSmallBodyAsync(context, 2 << 20) is not { } body)
    {
        return Results.Text("An icon is at most 2 MB.", statusCode: StatusCodes.Status413PayloadTooLarge);
    }

    if (IcoFile.From(body) is not { } ico)
    {
        return Results.BadRequest("That is not an icon: give an .ico file, or a .png (square, 256x256 looks best).");
    }

    string file = Path.Combine(options.DataDirectory, "apps", game, "icon.ico");
    Directory.CreateDirectory(Path.GetDirectoryName(file)!);
    await File.WriteAllBytesAsync(file + ".new", ico, context.RequestAborted);
    File.Move(file + ".new", file, overwrite: true);
    return Results.Text("Saved: players see the new icon.", "text/plain; charset=utf-8");
});

// A game's own sound, which Dampf plays after its toot when the game is installed or updated: a .wav file of at most 15
// seconds (apps/{game}/sound.wav). PUT saves it, DELETE removes it.
admin.MapPut("/apps/{name}/sound", async (string name, HttpContext context) =>
{
    if (GameNameOf(name) is not { } game)
    {
        return Results.BadRequest(AppCatalog.InvalidSlotKeyMessage(name));
    }

    if (await ReadSmallBodyAsync(context, WavFile.MaxBytes) is not { } body)
    {
        return Results.Text($"A sound is at most {WavFile.MaxBytes >> 20} MB.", statusCode: StatusCodes.Status413PayloadTooLarge);
    }

    if (WavFile.Decode(body, 8000, out var problem) == null)
    {
        return Results.BadRequest(problem);
    }

    string file = Path.Combine(options.DataDirectory, "apps", game, "sound.wav");
    Directory.CreateDirectory(Path.GetDirectoryName(file)!);
    await File.WriteAllBytesAsync(file + ".new", body, context.RequestAborted);
    File.Move(file + ".new", file, overwrite: true);
    return Results.Text("Saved: Dampf plays it after its toot when the game is installed or updated.", "text/plain; charset=utf-8");
});
admin.MapDelete("/apps/{name}/sound", (string name) =>
{
    if (GameNameOf(name) is not { } game)
    {
        return Results.BadRequest(AppCatalog.InvalidSlotKeyMessage(name));
    }

    string sound = Path.Combine(options.DataDirectory, "apps", game, "sound.wav");
    if (File.Exists(sound))
    {
        File.Delete(sound);
    }

    return Results.Text("Removed: just the toot again.", "text/plain; charset=utf-8");
});

// The game's ignore list from whoever uploads it (its .dupignore, or --ignore-file): saved like the dashboard saves it,
// and applied to the current builds right away. Also for a game that has no build yet (its first upload).
admin.MapPut("/apps/{name}/ignore", async (string name, HttpContext context) =>
{
    if (GameNameOf(name) is not { } game)
    {
        return Results.BadRequest(AppCatalog.InvalidSlotKeyMessage(name));
    }

    using var reader = new StreamReader(context.Request.Body, Encoding.UTF8);
    string text = await reader.ReadToEndAsync(context.RequestAborted);
    if (text.Length > 64 * 1024)
    {
        return Results.BadRequest("The ignore list is longer than 64 KB.");
    }

    if (catalog.FindGame(game) is { } known)
    {
        known.Main.Store.SaveIgnore(text);
        int leftOut = await Task.Run(() => known.Slots.Sum(slot => Math.Max(0, catalog.ApplySettingsNow(slot))));
        return Results.Text(leftOut > 0 ? $"Saved. {leftOut:N0} files of the current build are ignored now and left out of it." : "Saved.", "text/plain; charset=utf-8");
    }

    string file = Path.Combine(options.DataDirectory, "apps", game, ".dupignore");
    Directory.CreateDirectory(Path.GetDirectoryName(file)!);
    if (string.IsNullOrWhiteSpace(text))
    {
        File.Delete(file);
    }
    else
    {
        await File.WriteAllTextAsync(file, text.ReplaceLineEndings("\n"), context.RequestAborted);
    }

    return Results.Text("Saved.", "text/plain; charset=utf-8");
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
// Hide a game from players, or show it again (body "true" or "false"; the dashboard, so the admin's): saved in its
// settings.json, and at once in every Dampf (news), where it is then only shown in hidden mode (K, F and C).
app.MapPut("/api/dashboard/{name}/hidden", async (string name, HttpContext context) =>
{
    if (catalog.FindGame(name) is not { } a)
    {
        return Results.NotFound();
    }

    using var reader = new StreamReader(context.Request.Body, Encoding.UTF8);
    if (!bool.TryParse((await reader.ReadToEndAsync(context.RequestAborted)).Trim(), out bool hidden))
    {
        return Results.BadRequest("Send true (hide the game from players) or false (show it again).");
    }

    string file = SettingsFileOf(a.Name);
    var settings = AppSettings.Load(file, out var problem);
    if (problem != null)
    {
        return Results.Conflict($"The game's settings.json cannot be read, so it is left as it is: fix or remove it first. ({problem})");
    }

    Directory.CreateDirectory(Path.GetDirectoryName(file)!);
    string temporary = file + ".new";
    await File.WriteAllTextAsync(temporary, JsonSerializer.Serialize(settings with { Hidden = hidden ? true : null }, DeveUpdaterJson.Default.AppSettings), context.RequestAborted);
    File.Move(temporary, file, overwrite: true);
    await ApplySettingsAsync(a.Name);
    return Results.Text(hidden ? $"{a.DisplayName} is hidden from players now." : $"Players see {a.DisplayName} again.", "text/plain; charset=utf-8");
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
        IReadOnlyList<string>? Problems = null,
        bool UploaderPasswordSet = false);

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
        IReadOnlyList<DashboardBuild> Builds,
        DashboardStorage? Storage = null,
        bool Hidden = false);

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
                Hidden = a.Hidden,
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
        private static DashboardApp Card(GameView game, SessionTracker sessions, StorageMeter storage)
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
                disk is { } d ? DashboardStorage.Of(d.Use) : null,
                game.Hidden);
        }

        public static DashboardModel Build(AppCatalog catalog, SessionTracker sessions, DownloaderBuilder downloaders, UploaderFiles uploaders, StorageMeter storage, ServerOptions options)
        {
            var apps = catalog.Games.Select(g => Card(g, sessions, storage)).ToList();
            return new(
                DownloaderBuilder.Version,
                options.DataDirectory,
                options.Settle.TotalSeconds,
                downloaders.Available,
                apps,
                options.UploaderPassword != null || options.AdminPassword != null,
                uploaders.All.Select(u => new DashboardUploader(u.Rid, RidLabel(u.Rid), $"uploader/{u.Rid}", u.FileName, u.Size)).ToList(),
                DashboardStorage.Sum(apps.Select(a => a.Storage)),
                options.DampfPassword != null,
                [.. catalog.Problems, .. PasswordProblems(options)],
                options.UploaderPassword != null);
        }

        /// <summary>Passwords that are the same, so that one of them gives away more than it should.</summary>
        private static IEnumerable<string> PasswordProblems(ServerOptions options)
        {
            static bool Same(string? a, string? b) => a != null && a == b;
            if (Same(options.AdminPassword, options.UploaderPassword))
            {
                yield return "ADMIN_PASSWORD and UPLOADER_PASSWORD are the same: whoever uploads can open this dashboard. Give them different passwords.";
            }

            if (Same(options.AdminPassword, options.DampfPassword) || Same(options.UploaderPassword, options.DampfPassword))
            {
                yield return "DAMPF_PASSWORD is the same as the " + (Same(options.AdminPassword, options.DampfPassword) ? "ADMIN_PASSWORD" : "UPLOADER_PASSWORD") + ": every player could " + (Same(options.AdminPassword, options.DampfPassword) ? "open this dashboard" : "upload builds") + ". Give them different passwords.";
            }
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
        /// or ARM), and the commands with this server's address filled in. Never the password (that is ******), and not
        /// which games there are (only Dampf shows those).
        /// </summary>
        public static string UploaderPage(UploaderFiles uploaders, ServerOptions options, HttpContext context)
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
            return UploaderTemplate
                .Replace("{{downloads}}", downloads, StringComparison.Ordinal)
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
                    ? "<p class=\"notice\">This server has no Dampf to hand out (it comes with the server's Docker image): the downloads below will not work.</p>"
                    : string.Empty);
            return DampfTemplate
                .Replace("{{locomotive}}", Locomotive[Locomotive.IndexOf("<svg", StringComparison.Ordinal)..], StringComparison.Ordinal)
                .Replace("{{buttons}}", buttons, StringComparison.Ordinal)
                .Replace("{{notice}}", notice, StringComparison.Ordinal)
                .Replace("{{version}}", Html(DownloaderBuilder.Version), StringComparison.Ordinal);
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

}
