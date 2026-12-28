using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using DeveUpdater.Core;
using DeveUpdater.Core.Client;
using DeveUpdater.Core.Uploading;
using DeveUpdater.Tests;
using Microsoft.Extensions.DependencyInjection;

namespace DeveUpdater.Server.Tests;

/// <summary>A game with a build per system (Windows, Windows on ARM, Linux, …): each PC gets the one for it.</summary>
[TestClass]
public sealed class PlatformTests
{
    private const string Password = "s3cret";

    /// <summary>The start of a Windows program for <paramref name="machine"/> (0x8664 x64, 0xAA64 ARM64), and some code.</summary>
    internal static byte[] WindowsProgram(ushort machine, int seed)
    {
        var bytes = TestFolder.Random(4096, seed);
        bytes[0] = (byte)'M';
        bytes[1] = (byte)'Z';
        BitConverter.GetBytes(0x80).CopyTo(bytes, 0x3C);
        "PE\0\0"u8.CopyTo(bytes.AsSpan(0x80));
        BitConverter.GetBytes(machine).CopyTo(bytes, 0x84);
        return bytes;
    }

    /// <summary>The start of a Linux program (or library) for <paramref name="machine"/> (0x3E x86-64, 0xB7 AArch64).</summary>
    internal static byte[] LinuxProgram(ushort machine, int seed)
    {
        var bytes = TestFolder.Random(4096, seed);
        "\u007fELF"u8.CopyTo(bytes);
        bytes[4] = 2; // 64-bit
        bytes[5] = 1; // little-endian
        BitConverter.GetBytes(machine).CopyTo(bytes, 18);
        return bytes;
    }

    private static BuildUploader Uploader(TestServerHost host, string app, string platform, string folder) => new(new UploadOptions
    {
        Server = host.Factory.Server.BaseAddress,
        App = app,
        Platform = platform,
        Password = Password,
        Folder = folder,
        Handler = host.Factory.Server.CreateHandler(),
        Program = null,
    })
    { PollInterval = TimeSpan.FromMilliseconds(20) };

    private static UpdateEngine Engine(TestServerHost host, string app, string? platform, string install) => new(new UpdateEngineOptions
    {
        Server = host.Factory.Server.BaseAddress,
        App = app,
        PublicKey = host.Signer.PublicKey,
        InstallDirectory = install,
        Handler = host.Factory.Server.CreateHandler(),
        MaxRangeBytes = 64 * 1024,
        Platform = platform,
    });

    private static async Task<AppInfo> Info(TestServerHost host, string url) => (await host.Client.GetFromJsonAsync(url, DeveUpdaterJson.Default.AppInfo))!;

