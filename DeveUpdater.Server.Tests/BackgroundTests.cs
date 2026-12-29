using System.Net;
using System.Net.Http.Json;
using System.Text;
using DeveUpdater.Core;
using DeveUpdater.Core.Index;
using DeveUpdater.Tests;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;

namespace DeveUpdater.Server.Tests;

[TestClass]
public sealed class BackgroundTests
{
    /// <summary>The repository root (where DeveUpdater.slnx is), for the downloader's source.</summary>
    private static string RepositoryRoot
    {
        get
        {
            for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir != null; dir = dir.Parent)
            {
                if (File.Exists(Path.Combine(dir.FullName, "DeveUpdater.slnx")))
                {
                    return dir.FullName;
                }
            }

            throw new InvalidOperationException("DeveUpdater.slnx not found above " + AppContext.BaseDirectory);
        }
    }

    private static WebApplicationFactory<Program> Host(TestFolder data, params (string Key, string Value)[] settings)
        => new WebApplicationFactory<Program>().WithWebHostBuilder(b =>
        {
            b.UseSetting("DATA_DIR", data.Path);
            b.UseSetting("SCAN_INTERVAL_SECONDS", "0.2");
            b.UseSetting("SETTLE_SECONDS", "1");
            foreach (var (key, value) in settings)
            {
                b.UseSetting(key, value);
            }
        });

    private static async Task<AppInfo> WaitForBuildAsync(HttpClient client, string app, string? notFingerprint = null)
    {
        var until = DateTime.UtcNow.AddSeconds(60);
        while (DateTime.UtcNow < until)
        {
            var response = await client.GetAsync($"api/apps/{app}");
            if (response.IsSuccessStatusCode && await response.Content.ReadFromJsonAsync(DeveUpdaterJson.Default.AppInfo) is { Fingerprint: { } f } info && f != notFingerprint)
            {
                return info;
            }

            await Task.Delay(200);
        }

        throw new TimeoutException($"{app} was not published.");
    }

    [TestMethod]
    public async Task TheWatcher_PublishesACopyOnceItHasSettled()
    {
        using var data = new TestFolder();
        using var factory = Host(data, ("RUN_WATCHER", "true"), ("DOWNLOADER_PROJECT", data["none.csproj"]));
        using var client = factory.CreateClient();
        data.Write("incoming/game/win-x64/Game.exe", TestFolder.Random(50_000, 1));
        var first = await WaitForBuildAsync(client, "game");
        Assert.AreEqual(50_000, first.TotalSize);

        data.Write("incoming/game/win-x64/Game/new.pak", TestFolder.Random(10_000, 2));
        var second = await WaitForBuildAsync(client, "game", first.Fingerprint);
        Assert.AreEqual(60_000, second.TotalSize);

        // The new build is live a moment before the watcher notes that it is done (it reads the settings in between;
        // slow under coverage), so wait for that.
        var until = DateTime.UtcNow.AddSeconds(10);
        while (second.Activity != null && DateTime.UtcNow < until)
        {
            await Task.Delay(100);
            second = (await client.GetFromJsonAsync("api/apps/game", DeveUpdaterJson.Default.AppInfo))!;
        }

        Assert.IsNull(second.Activity, "nothing left to do");
    }

    [TestMethod]
    [Timeout(600_000, CooperativeCancellation = true)]
    public async Task ADownloader_IsBuiltWithTheGamesIconAndSignedForSelfUpdate()
    {
        using var data = new TestFolder();
        using var factory = Host(
            data,
            ("RUN_WATCHER", "false"),
            ("DOWNLOADER_PROJECT", Path.Combine(RepositoryRoot, "DeveUpdater.Client", "DeveUpdater.Client.csproj")),
            ("DOWNLOADER_RIDS", "win-x64"));
        using var client = factory.CreateClient();
        var catalog = factory.Services.GetService(typeof(Core.Publishing.AppCatalog)) as Core.Publishing.AppCatalog;
        var signer = (BuildSigner)factory.Services.GetService(typeof(BuildSigner))!;
        byte[] icon = File.ReadAllBytes(Path.Combine(RepositoryRoot, "DeveUpdater.Server.Tests", "TestData", "game-icon.ico"));
        data.Write("incoming/game/win-x64/Game.exe", [1, 2, 3]);
        data.Write("apps/game/icon.ico", icon);
        data.Write("apps/game/settings.json", """{ "displayName": "Unreal Game 1" }""");
        catalog!.Tick(DateTimeOffset.UtcNow);
        catalog.Publish(catalog.Tick(DateTimeOffset.UtcNow.AddMinutes(1)).Single());

        Assert.AreEqual(HttpStatusCode.NotFound, (await client.GetAsync("download/game/osx-arm64")).StatusCode, "a system the server does not build for");
        Assert.AreEqual(HttpStatusCode.ServiceUnavailable, (await client.GetAsync("api/apps/game/downloader/win-x64/info")).StatusCode, "being built");
        var building = (await client.GetFromJsonAsync("api/apps/game/downloaders", ServerJson.Default.ListPublicDownloader))!.Single();
        Assert.AreEqual("building", building.State, "the download page shows it is being prepared");
        Assert.IsTrue(building.Progress is >= 0 and <= 0.95, $"with an estimate of how far: {building.Progress}");

        using var response = await client.GetAsync("download/game/win-x64");
        string log = Directory.EnumerateFiles(data["server"], "build.log", SearchOption.AllDirectories).Select(File.ReadAllText).FirstOrDefault() ?? string.Empty;
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode, log);
        Assert.AreEqual("Unreal Game 1 Downloader.exe", response.Content.Headers.ContentDisposition!.FileName);
        byte[] exe = await response.Content.ReadAsByteArrayAsync();
        Assert.IsGreaterThan(10_000_000, exe.Length);
        data.Write("downloaded.exe", exe);
        CollectionAssert.AreEqual(icon, PeIcons.Extract(data["downloaded.exe"]), "the downloader has the game's icon");

        var ready = (await client.GetFromJsonAsync("api/apps/game/downloaders", ServerJson.Default.ListPublicDownloader))!.Single();
        Assert.AreEqual("ready", ready.State);
        Assert.IsNull(ready.Progress);
        var info = (await client.GetFromJsonAsync("api/apps/game/downloader/win-x64/info", DeveUpdaterJson.Default.DownloaderInfo))!;
        Assert.AreEqual(exe.Length, info.Size);
        Assert.AreEqual(Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(exe)), info.Sha256);
        Assert.IsTrue(BuildSigner.Verify(signer.PublicKey, Encoding.UTF8.GetBytes(DownloaderInfo.SignedText("game", "win-x64", info.Version, info.Size, info.Sha256)), Convert.FromBase64String(info.Signature)));

        // The game's own .exe is where the icon comes from when there is no icon.ico (here: the downloader as the "game").
        File.Delete(data["apps/game/icon.ico"]);
        data.Write("incoming/game/win-x64/Game.exe", exe);
        catalog.Tick(DateTimeOffset.UtcNow.AddMinutes(2));
        catalog.Publish(catalog.Tick(DateTimeOffset.UtcNow.AddMinutes(4)).Single());
        var (fromExe, source) = Icons.For(catalog.Find("game@win-x64")!);
        Assert.AreEqual("Game.exe", source);
        CollectionAssert.AreEqual(icon, fromExe);

        var dashboard = (await client.GetFromJsonAsync("api/dashboard", ServerJson.Default.DashboardModel))!;
        Assert.AreEqual("ready", dashboard.Apps.Single().Downloaders.Single().Status, "the first build is still the current one (same icon)");
    }

    [TestMethod]
    [Timeout(600_000, CooperativeCancellation = true)]
    public async Task Dampf_IsBuiltWithItsLocomotive_AndSignedForItsSelfUpdate()
    {
        using var data = new TestFolder();
        using var factory = Host(
            data,
            ("RUN_WATCHER", "false"),
            ("DOWNLOADER_PROJECT", Path.Combine(RepositoryRoot, "DeveUpdater.Client", "DeveUpdater.Client.csproj")),
            ("DOWNLOADER_RIDS", "win-x64"));
        using var client = factory.CreateClient();
        var signer = (BuildSigner)factory.Services.GetService(typeof(BuildSigner))!;

        // Dampf is offered for every system, whatever DOWNLOADER_RIDS says (that is for the games' downloaders).
        var all = (await client.GetFromJsonAsync("api/apps/dampf/downloaders", ServerJson.Default.ListPublicDownloader))!;
        CollectionAssert.AreEqual(Core.Platforms.Known.ToArray(), all.Select(d => d.Rid).ToArray());
        Assert.AreEqual(HttpStatusCode.NotFound, (await client.GetAsync("download/dampf/osx-arm64")).StatusCode);

        using var response = await client.GetAsync("download/dampf/win-arm64");
        string log = Directory.EnumerateFiles(data["server"], "build.log", SearchOption.AllDirectories).Select(File.ReadAllText).FirstOrDefault() ?? string.Empty;
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode, log);
        Assert.AreEqual("Dampf.exe", response.Content.Headers.ContentDisposition!.FileName);
        byte[] exe = await response.Content.ReadAsByteArrayAsync();
        data.Write("Dampf.exe", exe);
        CollectionAssert.AreEqual(File.ReadAllBytes(Path.Combine(RepositoryRoot, "Assets", "dampf.ico")), PeIcons.Extract(data["Dampf.exe"]), "Dampf has its locomotive icon");
        Assert.IsTrue(Directory.Exists(data["server/downloaders/dampf/win-arm64"]));

        var info = (await client.GetFromJsonAsync("api/apps/dampf/downloader/win-arm64/info", DeveUpdaterJson.Default.DownloaderInfo))!;
        Assert.AreEqual(exe.Length, info.Size);
        Assert.AreEqual(Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(exe)), info.Sha256);
        Assert.IsTrue(BuildSigner.Verify(signer.PublicKey, Encoding.UTF8.GetBytes(DownloaderInfo.SignedText(Dampf.Name, "win-arm64", info.Version, info.Size, info.Sha256)), Convert.FromBase64String(info.Signature)),
            "signed as \"dampf\", so Dampf's self-update accepts it");
        var ready = (await client.GetFromJsonAsync("api/apps/dampf/downloaders", ServerJson.Default.ListPublicDownloader))!;
        Assert.AreEqual("ready", ready.Single(d => d.Rid == "win-arm64").State);
    }
}
