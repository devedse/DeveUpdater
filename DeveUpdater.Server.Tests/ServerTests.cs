using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using DeveUpdater.Core;
using DeveUpdater.Core.Client;
using DeveUpdater.Core.Index;
using DeveUpdater.Core.Publishing;
using DeveUpdater.Tests;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace DeveUpdater.Server.Tests;

/// <summary>
/// The real server (in memory) with its own data folder; publishing is driven by the test. It has a Dampf password
/// unless told otherwise, and <see cref="Client"/> and <see cref="Engine"/> come signed in to Dampf (the games are
/// only for Dampf); <see cref="Anonymous"/> is not.
/// </summary>
internal sealed class TestServerHost : IDisposable
{
    public const string DefaultDampfPassword = "all aboard";

    private DateTimeOffset _now = DateTimeOffset.UtcNow;

    public TestServerHost(string? password = null, string? dampfDirectory = null, string? uploaderDirectory = null, string? dampfPassword = DefaultDampfPassword, string? hiddenGamesPassword = null)
    {
        DampfTicket = dampfPassword == null ? null : Dampf.TicketFor(dampfPassword);
        Factory = new WebApplicationFactory<Program>().WithWebHostBuilder(b =>
        {
            b.UseSetting("DATA_DIR", Data.Path);
            b.UseSetting("RUN_WATCHER", "false");
            b.UseSetting("BLOCK_SIZE", "4KiB");
            b.UseSetting("SETTLE_SECONDS", "30");
            b.UseSetting("DAMPF_DIR", dampfDirectory ?? Path.Combine(Data.Path, "no-dampf"));
            b.UseSetting("UPLOADER_DIR", uploaderDirectory ?? Path.Combine(Data.Path, "no-uploader"));
            if (password != null)
            {
                b.UseSetting("ADMIN_PASSWORD", password);
            }

            if (dampfPassword != null)
            {
                b.UseSetting("DAMPF_PASSWORD", dampfPassword);
            }

            if (hiddenGamesPassword != null)
            {
                b.UseSetting("HIDDEN_GAMES_PASSWORD", hiddenGamesPassword);
            }
        });
        Client = Factory.CreateClient();
        if (DampfTicket != null)
        {
            Client.DefaultRequestHeaders.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", DampfTicket);
        }
    }

    /// <summary>Dampf's ticket for this server's Dampf password (null: it has none).</summary>
    public string? DampfTicket { get; }

    /// <summary>A client that is not signed in at all (a new one each time; the caller disposes it).</summary>
    public HttpClient Anonymous => Factory.CreateClient(new Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactoryClientOptions { AllowAutoRedirect = false });

    public TestFolder Data { get; } = new();

    public WebApplicationFactory<Program> Factory { get; }

    public HttpClient Client { get; }

    public AppCatalog Catalog => Factory.Services.GetRequiredService<AppCatalog>();

    public BuildSigner Signer => Factory.Services.GetRequiredService<BuildSigner>();

    /// <summary>"game" → "game@win-x64" (a game's Windows x64 build); "game@linux-x64" stays.</summary>
    public static string Slot(string app) => app.Contains('@') ? app : app + "@win-x64";

    /// <summary>Writes a file into the build's incoming folder: incoming/{game}/{system}/{path}.</summary>
    public void Put(string app, string path, byte[] data) => Data.Write($"{Incoming(app)}/{path}", data);

    /// <summary>"incoming/game/win-x64" for "game" (see <see cref="Slot"/>).</summary>
    public static string Incoming(string app) => "incoming/" + Slot(app).Replace('@', '/');

    /// <summary>Publishes the build's incoming folder as it is now.</summary>
    public string Publish(string app)
    {
        _now = _now.AddMinutes(10);
        Catalog.Tick(_now);
        var state = Catalog.Tick(_now.AddMinutes(1)).Single(a => a.Name == Slot(app));
        Assert.AreNotEqual(PublishOutcome.SourceChanged, Catalog.Publish(state));
        return state.Store.Current!.Fingerprint;
    }