    private static async Task<DashboardModel> Dashboard(TestServerHost host, string? password = null)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, "api/dashboard");
        if (password != null)
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Basic", Convert.ToBase64String(Encoding.UTF8.GetBytes("admin:" + password)));
        }

        using var response = await host.Client.SendAsync(request);
        return (await response.Content.ReadFromJsonAsync(ServerJsonFor.Dashboard))!;
    }

    [TestMethod]
    public async Task TheArmBuild_IsUploadedNextToTheX64One_SendingOnlyWhatDiffers()
    {
        using var host = new TestServerHost(password: Password);
        var data = TestFolder.Random(400_000, 1); // what the builds share: the game's data
        host.Put("game", "Game.exe", WindowsProgram(0x8664, 2));
        host.Put("game", "Game_Data/data.bin", data);
        string x64 = host.Publish("game");

        using var arm = new TestFolder();
        arm.Write("Game.exe", WindowsProgram(0xAA64, 3));
        arm.Write("Game_Data/data.bin", data);
        using (var dryRun = Uploader(host, "game", "win-arm64", arm.Path))
        {
            var preview = await dryRun.PreviewAsync();
            Assert.IsFalse(preview.AppExists, "Windows (ARM) has no build yet");
            Assert.AreEqual("Windows x64", preview.ComparedWith);
            Assert.IsLessThanOrEqualTo(4096, preview.NeededBytes, "only the program would be sent");
        }

        UploadStatus status;
        using (var uploader = Uploader(host, "game", "win-arm64", arm.Path))
        {
            status = await uploader.UploadAsync();
        }

        Assert.AreEqual(UploadState.Published, status.State);
        Assert.AreEqual(4096, status.NeededBytes, "the data is the x64 build's: not sent again");

        var game = host.Catalog.FindGame("game")!;
        CollectionAssert.AreEqual(new[] { "win-x64", "win-arm64" }, game.Systems.ToArray());
        CollectionAssert.AreEqual(new[] { "win-x64", "win-arm64", "linux-x64", "linux-arm64" }, game.Slots.Select(s => s.Platform).ToArray(), "a folder per system in incoming/game");
        var armBuild = game.Published[1].Store.Current!;
        Assert.AreEqual(status.Fingerprint, armBuild.Fingerprint);
        Assert.AreEqual(x64, game.Published[0].Store.Current!.Fingerprint, "the x64 build is untouched");
        StringAssert.EndsWith(Path.GetDirectoryName(armBuild.BuildDirectory), Path.Combine("apps", "game", "win-arm64", "builds"));

        // Each PC gets its build.
        var forArm = await Info(host, "api/apps/game?platform=win-arm64");
        Assert.AreEqual(armBuild.Fingerprint, forArm.Fingerprint);
        Assert.AreEqual("win-arm64", forArm.Platform);
        Assert.AreEqual("game", forArm.Name);
        Assert.AreEqual(x64, (await Info(host, "api/apps/game?platform=win-x64")).Fingerprint);
        var linux = await Info(host, "api/apps/game?platform=linux-x64");
        Assert.AreEqual("empty", linux.Status, "no build of its own: the downloader asks");
        Assert.IsNull(linux.Fingerprint);
        CollectionAssert.AreEqual(new[] { "win-x64", "win-arm64" }, linux.Systems!.ToArray(), "what it can offer instead");
        Assert.AreEqual("There is no Linux x64 build of game yet (there is one for Windows x64, Windows ARM64).", linux.Activity);
        Assert.AreEqual(x64, (await Info(host, "api/apps/game")).Fingerprint, "an older downloader, which does not say: Windows x64");
        Assert.AreEqual(x64, (await Info(host, "api/apps/game?platform=nonsense!")).Fingerprint);
        Assert.AreEqual(armBuild.Fingerprint, (await Info(host, "api/apps/game@win-arm64")).Fingerprint, "a build by its name");
        Assert.AreEqual("empty", (await Info(host, "api/apps/game@linux-x64")).Status);
        Assert.AreEqual(HttpStatusCode.NotFound, (await host.Client.GetAsync("api/apps/game@osx-arm64")).StatusCode);

        // A Windows ARM PC installs the ARM build (files of every current build are served by their id).
        using var install = new TestFolder();
        using (var engine = Engine(host, "game", "win-arm64", install.Path))
        {
            await engine.UpdateAsync();
        }

        CollectionAssert.AreEqual(File.ReadAllBytes(arm["Game.exe"]), File.ReadAllBytes(install["Game.exe"]));
        using (var engine = Engine(host, "game", "win-arm64", install.Path))
        {
            Assert.AreEqual(InstallStatus.UpToDate, (await engine.CheckAsync()).Status);
        }

        using (var engine = Engine(host, "game", "win-x64", install.Path))
        {
            Assert.AreEqual(InstallStatus.UpdateAvailable, (await engine.CheckAsync()).Status, "an x64 PC gets the x64 build");
        }

        // The dashboard: one card with both builds, and a Windows ARM downloader as well.
        var card = (await Dashboard(host, Password)).Apps.Single();
        CollectionAssert.AreEqual(new[] { "Windows x64", "Windows ARM64" }, card.Builds.Select(b => b.Label).ToArray(), "the systems that have a build");
        CollectionAssert.AreEqual(new[] { "win-x64", "linux-x64", "win-arm64" }, card.Downloaders.Select(d => d.Rid).ToArray());
        StringAssert.Contains(await host.Client.GetStringAsync("get/game"), "data-rid=\"win-arm64\"");

        // A new version of the ARM build is compared with its own previous one.
        arm.Write("Game.exe", WindowsProgram(0xAA64, 4));
        using (var uploader = Uploader(host, "game", "win-arm64", arm.Path))
        {
            var second = await uploader.UploadAsync();
            Assert.AreEqual(4096, second.NeededBytes);
        }

        Assert.AreEqual(x64, host.Catalog.FindGame("game")!.Published[0].Store.Current!.Fingerprint);
    }

    [TestMethod]
    public async Task WhatTheBuildsShare_IsStoredOnce_AlsoAfterBothGetTheSameNewData()
    {
        using var host = new TestServerHost(password: Password);
        var level = TestFolder.Random(300_000, 10);
        var data = TestFolder.Random(400_000, 11);
        host.Put("game", "Game.exe", WindowsProgram(0x8664, 12));
        host.Put("game", "Game_Data/level.bin", level);
        host.Put("game", "Game_Data/data.bin", data);
        host.Publish("game");

        // A copied-in ARM build: its copies of the shared files become links to the default build's.
        host.Put("game@win-arm64", "Game.exe", WindowsProgram(0xAA64, 13));
        host.Put("game@win-arm64", "Game_Data/level.bin", level);
        host.Put("game@win-arm64", "Game_Data/data.bin", data);
        host.Publish("game@win-arm64");
        AssertStoredOnce(host, "Game_Data/level.bin");
        AssertStoredOnce(host, "Game_Data/data.bin");

        var card = (await Dashboard(host, Password)).Apps.Single();
        Assert.AreEqual(2 * (4096 + 700_000), card.Storage!.BuildBytes, "two builds");
        Assert.AreEqual((2 * 4096) + 700_000, card.Storage.StoredBytes, "the data once, each program once");
        Assert.AreEqual(700_000, card.Storage.SavedBytes);
        Assert.IsTrue(card.Storage.Measured);
        CollectionAssert.AreEqual(new long[] { 700_000, 700_000 }, card.Builds.Select(b => b.SharedBytes).ToArray());

        // A new version of both, uploaded: the data that changed the same way in both is sent once and stored once.
        var newData = TestFolder.Random(400_000, 14);
        using var x64 = new TestFolder();
        x64.Write("Game.exe", WindowsProgram(0x8664, 12));
        x64.Write("Game_Data/level.bin", level);
        x64.Write("Game_Data/data.bin", newData);
        using (var uploader = Uploader(host, "game", "win-x64", x64.Path))
        {
            Assert.AreEqual(400_000, (await uploader.UploadAsync()).NeededBytes, "the new data");
        }

        Assert.AreEqual(300_000, (await Dashboard(host, Password)).Apps.Single().Storage!.SavedBytes, "for now only the level is the same");

        using var arm = new TestFolder();
        arm.Write("Game.exe", WindowsProgram(0xAA64, 13));
        arm.Write("Game_Data/level.bin", level);
        arm.Write("Game_Data/data.bin", newData);
        using (var uploader = Uploader(host, "game", "win-arm64", arm.Path))
        {
            Assert.AreEqual(0, (await uploader.PreviewAsync()).NeededBytes, "the server has all of it");
            var status = await uploader.UploadAsync();
            Assert.AreEqual(UploadState.Published, status.State);
            Assert.AreEqual(0, status.NeededBytes, "the new data is the default build's: not sent again");
        }

        AssertStoredOnce(host, "Game_Data/level.bin");
        AssertStoredOnce(host, "Game_Data/data.bin");
        Assert.AreEqual(700_000, (await Dashboard(host, Password)).Apps.Single().Storage!.SavedBytes);

        // And a Windows ARM PC gets exactly the ARM build.
        using var install = new TestFolder();
        using (var engine = Engine(host, "game", "win-arm64", install.Path))
        {
            await engine.UpdateAsync();
        }

        CollectionAssert.AreEqual(newData, File.ReadAllBytes(install["Game_Data/data.bin"]));
        CollectionAssert.AreEqual(File.ReadAllBytes(arm["Game.exe"]), File.ReadAllBytes(install["Game.exe"]));
    }

    /// <summary>Every build of "game" has <paramref name="path"/> as one stored file (hard links).</summary>
    private static void AssertStoredOnce(TestServerHost host, string path)
    {
        var builds = host.Catalog.FindGame("game")!.Published.Select(s => s.Store.Current!).ToList();
        var ids = builds.Select(b => FileLinks.IdentityOf(Path.Combine([b.FilesDirectory, .. path.Split('/')]))).ToList();
        Assert.HasCount(2, ids);
        Assert.IsNotNull(ids[0], "file identities can be read here");
        Assert.IsTrue(ids.All(id => id!.Value.SameAs(ids[0]!.Value)), $"{path} is stored once");
    }

    [TestMethod]
    public async Task BuildsPerSystem_CanBeCopiedIn_AndGoAwayWithTheirFolders()
    {
        using var host = new TestServerHost();
        host.Put("solo@linux-x64", "Solo.x86_64", LinuxProgram(0x3E, 1));
        host.Put("solo@linux-x64", "UnityPlayer.so", LinuxProgram(0x3E, 2));
        host.Put("solo@win-x64", "Solo.exe", WindowsProgram(0x8664, 3));
        string linux = host.Publish("solo@linux-x64");
        string windows = host.Publish("solo@win-x64");

        var game = host.Catalog.FindGame("solo")!;
        CollectionAssert.AreEqual(new string?[] { "win-x64", "linux-x64" }, game.Published.Select(s => s.Platform).ToArray());
        Assert.AreEqual("Solo.x86_64", game.Published[1].Store.Current!.Index.Launch, "the program, not the library next to it");

        Assert.AreEqual(linux, (await Info(host, "api/apps/solo?platform=linux-x64")).Fingerprint);
        Assert.AreEqual(windows, (await Info(host, "api/apps/solo?platform=win-arm64")).Fingerprint, "Windows on ARM runs the x64 build");
        Assert.AreEqual(windows, (await Info(host, "api/apps/solo")).Fingerprint, "without a default build: the Windows one");
        var none = await Info(host, "api/apps/solo?platform=linux-arm64");
        Assert.IsNull(none.Fingerprint, "a Linux ARM PC cannot run either");
        Assert.AreEqual("empty", none.Status);
        Assert.AreEqual("There is no Linux ARM64 build of solo yet (there is one for Windows x64, Linux x64).", none.Activity);

        var card = (await Dashboard(host)).Apps.Single();
        CollectionAssert.AreEqual(new[] { "Windows x64", "Linux x64" }, card.Builds.Select(b => b.Label).ToArray(), "not the systems without a build");
        Assert.AreEqual(windows, card.Fingerprint);

        // Deleting a system's folders removes that build; deleting the app's folders removes the app.
        Directory.Delete(host.Data["incoming/solo/linux-x64"], recursive: true);
        Directory.Delete(host.Data["apps/solo/linux-x64"], recursive: true);
        host.Catalog.Tick(DateTimeOffset.UtcNow);
        CollectionAssert.AreEqual(new string?[] { "win-x64" }, host.Catalog.FindGame("solo")!.Published.Select(s => s.Platform).ToArray());
        Assert.AreEqual(HttpStatusCode.Gone, (await host.Client.GetAsync($"api/apps/solo/builds/{linux}/index")).StatusCode);

        Directory.Delete(host.Data["incoming/solo"], recursive: true);
        Directory.Delete(host.Data["apps/solo"], recursive: true);
        host.Catalog.Tick(DateTimeOffset.UtcNow);
        Assert.IsNull(host.Catalog.FindGame("solo"));
        Assert.AreEqual(HttpStatusCode.NotFound, (await host.Client.GetAsync("api/apps/solo")).StatusCode);
        Assert.IsEmpty((await Dashboard(host)).Apps);
    }

    [TestMethod]
    public async Task AWindowsArmPc_WaitsForItsOwnBuild_WhileItsFirstOneIsUploaded()
    {
        using var host = new TestServerHost(password: Password);
        host.Put("game", "Game.exe", WindowsProgram(0x8664, 1));
        host.Publish("game");
        var slot = host.Catalog.GetOrAdd("game@win-arm64");
        var index = new Core.Index.BuildIndex(4096, Array.Empty<Core.Index.IndexedFile>(), null, string.Empty);
        host.Factory.Services.GetRequiredService<UploadReceiver>().Start("game@win-arm64", index.ToBytes());
        Assert.IsNotNull(slot.Upload);

        Assert.IsTrue((await Info(host, "api/apps/game?platform=win-arm64")).NewBuildComing, "its own build is on its way");
        Assert.IsFalse((await Info(host, "api/apps/game?platform=win-x64")).NewBuildComing);
    }
}
