using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using DeveUpdater.Core;
using DeveUpdater.Core.Client;
using DeveUpdater.Core.Index;
using DeveUpdater.Core.Publishing;
using DeveUpdater.Tests;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace DeveUpdater.Server.Tests;

/// <summary>Dampf (every game in one program) on the server: its sign-in, its list of games, its page and its builds.</summary>
[TestClass]
public sealed class DampfTests
{
    private static ServerClient Client(TestServerHost host) => new(host.Factory.Server.BaseAddress, Dampf.Name, "1.0.0", host.Factory.Server.CreateHandler());

    private static TestServerHost Host(string? adminPassword = null, string? dampfPassword = "choo-choo", string? uploaderPassword = null)
    {
        var host = new TestServerHost(password: adminPassword, dampfPassword: dampfPassword, uploaderPassword: uploaderPassword);
        host.Factory.Services.GetRequiredService<DampfGate>().WrongPasswordDelay = TimeSpan.Zero;
        return host;
    }

    private static HttpRequestMessage Get(string path, string? bearer = null)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, path);
        if (bearer != null)
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearer);
        }

        return request;
    }

    [TestMethod]
    public async Task SigningIn_GivesTheTicket_ForTheRightPasswordOnly()
    {
        using var host = Host();
        using var client = Client(host);
        string ticket = await client.SignInAsync("choo-choo", CancellationToken.None);
        Assert.AreEqual(Dampf.TicketFor("choo-choo"), ticket);
        Assert.AreNotEqual(Dampf.TicketFor("choo-chooo"), ticket);

        var wrong = await Assert.ThrowsExactlyAsync<WrongPasswordException>(() => client.SignInAsync("tschu-tschu", CancellationToken.None));
        StringAssert.Contains(wrong.Message, "not the password");

        var garbage = await host.Client.PostAsync("api/dampf/sign-in", new StringContent("not json", Encoding.UTF8, "application/json"));
        Assert.AreEqual(HttpStatusCode.BadRequest, garbage.StatusCode);
        var huge = await host.Client.PostAsync("api/dampf/sign-in", new StringContent($"{{\"password\":\"{new string('x', 10_000)}\"}}", Encoding.UTF8, "application/json"));
        Assert.AreEqual(HttpStatusCode.RequestEntityTooLarge, huge.StatusCode);
    }

    [TestMethod]
    public async Task Games_ShowNothing_WithoutDampfsTicket_OrTheAdminPassword()
    {
        using var host = Host(adminPassword: "s3cret");
        host.Put("hush", "Hush.exe", TestFolder.Random(5000, 3));
        string fingerprint = host.Publish("hush");
        using var anonymous = host.Anonymous;
        using var wrong = host.Anonymous;
        wrong.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", Dampf.TicketFor("not the password"));
        using var player = host.Anonymous;
        player.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", Dampf.TicketFor("choo-choo"));
        using var admin = host.Anonymous;
        admin.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Basic", Convert.ToBase64String(Encoding.UTF8.GetBytes("admin:s3cret")));

        // Not a thing about a game without the ticket: its info, build, files, icon; not even whether it exists.
        string[] about =
        [
            "api/apps/hush", "api/apps/hush?platform=linux-x64", "API/Apps/hush", $"api/apps/hush/builds/{fingerprint}/index",
            $"api/apps/hush/builds/{fingerprint}/index.sig", $"api/apps/hush/builds/{fingerprint}/files/Hush.exe", "icon/hush", "Icon/HUSH",
            "api/apps/nosuchgame", "icon/nosuchgame", "api/apps",
        ];
        foreach (string path in about)
        {
            foreach (var (client, who) in new[] { (anonymous, "nobody"), (wrong, "an old ticket") })
            {
                using var response = await client.GetAsync(path);
                Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode, $"{path} for {who}");
                Assert.IsFalse((await response.Content.ReadAsStringAsync()).Contains("hush", StringComparison.OrdinalIgnoreCase), path);
            }
        }

        using var report = await anonymous.PostAsync("api/apps/hush/sessions/abc", new StringContent("{}", Encoding.UTF8, "application/json"));
        Assert.AreEqual(HttpStatusCode.Unauthorized, report.StatusCode, "nor can anyone report a session");

        // With the ticket (Dampf, signed in) or the admin's password: all there.
        foreach (var client in new[] { player, admin })
        {
            Assert.AreEqual(fingerprint, (await client.GetFromJsonAsync("api/apps/hush", DeveUpdaterJson.Default.AppInfo))!.Fingerprint);
            Assert.AreEqual(HttpStatusCode.OK, (await client.GetAsync($"api/apps/hush/builds/{fingerprint}/index")).StatusCode);
            Assert.AreEqual(HttpStatusCode.OK, (await client.GetAsync("icon/hush")).StatusCode);
        }

        // Open to all: Dampf itself, its icon and page, the server's key; and a game's old page leads to Dampf's.
        foreach (string path in new[] { "dampf", "icon/dampf", "api/apps/dampf/downloaders", "api/key", "uploader" })
        {
            Assert.AreEqual(HttpStatusCode.OK, (await anonymous.GetAsync(path)).StatusCode, path);
        }

        Assert.IsFalse((await anonymous.GetStringAsync("uploader")).Contains("hush", StringComparison.Ordinal), "the uploader's page names no game");
        Assert.AreEqual(HttpStatusCode.NotFound, (await anonymous.GetAsync("api/apps/hush/downloaders")).StatusCode, "no downloads of a game's own downloader");
        foreach (string name in new[] { "hush", "nosuchgame" })
        {
            using var page = await anonymous.GetAsync($"get/{name}");
            Assert.AreEqual(HttpStatusCode.Redirect, page.StatusCode);
            Assert.AreEqual("../dampf", page.Headers.Location!.OriginalString, "whichever name: that says nothing about the games");
        }
    }

    [TestMethod]
    public async Task News_IsAnsweredAsSoonAsSomethingDampfShowsChanges()
    {
        using var host = Host();
        var news = host.Factory.Services.GetRequiredService<DampfNews>();
        news.MaxWait = TimeSpan.FromMilliseconds(300);
        host.Put("g", "Game.exe", [1]);
        host.Publish("g");
        news.Look(host.Catalog);
        using var nobody = host.Anonymous;
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await nobody.GetAsync("api/dampf/news")).StatusCode);

        using var client = Client(host);
        string ticket = Dampf.TicketFor("choo-choo");
        long first = (await client.WaitForNewsAsync(ticket, null, CancellationToken.None))!.Value;
        var clock = System.Diagnostics.Stopwatch.StartNew();
        Assert.AreEqual(first, await client.WaitForNewsAsync(ticket, first, CancellationToken.None), "nothing new: the same, after a while");
        Assert.IsGreaterThanOrEqualTo(250, clock.ElapsedMilliseconds, "it waited for news");
        news.Look(host.Catalog);
        Assert.AreEqual(first, news.Version, "looking again at the same: no news");

        // A new build while Dampf waits: answered at once.
        news.MaxWait = TimeSpan.FromSeconds(30);
        clock.Restart();
        var waiting = client.WaitForNewsAsync(ticket, first, CancellationToken.None);
        await Task.Delay(100);
        host.Put("g", "Game.exe", [2]);
        host.Publish("g");
        news.Look(host.Catalog);
        long second = (await waiting)!.Value;
        Assert.AreNotEqual(first, second);
        Assert.IsLessThan(10_000, clock.ElapsedMilliseconds, "not after the long wait");

        // A new name, a new icon, a new game: news too.
        foreach (Action change in new Action[]
        {
            () => host.Data.Write("apps/g/settings.json", """{ "displayName": "Gee" }"""),
            () => host.Data.Write("apps/g/icon.ico", IcoFile.From(Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mNk+M9QDwADhgGAWjR9awAAAABJRU5ErkJggg=="))!),
            () =>
            {
                host.Put("h", "Game.exe", [3]);
                host.Publish("h");
            },
        })
        {
            long before = news.Version;
            change();
            host.Catalog.ApplySettingsNow(host.Catalog.Find("g@win-x64")!);
            news.Look(host.Catalog);
            Assert.AreNotEqual(before, news.Version);
        }
    }

    [TestMethod]
    public async Task SigningIn_TooOftenWrong_MakesTheAddressWait()
    {
        using var host = Host();
        using var client = Client(host);
        for (int i = 0; i < DampfGate.MaxWrongTries; i++)
        {
            await Assert.ThrowsExactlyAsync<WrongPasswordException>(() => client.SignInAsync($"guess {i}", CancellationToken.None));
        }

        // Now even the right password waits: whoever is guessing cannot tell when they got it.
        var response = await host.Client.PostAsJsonAsync("api/dampf/sign-in", new DampfSignIn { Password = "choo-choo" }, DeveUpdaterJson.Default.DampfSignIn);
        Assert.AreEqual(HttpStatusCode.TooManyRequests, response.StatusCode);
        StringAssert.Contains(await response.Content.ReadAsStringAsync(), "Wait a minute");

        // A minute later it is fine again.
        var gate = host.Factory.Services.GetRequiredService<DampfGate>();
        gate.Clock = new LaterClock(TimeSpan.FromMinutes(2));
        Assert.AreEqual(Dampf.TicketFor("choo-choo"), await client.SignInAsync("choo-choo", CancellationToken.None));
    }

    [TestMethod]
    public async Task WithoutADampfPassword_NobodyCanSignIn()
    {
        using var host = Host(dampfPassword: null);
        using var client = Client(host);
        var e = await Assert.ThrowsExactlyAsync<UpdateException>(() => client.SignInAsync("anything", CancellationToken.None));
        StringAssert.Contains(e.Message, "DAMPF_PASSWORD");
        using var games = await host.Client.SendAsync(Get("api/dampf/games", Dampf.TicketFor("anything")));
        Assert.AreEqual(HttpStatusCode.Unauthorized, games.StatusCode);
        StringAssert.Contains(await host.Client.GetStringAsync("dampf"), "DAMPF_PASSWORD", "the page says Dampf is not switched on yet");
        using var font = await host.Client.GetAsync("dampf/slab.ttf");
        Assert.AreEqual("font/ttf", font.Content.Headers.ContentType?.MediaType, "the page's nameplate font is served");
        Assert.IsTrue((await font.Content.ReadAsByteArrayAsync()).Length > 10_000);
        Assert.IsFalse((await host.Client.GetFromJsonAsync("api/dashboard", ServerJsonFor.Dashboard))!.DampfPasswordSet);
    }

    [TestMethod]
    public async Task TheGames_AreListedForTheTicket_EachWithItsBuildForThatSystem()
    {
        using var host = Host();
        host.Put("zebra", "Zebra.exe", [1, 2, 3]);
        host.Data.Write("apps/zebra/settings.json", """{ "displayName": "A Zebra" }""");
        host.Publish("zebra");
        host.Put("tux@linux-x64", "tux", [4, 5]);
        host.Publish("tux@linux-x64");

        using (var nobody = host.Anonymous)
        {
            Assert.AreEqual(HttpStatusCode.Unauthorized, (await nobody.GetAsync("api/dampf/games")).StatusCode);
        }

        using (var wrong = await host.Client.SendAsync(Get("api/dampf/games", Dampf.TicketFor("old password"))))
        {
            Assert.AreEqual(HttpStatusCode.Unauthorized, wrong.StatusCode);
        }

        using var client = Client(host);
        var stale = await Assert.ThrowsExactlyAsync<WrongPasswordException>(() => client.GetGamesAsync(Dampf.TicketFor("old password"), "win-x64", CancellationToken.None));
        StringAssert.Contains(stale.Message, "password has changed");

        string ticket = await client.SignInAsync("choo-choo", CancellationToken.None);
        var games = await client.GetGamesAsync(ticket, "win-x64", CancellationToken.None);
        CollectionAssert.AreEqual(new[] { "zebra", "tux" }, games.Select(g => g.Name).ToArray(), "by display name: A Zebra, tux");
        Assert.AreEqual("ready", games[0].Status);
        Assert.AreEqual(3, games[0].TotalSize);
        Assert.AreEqual("empty", games[1].Status, "tux has no Windows build");
        CollectionAssert.AreEqual(new[] { "linux-x64" }, games[1].Systems!.ToArray(), "but says which systems it has a build for");
        StringAssert.Contains(games[1].Activity, "no Windows x64 build of tux");

        // Each with a fingerprint of its icon, which changes when the icon does (Dampf then fetches it again).
        string? icon = games[0].Icon;
        Assert.IsNotNull(icon);
        Assert.AreEqual(icon, (await client.GetGamesAsync(ticket, "win-x64", CancellationToken.None))[0].Icon, "the same icon, the same fingerprint");
        host.Data.Write("apps/zebra/icon.ico", IcoFile.From(Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mNk+M9QDwADhgGAWjR9awAAAABJRU5ErkJggg=="))!);
        Assert.AreNotEqual(icon, (await client.GetGamesAsync(ticket, "win-x64", CancellationToken.None))[0].Icon, "a new icon.ico: a new fingerprint");

        var onLinux = await client.GetGamesAsync(ticket, "linux-x64", CancellationToken.None);
        Assert.AreEqual("ready", onLinux.Single(g => g.Name == "tux").Status);
        Assert.AreEqual(2, onLinux.Single(g => g.Name == "tux").TotalSize);
    }

    [TestMethod]
    public async Task TheListOfAllGames_NeedsTheAdminPasswordOrDampf_AsEachGameDoes()
    {
        using var host = Host(adminPassword: "s3cret");
        host.Put("g", "Game.exe", [1, 2, 3]);
        host.Publish("g");
        using var nobody = host.Anonymous;
        var anonymous = await nobody.GetAsync("api/apps");
        Assert.AreEqual(HttpStatusCode.Unauthorized, anonymous.StatusCode);

        using var admin = Get("api/apps");
        admin.Headers.Authorization = new AuthenticationHeaderValue("Basic", Convert.ToBase64String(Encoding.UTF8.GetBytes("admin:s3cret")));
        using var asAdmin = await host.Client.SendAsync(admin);
        Assert.AreEqual(HttpStatusCode.OK, asAdmin.StatusCode);
        Assert.AreEqual("g", (await asAdmin.Content.ReadFromJsonAsync(DeveUpdaterJson.Default.ListAppInfo))!.Single().Name);

        using var asDampf = await host.Client.SendAsync(Get("api/apps", Dampf.TicketFor("choo-choo")));
        Assert.AreEqual(HttpStatusCode.OK, asDampf.StatusCode);
        using var asSomeone = await host.Client.SendAsync(Get("api/apps", Dampf.TicketFor("s3cret")));
        Assert.AreEqual(HttpStatusCode.Unauthorized, asSomeone.StatusCode, "the admin password is no Dampf ticket");

        Assert.AreEqual(HttpStatusCode.Unauthorized, (await nobody.GetAsync("api/apps/g")).StatusCode, "a game's own link needs the password too");
        Assert.AreEqual(HttpStatusCode.Redirect, (await nobody.GetAsync("get/g")).StatusCode, "its old page leads to Dampf");
    }

    [TestMethod]
    public async Task NoGameCanBeCalledDampf()
    {
        using var host = Host();
        host.Put("dampf", "Game.exe", [1]);
        host.Put("real", "Game.exe", [2]);
        host.Publish("real");
        Assert.IsNull(host.Catalog.FindGame("dampf"));
        Assert.IsNull(host.Catalog.FindGame("Dampf"));
        CollectionAssert.AreEqual(new[] { "real" }, host.Catalog.Games.Select(g => g.Name).ToArray());
        StringAssert.Contains(host.Catalog.Problems.Single(), "incoming/dampf is not published");
        Assert.IsFalse(Directory.Exists(host.Data["incoming/dampf/linux-x64"]), "no system folders are made for it");

        Assert.IsFalse(AppCatalog.IsValidSlotKey("dampf@win-x64"));
        StringAssert.Contains(AppCatalog.InvalidSlotKeyMessage("Dampf@win-x64"), "name of the Dampf app");
        Assert.ThrowsExactly<ArgumentException>(() => host.Catalog.GetOrAdd("dampf@win-x64"), "an upload cannot make it either");
        Assert.AreEqual(HttpStatusCode.NotFound, (await host.Client.GetAsync("api/apps/dampf")).StatusCode);

        var dashboard = (await host.Client.GetFromJsonAsync("api/dashboard", ServerJsonFor.Dashboard))!;
        StringAssert.Contains(dashboard.Problems!.Single(), "Dampf app");
        Assert.IsTrue(dashboard.DampfPasswordSet);
    }

    [TestMethod]
    public async Task ThePage_OffersDampfForEverySystem()
    {
        using var host = Host();
        host.Put("g", "Game.exe", [1, 2, 3]);
        host.Publish("g");
        string page = await host.Client.GetStringAsync("dampf");
        foreach (var rid in Platforms.Known)
        {
            StringAssert.Contains(page, $"href=\"download/dampf/{rid}\"");
        }

        StringAssert.Contains(page, "class=\"wheel\"", "the locomotive, whose wheels turn");
        StringAssert.Contains(page, "has no Dampf to hand out", "this test server has no prebuilt Dampf");
        Assert.IsFalse(page.Contains("{{", StringComparison.Ordinal), "every placeholder is filled in");

        var redirect = await host.Factory.CreateClient(new Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactoryClientOptions { AllowAutoRedirect = false }).GetAsync("dampf/");
        Assert.AreEqual(HttpStatusCode.Redirect, redirect.StatusCode);
        var icon = await host.Client.GetAsync("icon/dampf");
        Assert.AreEqual("image/png", icon.Content.Headers.ContentType!.MediaType);
        using var anonymous = host.Anonymous;
        var old = await anonymous.GetAsync("get/g");
        Assert.AreEqual(HttpStatusCode.Redirect, old.StatusCode, "a game's old page goes to Dampf's");
        Assert.AreEqual("../dampf", old.Headers.Location!.OriginalString);
        StringAssert.Contains(await host.Client.GetStringAsync("/"), "href=\"dampf\"", "and so does the dashboard");
    }

    [TestMethod]
    public async Task DampfDownloads_WithoutPrebuiltDampf_SayWhy()
    {
        using var host = Host();
        var response = await host.Client.GetAsync("download/dampf/win-arm64");
        Assert.AreEqual(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        StringAssert.Contains(await response.Content.ReadAsStringAsync(), "comes with the server's Docker image");
        Assert.AreEqual(HttpStatusCode.NotFound, (await host.Client.GetAsync("api/apps/dampf/downloader/win-x64/info")).StatusCode);
        var list = (await host.Client.GetFromJsonAsync("api/apps/dampf/downloaders", ServerJson.Default.ListPublicDownloader))!;
        CollectionAssert.AreEqual(
            new[] { "win-x64 Windows x64 unavailable", "win-arm64 Windows ARM64 unavailable", "linux-x64 Linux x64 unavailable", "linux-arm64 Linux ARM64 unavailable" },
            list.Select(d => $"{d.Rid} {d.Label} {d.State}").ToArray());
        Assert.AreEqual("Dampf.exe", DownloaderBuilder.FileNameFor(DownloaderBuilder.Dampf, "win-arm64"));
        Assert.AreEqual("Dampf", DownloaderBuilder.FileNameFor(DownloaderBuilder.Dampf, "linux-x64"));
        CollectionAssert.AreEqual(Icons.Dampf, DownloaderBuilder.Dampf.Icon);
    }

    [TestMethod]
    public async Task Dampf_ComesPrebuilt_AndGetsThisServersDetailsAtItsEnd()
    {
        using var prebuilt = new TestFolder();
        foreach (var rid in Platforms.Known)
        {
            prebuilt.Write($"{rid}/{DownloaderBuilder.FileNameFor(DownloaderBuilder.Dampf, rid)}", TestFolder.Random(300_000, rid.Length));
        }

        prebuilt.Write("version.txt", "9.8.7\n");
        using var host = new TestServerHost(dampfDirectory: prebuilt.Path);
        using var anonymous = host.Anonymous;

        // Every system is ready at once: nothing to compile.
        var list = (await anonymous.GetFromJsonAsync("api/apps/dampf/downloaders", ServerJson.Default.ListPublicDownloader))!;
        Assert.IsTrue(list.All(d => d.State is "ready" or "not built yet"), string.Join(", ", list.Select(d => d.State)));
        using var response = await anonymous.GetAsync("download/dampf/linux-x64");
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        Assert.AreEqual("Dampf", response.Content.Headers.ContentDisposition!.FileName);
        byte[] program = await response.Content.ReadAsByteArrayAsync();
        byte[] original = File.ReadAllBytes(prebuilt["linux-x64/Dampf"]);
        CollectionAssert.AreEqual(original, program[..original.Length], "the prebuilt program, unchanged");

        // …with this server's details at its end, where Dampf reads them.
        host.Data.Write("downloaded/Dampf", program);
        var branding = BrandingTrailer.Read(host.Data["downloaded/Dampf"])!;
        Assert.AreEqual(Dampf.Name, branding.App);
        Assert.AreEqual(host.Factory.Server.BaseAddress.AbsoluteUri, branding.ServerUrl);
        Assert.AreEqual(Convert.ToBase64String(host.Signer.PublicKey), branding.PublicKey);
        Assert.IsNull(BrandingTrailer.Read(prebuilt["linux-x64/Dampf"]), "the prebuilt one has none");

        // Signed for its self-update, with the version it was built as; and for a game's retired downloader, under its name.
        var info = (await anonymous.GetFromJsonAsync("api/apps/dampf/downloader/linux-x64/info", DeveUpdaterJson.Default.DownloaderInfo))!;
        Assert.AreEqual("9.8.7", info.Version);
        Assert.AreEqual(program.Length, info.Size);
        Assert.AreEqual(Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(program)), info.Sha256);
        Assert.IsTrue(BuildSigner.Verify(host.Signer.PublicKey, Encoding.UTF8.GetBytes(DownloaderInfo.SignedText(Dampf.Name, "linux-x64", info.Version, info.Size, info.Sha256)), Convert.FromBase64String(info.Signature)));
        var old = (await anonymous.GetFromJsonAsync("api/apps/lowbeam/downloader/linux-x64/info", DeveUpdaterJson.Default.DownloaderInfo))!;
        Assert.AreEqual(info.Sha256, old.Sha256, "the same Dampf");
        Assert.IsTrue(BuildSigner.Verify(host.Signer.PublicKey, Encoding.UTF8.GetBytes(DownloaderInfo.SignedText("lowbeam", "linux-x64", old.Version, old.Size, old.Sha256)), Convert.FromBase64String(old.Signature)));
        Assert.AreEqual("ready", (await anonymous.GetFromJsonAsync("api/apps/dampf/downloaders", ServerJson.Default.ListPublicDownloader))!.Single(d => d.Rid == "linux-x64").State);

        // Made once: the same file again. A new prebuilt Dampf (a new server version) gives a new one, and the old goes.
        CollectionAssert.AreEqual(program, await anonymous.GetByteArrayAsync("download/lowbeam/linux-x64"));
        var copies = Directory.GetDirectories(host.Data["server/dampf/linux-x64"]);
        Assert.AreEqual(1, copies.Length);
        prebuilt.Write("linux-x64/Dampf", TestFolder.Random(310_000, 99));
        prebuilt.Write("version.txt", "9.8.8");
        var newer = (await anonymous.GetFromJsonAsync("api/apps/dampf/downloader/linux-x64/info", DeveUpdaterJson.Default.DownloaderInfo))!;
        Assert.AreEqual("9.8.8", newer.Version);
        Assert.AreEqual(310_000, newer.Size - (program.Length - original.Length));
        Assert.IsFalse(Directory.Exists(copies[0]), "the older copy is removed");

        // What the server compiled before Dampf came prebuilt goes (at start).
        host.Data.Write("server/downloaders/lowbeam/win-x64/old/Lowbeam Downloader.exe", [1, 2, 3]);
        host.Factory.Services.GetRequiredService<DownloaderBuilder>().RemoveOldBuilds();
        Assert.IsFalse(Directory.Exists(host.Data["server/downloaders"]));
        Assert.AreEqual(HttpStatusCode.NotFound, (await anonymous.GetAsync("download/dampf/osx-arm64")).StatusCode);
    }

    [TestMethod]
    public void ThePasswords_AreReadFromTheEnvironmentOrAFile()
    {
        using var t = new TestFolder();
        t.Write("dampf.txt", "from-a-secret\n");
        var options = ServerOptions.FromConfiguration(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["DAMPF_PASSWORD"] = "choo" }).Build());
        Assert.AreEqual("choo", options.DampfPassword);
        Assert.IsNull(options.AdminPassword);
        var fromFile = ServerOptions.FromConfiguration(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["DAMPF_PASSWORD_FILE"] = t["dampf.txt"] }).Build());
        Assert.AreEqual("from-a-secret", fromFile.DampfPassword);
        Assert.IsNull(ServerOptions.FromConfiguration(new ConfigurationBuilder().Build()).DampfPassword);

        // A ticket stops working when the password changes.
        var gate = new DampfGate(options);
        var context = new DefaultHttpContext();
        context.Request.Headers.Authorization = "Bearer " + Dampf.TicketFor("choo");
        Assert.IsTrue(gate.IsSignedIn(context));
        Assert.IsFalse(new DampfGate(fromFile).IsSignedIn(context));
        context.Request.Headers.Authorization = "Basic " + Dampf.TicketFor("choo");
        Assert.IsFalse(gate.IsSignedIn(context));
    }

    /// <summary>The clock, moved on.</summary>
    private static AuthenticationHeaderValue Basic(string password) => new("Basic", Convert.ToBase64String(Encoding.UTF8.GetBytes("user:" + password)));

    [TestMethod]
    public async Task HiddenGames_AreForEveryDampf_ButListedOnlyWhenItAsks()
    {
        using var host = Host();
        host.Put("open", "Open.exe", TestFolder.Random(4000, 1));
        host.Publish("open");
        host.Data.Write("apps/secret/settings.json", """{ "displayName": "Secret", "hidden": true }""");
        host.Put("secret", "Secret.exe", TestFolder.Random(5000, 2));
        string fingerprint = host.Publish("secret");
        using var client = Client(host);
        string ticket = await client.SignInAsync("choo-choo", CancellationToken.None);

        // Not in the list an older Dampf gets; in the one Dampf asks for now (all=true), marked: it shows them in hidden mode.
        CollectionAssert.AreEqual(new[] { "open" }, (await client.GetGamesAsync(ticket, "win-x64", CancellationToken.None)).Select(g => g.Name).ToArray());
        var all = await client.GetGamesAsync(ticket, "win-x64", CancellationToken.None, all: true);
        CollectionAssert.AreEqual(new[] { "open", "secret" }, all.Select(g => g.Name).ToArray());
        Assert.IsTrue(all.Single(g => g.Name == "secret").Hidden);
        Assert.IsFalse(all.Single(g => g.Name == "open").Hidden);

        // Hiding is about what Dampf shows: with the Dampf password the game itself is there, so hidden mode can install it.
        foreach (string path in new[] { "api/apps/secret", $"api/apps/secret/builds/{fingerprint}/index", $"api/apps/secret/builds/{fingerprint}/files/Secret.exe", "icon/secret" })
        {
            using var response = await host.Client.SendAsync(Get(path, ticket));
            Assert.AreEqual(HttpStatusCode.OK, response.StatusCode, path);
        }

        using var nobody = host.Anonymous;
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await nobody.GetAsync("api/apps/secret")).StatusCode, "but never without it");
    }

    [TestMethod]
    public async Task ThreePasswords_TheAdminsForTheWebUi_TheUploadersForUploads_ThePlayersForDampf()
    {
        using var host = Host(adminPassword: "boss", dampfPassword: "choo-choo", uploaderPassword: "porter");
        host.Put("open", "Open.exe", TestFolder.Random(4000, 1));
        host.Publish("open");
        using var admin = host.Anonymous;
        admin.DefaultRequestHeaders.Authorization = Basic("boss");
        using var uploader = host.Anonymous;
        uploader.DefaultRequestHeaders.Authorization = Basic("porter");
        using var player = host.Anonymous;
        player.DefaultRequestHeaders.Authorization = Basic("choo-choo");

        // The web UI: only the admin.
        Assert.AreEqual(HttpStatusCode.OK, (await admin.GetAsync("api/dashboard")).StatusCode);
        Assert.AreEqual(HttpStatusCode.OK, (await admin.GetAsync("")).StatusCode);
        foreach (var other in new[] { uploader, player })
        {
            Assert.AreEqual(HttpStatusCode.Unauthorized, (await other.GetAsync("api/dashboard")).StatusCode, "the uploader's or a player's password does not open the web UI");
            Assert.AreEqual(HttpStatusCode.Unauthorized, (await other.GetAsync("")).StatusCode);
            Assert.AreEqual(HttpStatusCode.Unauthorized, (await other.PutAsync("api/dashboard/open/hidden", new StringContent("true"))).StatusCode);
        }

        // Uploads: the uploader, and the admin; not a player.
        Assert.AreEqual(HttpStatusCode.OK, (await uploader.GetAsync("api/admin/info")).StatusCode);
        Assert.AreEqual(HttpStatusCode.OK, (await admin.GetAsync("api/admin/info")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await player.GetAsync("api/admin/info")).StatusCode);

        // Whoever uploads can hide a game, but only the admin shows it again.
        static StringContent Hidden(bool hidden) => new($"{{ \"hidden\": {(hidden ? "true" : "false")} }}", Encoding.UTF8, "application/json");
        Assert.AreEqual(HttpStatusCode.OK, (await uploader.PutAsync("api/admin/apps/open/settings", Hidden(true))).StatusCode);
        Assert.IsTrue(host.Catalog.FindGame("open")!.Hidden);
        using (var refused = await uploader.PutAsync("api/admin/apps/open/settings", Hidden(false)))
        {
            Assert.AreEqual(HttpStatusCode.Forbidden, refused.StatusCode);
            StringAssert.Contains(await refused.Content.ReadAsStringAsync(), "Only the server's admin");
        }

        Assert.IsTrue(host.Catalog.FindGame("open")!.Hidden, "still hidden");
        Assert.AreEqual(HttpStatusCode.OK, (await admin.PutAsync("api/admin/apps/open/settings", Hidden(false))).StatusCode);
        Assert.IsFalse(host.Catalog.FindGame("open")!.Hidden, "the admin shows it again");
        Assert.AreEqual(HttpStatusCode.OK, (await uploader.PutAsync("api/admin/apps/open/settings", Hidden(false))).StatusCode, "(showing a game that is not hidden is no change, so no problem)");

        var dashboard = (await admin.GetFromJsonAsync("api/dashboard", ServerJsonFor.Dashboard))!;
        Assert.IsTrue(dashboard.UploadsEnabled && dashboard.UploaderPasswordSet && dashboard.DampfPasswordSet);
        Assert.IsFalse(dashboard.Problems?.Any(p => p.Contains("same", StringComparison.Ordinal)) == true, "three different passwords: nothing to warn about");
    }

    [TestMethod]
    public async Task TheSamePasswordTwice_TheDashboardWarns()
    {
        using var host = Host(adminPassword: "same", uploaderPassword: "same");
        using var admin = host.Anonymous;
        admin.DefaultRequestHeaders.Authorization = Basic("same");
        var dashboard = (await admin.GetFromJsonAsync("api/dashboard", ServerJsonFor.Dashboard))!;
        Assert.IsTrue(dashboard.Problems!.Any(p => p.Contains("ADMIN_PASSWORD and UPLOADER_PASSWORD are the same", StringComparison.Ordinal)), string.Join(" | ", dashboard.Problems!));
    }

    [TestMethod]
    public async Task WithoutAnUploaderPassword_UploadsTakeTheAdminPassword_AndWithoutEither_TheyAreOff()
    {
        using (var host = Host(adminPassword: "boss"))
        {
            using var admin = host.Anonymous;
            admin.DefaultRequestHeaders.Authorization = Basic("boss");
            Assert.AreEqual(HttpStatusCode.OK, (await admin.GetAsync("api/admin/info")).StatusCode);
            var dashboard = (await admin.GetFromJsonAsync("api/dashboard", ServerJsonFor.Dashboard))!;
            Assert.IsTrue(dashboard.UploadsEnabled);
            Assert.IsFalse(dashboard.UploaderPasswordSet, "the dashboard asks for one");
        }

        using (var host = Host(uploaderPassword: "porter"))
        {
            using var uploader = host.Anonymous;
            uploader.DefaultRequestHeaders.Authorization = Basic("porter");
            Assert.AreEqual(HttpStatusCode.OK, (await uploader.GetAsync("api/admin/info")).StatusCode, "uploads without an admin password");
            using var anyone = host.Anonymous;
            Assert.AreEqual(HttpStatusCode.Forbidden, (await anyone.PutAsync("api/dashboard/open/hidden", new StringContent("true"))).StatusCode, "no admin password: nothing changes through the web UI");
        }

        using (var host = Host())
        {
            using var anyone = host.Anonymous;
            using var off = await anyone.GetAsync("api/admin/info");
            Assert.AreEqual(HttpStatusCode.Forbidden, off.StatusCode);
            StringAssert.Contains(await off.Content.ReadAsStringAsync(), "UPLOADER_PASSWORD");
        }
    }

    [TestMethod]
    public async Task HidingAGame_InTheDashboard_TakesItOutOfPlayersLists_RightAway()
    {
        using var host = Host(adminPassword: "s3cret");
        host.Put("open", "Open.exe", TestFolder.Random(4000, 1));
        host.Publish("open");
        var news = host.Factory.Services.GetRequiredService<DampfNews>();
        news.Look(host.Catalog);
        long before = news.Version;
        using var admin = host.Anonymous;
        admin.DefaultRequestHeaders.Authorization = Basic("s3cret");
        using var client = Client(host);
        string players = await client.SignInAsync("choo-choo", CancellationToken.None);

        using (var hide = await admin.PutAsync("api/dashboard/open/hidden", new StringContent("true")))
        {
            Assert.AreEqual(HttpStatusCode.OK, hide.StatusCode);
            StringAssert.Contains(await hide.Content.ReadAsStringAsync(), "hidden from players");
        }

        Assert.IsTrue(host.Catalog.FindGame("open")!.Hidden);
        StringAssert.Contains(File.ReadAllText(Path.Combine(host.Data.Path, "apps", "open", "settings.json")), "\"hidden\": true");
        news.Look(host.Catalog);
        Assert.AreNotEqual(before, news.Version, "news: every Dampf asks for the list again at once");
        Assert.AreEqual(0, (await client.GetGamesAsync(players, "win-x64", CancellationToken.None)).Count, "out of players' lists");
        Assert.IsTrue((await client.GetGamesAsync(players, "win-x64", CancellationToken.None, all: true)).Single().Hidden, "(Dampf's hidden mode still has it)");
        Assert.IsTrue((await admin.GetFromJsonAsync("api/dashboard", ServerJsonFor.Dashboard))!.Apps.Single().Hidden);

        using (var garbage = await admin.PutAsync("api/dashboard/open/hidden", new StringContent("maybe")))
        {
            Assert.AreEqual(HttpStatusCode.BadRequest, garbage.StatusCode);
        }

        using (var show = await admin.PutAsync("api/dashboard/open/hidden", new StringContent("false")))
        {
            StringAssert.Contains(await show.Content.ReadAsStringAsync(), "Players see");
        }

        Assert.IsFalse(host.Catalog.FindGame("open")!.Hidden);
        Assert.IsFalse(File.ReadAllText(Path.Combine(host.Data.Path, "apps", "open", "settings.json")).Contains("hidden", StringComparison.Ordinal));
        Assert.AreEqual(1, (await client.GetGamesAsync(players, "win-x64", CancellationToken.None)).Count, "players see it again");
    }

    private sealed class LaterClock(TimeSpan later) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => System.GetUtcNow() + later;
    }
}