    public UpdateEngine Engine(string app, string install) => new(new UpdateEngineOptions
    {
        Server = Factory.Server.BaseAddress,
        App = app,
        PublicKey = Signer.PublicKey,
        InstallDirectory = install,
        Handler = Factory.Server.CreateHandler(),
        MaxRangeBytes = 64 * 1024,
        Platform = "win-x64",
        Ticket = DampfTicket,
    });

    public void Dispose()
    {
        Client.Dispose();
        Factory.Dispose();
        Data.Dispose();
    }
}

[TestClass]
public sealed class ServerTests
{
    [TestMethod]
    public async Task InstallAndUpdate_ThroughTheRealServer()
    {
        using var host = new TestServerHost();
        var pak = TestFolder.Random(600_000, 1);
        host.Put("game1", "Game.exe", TestFolder.Random(20_000, 2));
        host.Put("game1", "Game/Content/Paks/pak0.pak", pak);
        host.Put("game1", "Game/Content/Movies/intro movie.mp4", TestFolder.Random(30_000, 3));
        string v1 = host.Publish("game1");
        using var install = new TestFolder();
        using var engine = host.Engine("game1", install.Path);

        var plan = await engine.UpdateAsync();
        Assert.AreEqual(650_000, plan.DownloadBytes);
        CollectionAssert.AreEqual(pak, File.ReadAllBytes(install["Game/Content/Paks/pak0.pak"]));
        Assert.IsTrue(File.Exists(install["Game/Content/Movies/intro movie.mp4"]), "paths with spaces");
        Assert.AreEqual(v1, engine.State.Fingerprint);

        // Change a little in the middle of the pak: only that part comes over the wire.
        pak[300_000] ^= 0xFF;
        host.Put("game1", "Game/Content/Paks/pak0.pak", pak);
        host.Publish("game1");
        var update = await engine.UpdateAsync();
        Assert.AreEqual(4096, update.DownloadBytes);
        CollectionAssert.AreEqual(pak, File.ReadAllBytes(install["Game/Content/Paks/pak0.pak"]));

        // The dashboard saw both sessions.
        var dashboard = await host.Client.GetFromJsonAsync("api/dashboard", ServerJsonFor.Dashboard);
        var row = dashboard!.Apps.Single();
        Assert.AreEqual("game1", row.Name);
        Assert.AreEqual("Game.exe", row.Launch);
        Assert.AreEqual(2, row.Recent.Count);
        Assert.AreEqual("done", row.Recent[0].Report.State);
        Assert.AreEqual(4096, row.Recent[0].Report.BytesDownloaded);
        Assert.IsGreaterThanOrEqualTo(654_096, row.ServedToday);
        string csv = await host.Client.GetStringAsync("api/dashboard/game1/sessions.csv");
        Assert.AreEqual(3, csv.Trim().Split('\n').Length, "header + 2 sessions");
        Assert.AreEqual(2, File.ReadAllLines(host.Data["apps/game1/sessions.jsonl"]).Length, "the log is kept on disk");
    }

