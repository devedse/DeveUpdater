using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using DeveUpdater.Core;
using DeveUpdater.Core.Client;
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

    private static TestServerHost Host(string? adminPassword = null, string? dampfPassword = "choo-choo")
    {
        var host = new TestServerHost(password: adminPassword, dampfPassword: dampfPassword);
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

        Assert.AreEqual(HttpStatusCode.Unauthorized, (await host.Client.GetAsync("api/dampf/games")).StatusCode);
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

        var onLinux = await client.GetGamesAsync(ticket, "linux-x64", CancellationToken.None);
        Assert.AreEqual("ready", onLinux.Single(g => g.Name == "tux").Status);
        Assert.AreEqual(2, onLinux.Single(g => g.Name == "tux").TotalSize);
    }

    [TestMethod]
    public async Task TheListOfAllGames_NeedsTheAdminPasswordOrDampf_EachGameStaysPublic()
    {
        using var host = Host(adminPassword: "s3cret");
        host.Put("g", "Game.exe", [1, 2, 3]);
        host.Publish("g");
        var anonymous = await host.Client.GetAsync("api/apps");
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

        Assert.AreEqual(HttpStatusCode.OK, (await host.Client.GetAsync("api/apps/g")).StatusCode, "a game's own link needs no password");
        Assert.AreEqual(HttpStatusCode.OK, (await host.Client.GetAsync("get/g")).StatusCode);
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
        Assert.AreEqual(HttpStatusCode.NotFound, (await host.Client.GetAsync("get/dampf")).StatusCode);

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
        StringAssert.Contains(page, "cannot build Dampf", "this test server has no downloader source");
        Assert.IsFalse(page.Contains("{{", StringComparison.Ordinal), "every placeholder is filled in");

        var redirect = await host.Factory.CreateClient(new Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactoryClientOptions { AllowAutoRedirect = false }).GetAsync("dampf/");
        Assert.AreEqual(HttpStatusCode.Redirect, redirect.StatusCode);
        var icon = await host.Client.GetAsync("icon/dampf");
        Assert.AreEqual("image/png", icon.Content.Headers.ContentType!.MediaType);
        StringAssert.Contains(await host.Client.GetStringAsync("get/g"), "href=\"../dampf\"", "a game's page points to Dampf");
        StringAssert.Contains(await host.Client.GetStringAsync("/"), "href=\"dampf\"", "and so does the dashboard");
    }

    [TestMethod]
    public async Task DampfDownloads_WithoutTheSource_SayWhy_LikeAGamesDownloader()
    {
        using var host = Host();
        var response = await host.Client.GetAsync("download/dampf/win-arm64");
        Assert.AreEqual(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        StringAssert.Contains(await response.Content.ReadAsStringAsync(), "cannot build downloaders");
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
    private sealed class LaterClock(TimeSpan later) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => System.GetUtcNow() + later;
    }
}
