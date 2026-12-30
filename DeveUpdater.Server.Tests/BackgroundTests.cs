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

    private const string DampfPassword = "all aboard";

    /// <summary>A client signed in to Dampf (the games are only for Dampf).</summary>
    private static HttpClient SignedIn(WebApplicationFactory<Program> factory)
    {
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", Dampf.TicketFor(DampfPassword));
        return client;
    }

    private static WebApplicationFactory<Program> Host(TestFolder data, params (string Key, string Value)[] settings)
        => new WebApplicationFactory<Program>().WithWebHostBuilder(b =>
        {
            b.UseSetting("DATA_DIR", data.Path);
            b.UseSetting("DAMPF_PASSWORD", DampfPassword);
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
        using var factory = Host(data, ("RUN_WATCHER", "true"));
        using var client = SignedIn(factory);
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

    /// <summary>
    /// Publishes Dampf for Windows x64 the way the Docker image does (the same options as its "dampf" stage), so this
    /// takes a minute or two.
    /// </summary>
    private static async Task<string> PublishDampfAsync(TestFolder into)
    {
        string output = into["publish"];
        var start = new System.Diagnostics.ProcessStartInfo("dotnet") { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
        foreach (string arg in new[]
        {
            "publish", Path.Combine(RepositoryRoot, "DeveUpdater.Client", "DeveUpdater.Client.csproj"), "-c", "Release", "-r", "win-x64", "--self-contained", "--nologo",
            "-p:PublishSingleFile=true", "-p:PublishTrimmed=true", "-p:PublishReadyToRun=true", "-p:IncludeNativeLibrariesForSelfExtract=true",
            "-p:EnableCompressionInSingleFile=true", "-p:DebugType=none", "-p:Version=7.7.7", "-p:BrandingIcon=" + Path.Combine(RepositoryRoot, "Assets", "dampf.ico"), "-o", output,
        })
        {
            start.ArgumentList.Add(arg);
        }

        using var process = System.Diagnostics.Process.Start(start)!;
        var stdout = process.StandardOutput.ReadToEndAsync();
        string errors = await process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync();
        Assert.AreEqual(0, process.ExitCode, await stdout + errors);
        Directory.CreateDirectory(into["dampf/win-x64"]);
        File.Move(Path.Combine(output, "DeveUpdater.Client.exe"), into["dampf/win-x64/Dampf.exe"]);
        into.Write("dampf/version.txt", "7.7.7");
        return into["dampf"];
    }

    [TestMethod]
    [Timeout(600_000, CooperativeCancellation = true)]
    public async Task Dampf_PublishedAsInTheImage_GetsThisServersDetails_AndIsTheUpdateOfAGamesOldDownloader()
    {
        using var data = new TestFolder();
        using var build = new TestFolder();
        string dampf = await PublishDampfAsync(build);
        using var factory = Host(data, ("RUN_WATCHER", "false"), ("DAMPF_DIR", dampf));
        using var client = factory.CreateClient(); // not signed in to anything: Dampf's page, or a game's old downloader
        var catalog = factory.Services.GetService(typeof(Core.Publishing.AppCatalog)) as Core.Publishing.AppCatalog;
        var signer = (BuildSigner)factory.Services.GetService(typeof(BuildSigner))!;
        data.Write("incoming/game/win-x64/Game.exe", [1, 2, 3]);
        catalog!.Tick(DateTimeOffset.UtcNow);
        catalog.Publish(catalog.Tick(DateTimeOffset.UtcNow.AddMinutes(1)).Single());

        // Dampf, with its locomotive icon still in place after this server's details were put at its end.
        using var response = await client.GetAsync("download/dampf/win-x64");
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode, await response.Content.ReadAsStringAsync());
        Assert.AreEqual("Dampf.exe", response.Content.Headers.ContentDisposition!.FileName);
        byte[] exe = await response.Content.ReadAsByteArrayAsync();
        Assert.IsGreaterThan(10_000_000, exe.Length);
        data.Write("Dampf.exe", exe);
        CollectionAssert.AreEqual(File.ReadAllBytes(Path.Combine(RepositoryRoot, "Assets", "dampf.ico")), PeIcons.Extract(data["Dampf.exe"]), "Dampf has its locomotive icon");
        var branding = BrandingTrailer.Read(data["Dampf.exe"])!;
        Assert.AreEqual(Dampf.Name, branding.App);
        Assert.AreEqual(Convert.ToBase64String(signer.PublicKey), branding.PublicKey);
        var info = (await client.GetFromJsonAsync("api/apps/dampf/downloader/win-x64/info", DeveUpdaterJson.Default.DownloaderInfo))!;
        Assert.AreEqual("7.7.7", info.Version);
        Assert.AreEqual(Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(exe)), info.Sha256);

        // A game's old downloader asking for its update gets this Dampf, signed for the game's name (which it checks).
        var old = (await client.GetFromJsonAsync("api/apps/game/downloader/win-x64/info", DeveUpdaterJson.Default.DownloaderInfo))!;
        Assert.AreEqual(info.Sha256, old.Sha256);
        Assert.IsTrue(BuildSigner.Verify(signer.PublicKey, Encoding.UTF8.GetBytes(DownloaderInfo.SignedText("game", "win-x64", old.Version, old.Size, old.Sha256)), Convert.FromBase64String(old.Signature)));
        CollectionAssert.AreEqual(exe, await client.GetByteArrayAsync("download/game/win-x64"));
        Assert.AreEqual(HttpStatusCode.NotFound, (await client.GetAsync("api/apps/game/downloaders")).StatusCode, "no download page for a game's own downloader");

        // The game's own .exe is where its icon comes from when there is no icon.ico (here: Dampf as the "game").
        data.Write("incoming/game/win-x64/Game.exe", exe);
        catalog.Tick(DateTimeOffset.UtcNow.AddMinutes(2));
        catalog.Publish(catalog.Tick(DateTimeOffset.UtcNow.AddMinutes(4)).Single());
        var (fromExe, source) = Icons.For(catalog.Find("game@win-x64")!);
        Assert.AreEqual("Game.exe", source);
        CollectionAssert.AreEqual(File.ReadAllBytes(Path.Combine(RepositoryRoot, "Assets", "dampf.ico")), fromExe);
    }
}