    [TestMethod]
    public async Task Files_AreServedAsRangesOfTheCurrentBuildOnly()
    {
        using var host = new TestServerHost();
        var data = TestFolder.Random(10_000, 4);
        host.Put("g", "a.bin", data);
        string v1 = host.Publish("g");

        using var request = new HttpRequestMessage(HttpMethod.Get, $"api/apps/g/builds/{v1}/files/a.bin");
        request.Headers.Range = new RangeHeaderValue(100, 199);
        using var response = await host.Client.SendAsync(request);
        Assert.AreEqual(HttpStatusCode.PartialContent, response.StatusCode);
        CollectionAssert.AreEqual(data[100..200], await response.Content.ReadAsByteArrayAsync());
        StringAssert.Contains(response.Headers.CacheControl!.ToString(), "immutable");

        Assert.AreEqual(HttpStatusCode.NotFound, (await host.Client.GetAsync($"api/apps/g/builds/{v1}/files/missing.bin")).StatusCode);
        Assert.AreEqual(HttpStatusCode.NotFound, (await host.Client.GetAsync($"api/apps/nope/builds/{v1}/index")).StatusCode);
        var index = BuildIndex.Parse(await host.Client.GetByteArrayAsync($"api/apps/g/builds/{v1}/index"));
        Assert.AreEqual(v1, index.Fingerprint);
        byte[] signature = await host.Client.GetByteArrayAsync($"api/apps/g/builds/{v1}/index.sig");
        Assert.IsTrue(BuildSigner.Verify(host.Signer.PublicKey, index.ToBytes(), signature));
        Assert.AreEqual(Convert.ToBase64String(host.Signer.PublicKey), await host.Client.GetStringAsync("api/key"));

        host.Put("g", "b.bin", [1, 2, 3]);
        host.Publish("g");
        Assert.AreEqual(HttpStatusCode.Gone, (await host.Client.GetAsync($"api/apps/g/builds/{v1}/files/a.bin")).StatusCode, "the old build is gone");
        Assert.AreEqual(HttpStatusCode.Gone, (await host.Client.GetAsync($"api/apps/g/builds/{v1}/index")).StatusCode);

        var apps = await host.Client.GetFromJsonAsync("api/apps", DeveUpdaterJson.Default.ListAppInfo);
        Assert.AreEqual(1, apps!.Count);
        Assert.AreEqual(10_003, apps[0].TotalSize);
        Assert.AreEqual(HttpStatusCode.NotFound, (await host.Client.GetAsync("api/apps/nope")).StatusCode);
    }

    [TestMethod]
    public async Task Sessions_LiveAndFinished()
    {
        using var host = new TestServerHost();
        host.Put("g", "a.bin", [1]);
        host.Publish("g");
        var report = new SessionReport { State = "downloading", ToFingerprint = "x", BytesToDownload = 100, BytesDownloaded = 40 };
        async Task<HttpStatusCode> Post(string id, SessionReport r, params (string Name, string Value)[] headers)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, $"api/apps/g/sessions/{id}") { Content = JsonContent.Create(r, DeveUpdaterJson.Default.SessionReport) };
            foreach (var (name, value) in headers)
            {
                request.Headers.TryAddWithoutValidation(name, value);
            }

            return (await host.Client.SendAsync(request)).StatusCode;
        }

        // Through Cloudflare and a proxy: the player's address comes from CF-Connecting-IP, and the chain is kept.
        Assert.AreEqual(HttpStatusCode.NoContent, await Post("abc123", report, ("X-Forwarded-For", "203.0.113.7, 172.18.0.4"), ("CF-Connecting-IP", "198.51.100.9")));
        Assert.AreEqual(HttpStatusCode.BadRequest, (await host.Client.PostAsJsonAsync("api/apps/g/sessions/bad-id!", report, DeveUpdaterJson.Default.SessionReport)).StatusCode);
        Assert.AreEqual(HttpStatusCode.NotFound, (await host.Client.PostAsJsonAsync("api/apps/nope/sessions/abc", report, DeveUpdaterJson.Default.SessionReport)).StatusCode);

        var row = (await host.Client.GetFromJsonAsync("api/dashboard", ServerJsonFor.Dashboard))!.Apps.Single();
        Assert.AreEqual(1, row.Live.Count, "updating right now");
        Assert.AreEqual(40, row.Live[0].Report.BytesDownloaded);
        Assert.AreEqual("198.51.100.9", row.Live[0].Addresses!.Player);
        Assert.AreEqual("203.0.113.7, 172.18.0.4", row.Live[0].Addresses!.ForwardedFor);

        // Behind a plain proxy: the first X-Forwarded-For entry (the port is dropped).
        await Post("abc123", report with { State = "failed", Message = "disk full" }, ("X-Forwarded-For", "[2001:db8::5]:4433, 10.0.0.2"));
        row = (await host.Client.GetFromJsonAsync("api/dashboard", ServerJsonFor.Dashboard))!.Apps.Single();
        Assert.AreEqual(0, row.Live.Count);
        Assert.AreEqual("disk full", row.Recent.Single().Report.Message);
        Assert.AreEqual("2001:db8::5", row.Recent.Single().Addresses!.Player);
        StringAssert.Contains(await host.Client.GetStringAsync("api/dashboard/g/sessions.csv"), ",\"2001:db8::5\",");

        // No proxy headers (or nonsense in them): the direct address; X-Real-IP when that is all there is.
        Assert.AreEqual(HttpStatusCode.NoContent, await Post("def456", report with { State = "done" }, ("X-Real-IP", "192.0.2.44")));
        Assert.AreEqual(HttpStatusCode.NoContent, await Post("ghi789", report with { State = "done" }, ("X-Forwarded-For", "not-an-ip")));
        var recent = (await host.Client.GetFromJsonAsync("api/dashboard", ServerJsonFor.Dashboard))!.Apps.Single().Recent;
        Assert.AreEqual("192.0.2.44", recent.Single(e => e.Id == "def456").Addresses!.Player);
        Assert.AreEqual(recent.Single(e => e.Id == "ghi789").Addresses!.Direct, recent.Single(e => e.Id == "ghi789").Addresses!.Player);

        // A new tracker (a restarted server) reads the log back.
        var tracker = new SessionTracker(host.Catalog.AppsDirectory);
        Assert.AreEqual("failed", tracker.Recent("g").Single(e => e.Id == "abc123").Report.State);
        Assert.AreEqual("2001:db8::5", tracker.Recent("g").Single(e => e.Id == "abc123").Addresses!.Player, "the addresses are in the log on disk");
        File.AppendAllText(host.Data["apps/g/sessions.jsonl"], "{ broken line\n");
        Assert.AreEqual(3, new SessionTracker(host.Catalog.AppsDirectory).Recent("g").Count);

        // Reports come from anyone: what is kept and shown is cleaned (no markup in build ids, known states, short
        // texts), a huge report is refused, and nothing in the spreadsheet export can run as a formula.
        string fingerprint = new string('a', 32);
        var evil = report with { State = "done\"><img src=x onerror=alert(1)>", FromFingerprint = "<img/x='", ToFingerprint = fingerprint, Message = "=HYPERLINK(\"http://x\")" + new string('m', 5000), ClientVersion = new string('9', 100), Platform = "<b>" };
        Assert.AreEqual(HttpStatusCode.NoContent, await Post("evil1", evil, ("X-Forwarded-For", "1.2.3.4, " + new string('x', 1000))));
        var kept = (await host.Client.GetFromJsonAsync("api/dashboard", ServerJsonFor.Dashboard))!.Apps.Single().Live.Single(e => e.Id == "evil1");
        Assert.AreEqual("unknown", kept.Report.State);
        Assert.IsNull(kept.Report.FromFingerprint);
        Assert.AreEqual(fingerprint, kept.Report.ToFingerprint, "a real build id stays");
        Assert.IsNull(kept.Report.Platform);
        Assert.AreEqual(1000, kept.Report.Message!.Length);
        Assert.AreEqual(32, kept.Report.ClientVersion.Length);
        Assert.AreEqual(256, kept.Addresses!.ForwardedFor!.Length);
        Assert.AreEqual(HttpStatusCode.RequestEntityTooLarge, await Post("evil2", report with { Message = new string('m', 100_000) }));
        await Post("evil1", evil with { State = "failed" });
        StringAssert.Contains(await host.Client.GetStringAsync("api/dashboard/g/sessions.csv"), ",\"'=HYPERLINK(\"\"http://x\"\")mmm");

        // Without ADMIN_PASSWORD the dashboard can be looked at, but not changed.
        var put = await host.Client.PutAsync("api/dashboard/g/ignore", new StringContent("*"));
        Assert.AreEqual(HttpStatusCode.Forbidden, put.StatusCode);
        Assert.IsEmpty(host.Catalog.Find("g@win-x64")!.Store.Ignore.Text, "nothing changed");
    }

    [TestMethod]
    public async Task Dashboard_IsProtectedByThePassword_GamesByDampfsToo()
    {
        using var host = new TestServerHost(password: "s3cret");
        host.Put("g", "Game.exe", [1, 2, 3]);
        string v1 = host.Publish("g");
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await host.Client.GetAsync("/")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await host.Client.GetAsync("api/dashboard")).StatusCode);

        using var wrong = new HttpRequestMessage(HttpMethod.Get, "api/dashboard");
        wrong.Headers.Authorization = new AuthenticationHeaderValue("Basic", Convert.ToBase64String(Encoding.UTF8.GetBytes("admin:nope")));
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await host.Client.SendAsync(wrong)).StatusCode);
        using var garbage = new HttpRequestMessage(HttpMethod.Get, "api/dashboard");
        garbage.Headers.Authorization = new AuthenticationHeaderValue("Basic", "%%%");
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await host.Client.SendAsync(garbage)).StatusCode);

        using var right = new HttpRequestMessage(HttpMethod.Get, "/");
        right.Headers.Authorization = new AuthenticationHeaderValue("Basic", Convert.ToBase64String(Encoding.UTF8.GetBytes("admin:s3cret")));
        var page = await host.Client.SendAsync(right);
        Assert.AreEqual(HttpStatusCode.OK, page.StatusCode);
        StringAssert.Contains(await page.Content.ReadAsStringAsync(), "DeveUpdater");

        // Players: with Dampf's ticket (signed in), not without.
        Assert.AreEqual(HttpStatusCode.OK, (await host.Client.GetAsync("api/apps/g")).StatusCode, "players with Dampf's ticket");
        Assert.AreEqual(HttpStatusCode.OK, (await host.Client.GetAsync($"api/apps/g/builds/{v1}/index")).StatusCode);
        using var nobody = host.Anonymous;
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await nobody.GetAsync("api/apps/g")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await nobody.GetAsync($"api/apps/g/builds/{v1}/index")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Redirect, (await nobody.GetAsync("get/g")).StatusCode, "a game's old page leads to Dampf's");
    }

    [TestMethod]
    public async Task Uploader_IsOfferedPerSystem_WithoutThePassword()
    {
        using var tools = new TestFolder();
        tools.Write("win-x64/deveupdater.exe", [1, 1]);
        tools.Write("linux-arm64/deveupdater", [3, 3, 3]);
        tools.Write("linux-x64/deveupdater", [2]);
        tools.Write("win-arm64/deveupdater", [4]); // the wrong name for Windows: not offered
        tools.Sub("osx-arm64");
        using var host = new TestServerHost(password: "s3cret", uploaderDirectory: tools.Path);

        var win = await host.Client.GetAsync("uploader/win-x64");
        Assert.AreEqual(HttpStatusCode.OK, win.StatusCode, "public, like the downloaders");
        Assert.AreEqual("deveupdater.exe", win.Content.Headers.ContentDisposition!.FileName);
        CollectionAssert.AreEqual(new byte[] { 1, 1 }, await win.Content.ReadAsByteArrayAsync());
        var arm = await host.Client.GetAsync("uploader/linux-aarch64");
        Assert.AreEqual("deveupdater", arm.Content.Headers.ContentDisposition!.FileName, "what uname -m says");
        CollectionAssert.AreEqual(new byte[] { 3, 3, 3 }, await arm.Content.ReadAsByteArrayAsync());
        CollectionAssert.AreEqual(new byte[] { 2 }, await host.Client.GetByteArrayAsync("uploader/linux-x86_64"));

        var missing = await host.Client.GetAsync("uploader/osx-arm64");
        Assert.AreEqual(HttpStatusCode.NotFound, missing.StatusCode);
        Assert.AreEqual("There is no uploader for osx-arm64; this server has it for win-x64, linux-x64, linux-arm64.", await missing.Content.ReadAsStringAsync());
        Assert.AreEqual(HttpStatusCode.NotFound, (await host.Client.GetAsync("uploader/..%2F..%2Fsecret")).StatusCode);

        // The instructions page: public, with this server's address and both downloads, and never the password.
        host.Put("lowbeam", "Game.exe", [1]);
        host.Publish("lowbeam");
        var page = await host.Client.GetAsync("uploader");
        Assert.AreEqual(HttpStatusCode.OK, page.StatusCode, "public: the link goes to whoever uploads builds");
        string html = await page.Content.ReadAsStringAsync();
        StringAssert.Contains(html, "./deveupdater upload --server http://localhost/ --app NAME --password ******");
        StringAssert.Contains(html, ".\\deveupdater.exe upload --server http://localhost/ --app NAME --password ******");
        StringAssert.Contains(html, "\"rid\":\"win-x64\",\"label\":\"Windows x64\",\"url\":\"uploader/win-x64\"");
        StringAssert.Contains(html, "\"rid\":\"linux-arm64\",\"label\":\"Linux ARM64\"");
        Assert.DoesNotContain("--app NAME --platform", html, "deveupdater works the system out itself");
        StringAssert.Contains(html, "--launch \"MyGame.exe\" --icon icon.png --name \"My Game\"", "how to give the game's program, icon and name");
        StringAssert.Contains(html, "A build for every system (strongly advised)");
        StringAssert.Contains(html, "Leave out what the game writes itself (.dupignore)", "what to leave out of a build, and how");
        StringAssert.Contains(html, "--dir Build\\Linux-ARM64");
        Assert.DoesNotContain("lowbeam", html, "which games there are is only for Dampf");
        Assert.DoesNotContain("s3cret", html);
        Assert.DoesNotContain("{{", html, "every placeholder is filled in");
        using (var noRedirects = host.Factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false }))
        {
            var slash = await noRedirects.GetAsync("uploader/");
            Assert.AreEqual(HttpStatusCode.Redirect, slash.StatusCode, "with a slash the page's relative links would point into uploader/");
            Assert.AreEqual("../uploader", slash.Headers.Location!.OriginalString);
        }

        var script = await host.Client.GetAsync("visitor.js");
        Assert.AreEqual("text/javascript", script.Content.Headers.ContentType!.MediaType);
        StringAssert.Contains(await script.Content.ReadAsStringAsync(), "function suggestDownload");

        using var request = new HttpRequestMessage(HttpMethod.Get, "api/dashboard");
        request.Headers.Authorization = new AuthenticationHeaderValue("Basic", Convert.ToBase64String(Encoding.UTF8.GetBytes("admin:s3cret")));
        var model = (await (await host.Client.SendAsync(request)).Content.ReadFromJsonAsync(ServerJsonFor.Dashboard))!;
        Assert.IsTrue(model.UploadsEnabled);
        CollectionAssert.AreEqual(
            new[] { "win-x64 Windows x64 uploader/win-x64 deveupdater.exe 2", "linux-x64 Linux x64 uploader/linux-x64 deveupdater 1", "linux-arm64 Linux ARM64 uploader/linux-arm64 deveupdater 3" },
            model.Uploaders.Select(u => $"{u.Rid} {u.Label} {u.Url} {u.FileName} {u.Size}").ToArray(),
            "x64 first, Windows before Linux");
    }

    [TestMethod]
    public async Task Uploader_WithoutTheFiles_PointsToTheReleases()
    {
        using var host = new TestServerHost();
        var response = await host.Client.GetAsync("uploader/win-x64");
        Assert.AreEqual(HttpStatusCode.NotFound, response.StatusCode);
        StringAssert.Contains(await response.Content.ReadAsStringAsync(), UploaderFiles.ReleasesUrl);
        var model = (await host.Client.GetFromJsonAsync("api/dashboard", ServerJsonFor.Dashboard))!;
        Assert.IsEmpty(model.Uploaders);
        Assert.IsFalse(model.UploadsEnabled, "no ADMIN_PASSWORD");
        string page = await host.Client.GetStringAsync("uploader");
        StringAssert.Contains(page, $"<a href=\"{UploaderFiles.ReleasesUrl}\">latest release</a>");
        Assert.DoesNotContain("uname -m", page, "no Linux download, so no command for it");

        Assert.AreEqual("linux-x64", UploaderFiles.Normalize("linux-x86_64"));
        Assert.AreEqual("linux-x64", UploaderFiles.Normalize("Linux-AMD64"));
        Assert.AreEqual("linux-arm64", UploaderFiles.Normalize("linux-aarch64"));
        Assert.AreEqual("linux-armv7l", UploaderFiles.Normalize("linux-armv7l"));
        Assert.AreEqual("win-arm64", UploaderFiles.Normalize("win-arm64"));
        Assert.AreEqual("nodash", UploaderFiles.Normalize("nodash"));
        Assert.AreEqual("deveupdater.exe", UploaderFiles.FileNameFor("win-arm64"));
        Assert.AreEqual("deveupdater", UploaderFiles.FileNameFor("linux-arm64"));
    }

    [TestMethod]
    public async Task Icons_ComeFromTheAppFolderOrTheDefault()
    {
        using var host = new TestServerHost();
        host.Put("g", "Game.exe", [1, 2, 3]);
        host.Publish("g");
        var png = await host.Client.GetAsync("icon/g");
        Assert.AreEqual("image/png", png.Content.Headers.ContentType!.MediaType, "the largest image of the default icon");
        Assert.AreEqual(HttpStatusCode.NotFound, (await host.Client.GetAsync("icon/nope")).StatusCode);
        var app = host.Catalog.Find("g@win-x64")!;
        Assert.AreEqual("default", Icons.For(app).Source, "Game.exe is not a real program");

        byte[] bmpIco = [0, 0, 1, 0, 1, 0, 16, 16, 0, 0, 1, 0, 32, 0, 4, 0, 0, 0, 22, 0, 0, 0, 1, 2, 3, 4];
        host.Data.Write("apps/g/icon.ico", bmpIco);
        Assert.AreEqual("icon.ico", Icons.For(app).Source);
        Assert.IsNull(Icons.LargestPng(bmpIco), "not a PNG image");
        Assert.AreEqual("image/x-icon", (await host.Client.GetAsync("icon/g")).Content.Headers.ContentType!.MediaType);
        Assert.IsNull(Icons.LargestPng([1, 2]));
        Assert.IsNotNull(Icons.LargestPng(Icons.Default));

        Assert.IsNull(PeIcons.Extract(host.Data["apps/g/icon.ico"]), "not a program");
        Assert.IsNull(PeIcons.Extract(host.Data["missing.exe"]));
        host.Data.Write("fake.exe", [(byte)'M', (byte)'Z', .. new byte[100]]);
        Assert.IsNull(PeIcons.Extract(host.Data["fake.exe"]), "MZ but no PE header");
    }

    [TestMethod]
    public async Task Downloaders_WithoutTheSource_SayWhy()
    {
        using var host = new TestServerHost();
        host.Put("g", "a.bin", [1]);
        host.Publish("g");

        // A game's old downloader asking for its update (Dampf): this server cannot build it, and says so; whatever the name.
        foreach (string name in new[] { "g", "nope" })
        {
            var response = await host.Client.GetAsync($"download/{name}/win-x64");
            Assert.AreEqual(HttpStatusCode.ServiceUnavailable, response.StatusCode);
            StringAssert.Contains(await response.Content.ReadAsStringAsync(), "no Dampf to hand out");
            Assert.AreEqual(HttpStatusCode.NotFound, (await host.Client.GetAsync($"api/apps/{name}/downloader/win-x64/info")).StatusCode);
        }

        Assert.AreEqual(HttpStatusCode.NotFound, (await host.Client.GetAsync("download/No%20Game!/win-x64")).StatusCode, "not a name a game can have");
        var row = (await host.Client.GetFromJsonAsync("api/dashboard", ServerJsonFor.Dashboard))!;
        Assert.IsFalse(row.DownloadersAvailable);

        // What Dampf's page asks while it shows a download that is being built; a game has no such page any more.
        var list = (await host.Client.GetFromJsonAsync("api/apps/dampf/downloaders", ServerJson.Default.ListPublicDownloader))!;
        CollectionAssert.AreEqual(Platforms.Known.Select(r => $"{r} unavailable").ToArray(), list.Select(d => $"{d.Rid} {d.State}").ToArray());
        Assert.IsNull(list[0].Progress);
        Assert.AreEqual(HttpStatusCode.NotFound, (await host.Client.GetAsync("api/apps/g/downloaders")).StatusCode);
    }

    [TestMethod]
    public void Options_AreReadFromTheEnvironment()
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["DATA_DIR"] = "/srv/data",
            ["PUBLIC_BASE_URL"] = "https://updates.example.com",
            ["SETTLE_SECONDS"] = "12.5",
            ["BLOCK_SIZE"] = "1MiB",
            ["DOWNLOADER_RIDS"] = "win-x64, linux-arm64",
        }).Build();
        var o = ServerOptions.FromConfiguration(config);
        Assert.AreEqual("/srv/data", o.DataDirectory);
        Assert.AreEqual("https://updates.example.com/", o.PublicBaseUrl!.AbsoluteUri);
        Assert.AreEqual(TimeSpan.FromSeconds(12.5), o.Settle);
        Assert.AreEqual(1 << 20, o.BlockSize);
        CollectionAssert.AreEqual(new[] { "win-x64", "linux-arm64" }, o.DownloaderRids.ToArray());
        Assert.IsNull(o.AdminPassword);

        Assert.AreEqual(65536, ServerOptions.ParseSize("64KB"));
        Assert.AreEqual(4096, ServerOptions.ParseSize("4096"));
        Assert.AreEqual(4096, ServerOptions.ParseSize("4096B"));

        using var t = new TestFolder();
        t.Write("pw.txt", "from-a-secret\n");
        var withFile = ServerOptions.FromConfiguration(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["ADMIN_PASSWORD_FILE"] = t["pw.txt"] }).Build());
        Assert.AreEqual("from-a-secret", withFile.AdminPassword);

        Assert.AreEqual("Windows x64", Dashboard.RidLabel("win-x64"));
        Assert.AreEqual("macOS ARM64", Dashboard.RidLabel("osx-arm64"));
        Assert.AreEqual("freebsd-x64", Dashboard.RidLabel("freebsd-x64"));
        Assert.AreEqual("ready", DownloaderBuilder.PublicState("ready"));
        Assert.AreEqual("building", DownloaderBuilder.PublicState("building"));
        Assert.AreEqual("waiting", DownloaderBuilder.PublicState("waiting for another build"));
        Assert.AreEqual("failed", DownloaderBuilder.PublicState("failed: error CS1234 in /src/secret/path"), "no details on the public page");
        Assert.AreEqual("unavailable", DownloaderBuilder.PublicState("not available on this server"));
        Assert.AreEqual("not built yet", DownloaderBuilder.PublicState("not built yet"));
    }
}

/// <summary>Typed JSON for the dashboard (the server's own source-generated context).</summary>
internal static class ServerJsonFor
{
    public static System.Text.Json.Serialization.Metadata.JsonTypeInfo<DashboardModel> Dashboard => ServerJson.Default.DashboardModel;
}
