using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using DeveUpdater.Core;
using DeveUpdater.Core.Client;
using DeveUpdater.Core.Index;
using DeveUpdater.Core.Publishing;
using DeveUpdater.Core.Uploading;
using DeveUpdater.Tests;
using Microsoft.Extensions.DependencyInjection;

namespace DeveUpdater.Server.Tests;

[TestClass]
public sealed class UploadTests
{
    private const string Password = "s3cret";

    /// <summary>Counts the bytes of request bodies that go out (what an upload really sends).</summary>
    private sealed class Counting(HttpMessageHandler inner) : DelegatingHandler(inner)
    {
        private long _sent;

        public long Sent => Interlocked.Read(ref _sent);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.Method == HttpMethod.Put && request.Content != null)
            {
                Interlocked.Add(ref _sent, (await request.Content.ReadAsByteArrayAsync(cancellationToken)).Length);
            }

            return await base.SendAsync(request, cancellationToken);
        }
    }

    private static BuildUploader Uploader(TestServerHost host, string app, string folder, HttpMessageHandler? handler = null, string password = Password, bool compress = true, string? program = null) => new(new UploadOptions
    {
        Server = host.Factory.Server.BaseAddress,
        App = app,
        Platform = "win-x64",
        Password = password,
        Folder = folder,
        Handler = handler ?? host.Factory.Server.CreateHandler(),
        Compress = compress,
        Program = program,
        CheckLaunch = false, // these builds are blocks, not games
    })
    { PollInterval = TimeSpan.FromMilliseconds(20) };

    /// <summary>Text-like data: compresses well, but no two blocks are the same (like a program's code).</summary>
    private static byte[] Text(int size)
    {
        string[] words = ["Engine", "Renderer", "Shadow", "Quality", "=", "True", "False", "\n", "[/Script/", "]", "r.", "Default", "Feature", "0", "1", "2", "3", " "];
        var random = new Random(size);
        var text = new StringBuilder(size + 16);
        while (text.Length < size)
        {
            text.Append(words[random.Next(words.Length)]);
        }

        return Encoding.UTF8.GetBytes(text.ToString(0, size));
    }

    /// <summary>A PNG as far as an icon needs (its signature and size); the server keeps it as it is, in an .ico.</summary>
    private static byte[] Png(int size)
    {
        byte[] png = [0x89, (byte)'P', (byte)'N', (byte)'G', 0x0D, 0x0A, 0x1A, 0x0A, 0, 0, 0, 13, (byte)'I', (byte)'H', (byte)'D', (byte)'R', 0, 0, 0, 0, 0, 0, 0, 0, 8, 6, 0, 0, 0, 1, 2, 3, 4, .. TestFolder.Random(500, size)];
        png[19] = (byte)size;
        png[18] = (byte)(size >> 8);
        png[23] = (byte)size;
        png[22] = (byte)(size >> 8);
        return png;
    }

    [TestMethod]
    public async Task AnUpload_CanHideANewGame_BeforeAnyPlayerSeesIt_ButOnlyTheAdminShowsItAgain()
    {
        const string Uploader = "porter";
        using var host = new TestServerHost(password: Password, uploaderPassword: Uploader);
        using var build = new TestFolder();
        build.Write("Hush.exe", TestFolder.Random(5000, 4));
        var seen = new List<string>();
        BuildUploader Upload(bool hidden, string password = Uploader) => new(new UploadOptions
        {
            Server = host.Factory.Server.BaseAddress,
            App = "hush",
            Platform = "win-x64",
            Password = password,
            Folder = build.Path,
            Handler = new Watching(host.Factory.Server.CreateHandler(), async () =>
            {
                // While it uploads, players never see it (it is hidden before the first byte of the build).
                using var games = await host.Client.GetAsync("api/dampf/games");
                seen.AddRange((await games.Content.ReadFromJsonAsync(DeveUpdaterJson.Default.ListAppInfo))!.Select(g => g.Name));
            }),
            Program = null,
            Hidden = hidden,
        })
        { PollInterval = TimeSpan.FromMilliseconds(20) };

        using (var uploader = Upload(hidden: true))
        {
            await uploader.UploadAsync();
        }

        Assert.IsTrue(host.Catalog.FindGame("hush")!.Hidden);
        Assert.IsNotNull(host.Catalog.FindGame("hush")!.Main.Store.Current);
        Assert.AreEqual(0, seen.Count, "players never saw it: " + string.Join(", ", seen));
        using (var uploader = Upload(hidden: false))
        {
            var refused = await Assert.ThrowsExactlyAsync<UpdateException>(() => uploader.UploadAsync());
            StringAssert.Contains(refused.Message, "Only the server's admin");
        }

        Assert.IsTrue(host.Catalog.FindGame("hush")!.Hidden, "whoever uploads cannot show it again");
        using (var admin = Upload(hidden: false, password: Password))
        {
            await admin.UploadAsync();
        }

        Assert.IsFalse(host.Catalog.FindGame("hush")!.Hidden, "the admin can (--hidden no with the admin password)");
    }

    /// <summary>Runs <paramref name="look"/> after every request that goes through (to look at the server meanwhile).</summary>
    private sealed class Watching(HttpMessageHandler inner, Func<Task> look) : DelegatingHandler(inner)
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var response = await base.SendAsync(request, cancellationToken);
            await look();
            return response;
        }
    }

    [TestMethod]
    public async Task TheBuildsOwnDupignore_IsTheGamesIgnoreList_AndLeavesSavesSettingsAndLogsOut()
    {
        using var host = new TestServerHost(password: Password);
        using var build = new TestFolder();
        build.Write("Game.exe", [1, 2, 3]);
        build.Write("Game/Content/data.pak", TestFolder.Random(20_000, 8));
        build.Write("Game/Saved/SaveGames/slot1.sav", [9, 9]);
        build.Write("Game/Saved/Config/Windows/GameUserSettings.ini", Encoding.UTF8.GetBytes("[x]"));
        build.Write("crash.log", Encoding.UTF8.GetBytes("oops"));
        build.Write(".dupignore", Encoding.UTF8.GetBytes("# Written by the game while it runs\nSaved/\n*.log\n"));
        BuildUploader Upload(string? ignore = null) => new(new UploadOptions
        {
            Server = host.Factory.Server.BaseAddress,
            App = "saver",
            Platform = "win-x64",
            Password = Password,
            Folder = build.Path,
            Handler = host.Factory.Server.CreateHandler(),
            Program = null,
            IgnoreText = ignore,
        })
        { PollInterval = TimeSpan.FromMilliseconds(20) };

        using (var dry = Upload())
        {
            var preview = await dry.PreviewAsync();
            CollectionAssert.AreEquivalent(new[] { "Game/Saved/SaveGames/slot1.sav", "Game/Saved/Config/Windows/GameUserSettings.ini", "crash.log" },
                preview.Files.Where(f => f.Change == FileChange.Ignored).Select(f => f.Path).ToArray(), "a dry run shows what is left out");
            Assert.IsFalse(preview.Files.Any(f => f.Path == ".dupignore"), "the list itself is not part of the build");
        }

        using (var uploader = Upload())
        {
            await uploader.UploadAsync();
        }

        CollectionAssert.AreEquivalent(new[] { "Game.exe", "Game/Content/data.pak" }, host.Catalog.Find("saver@win-x64")!.Store.Current!.Index.Files.Select(f => f.Path).ToArray(),
            "the saves, the player's settings and the log are not in the build");
        using var admin = host.Anonymous;
        admin.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Basic", Convert.ToBase64String(Encoding.UTF8.GetBytes("admin:" + Password)));
        StringAssert.Contains(await admin.GetStringAsync("api/admin/apps/saver/ignore"), "Saved/", "it is the game's list now");

        // --ignore-file: another list replaces it (here only the logs: the Saved folder is in the build again).
        using (var other = Upload("*.log\n"))
        {
            await other.UploadAsync();
        }

        Assert.AreEqual("*.log\n", await admin.GetStringAsync("api/admin/apps/saver/ignore"));
        Assert.IsTrue(host.Catalog.Find("saver@win-x64")!.Store.Current!.Index.Files.Any(f => f.Path == "Game/Saved/SaveGames/slot1.sav"));
    }

    [TestMethod]
    public async Task TheProgramNameAndIcon_AreSetWhenUploading_AndAGameNobodyCanStartIsNotUploaded()
    {
        using var host = new TestServerHost(password: Password);
        using var build = new TestFolder();
        build.Write("Tichmuv.exe", [1, 2, 3]);
        build.Write("Editor.exe", [4, 5, 6]);
        build.Write("data.pck", TestFolder.Random(20_000, 5));
        BuildUploader Upload(string? launch = null, string? name = null, byte[]? icon = null, byte[]? sound = null, bool removeSound = false) => new(new UploadOptions
        {
            Server = host.Factory.Server.BaseAddress,
            App = "tichmuv",
            Platform = "win-x64",
            Password = Password,
            Folder = build.Path,
            Handler = host.Factory.Server.CreateHandler(),
            Program = null,
            Launch = launch,
            DisplayName = name,
            Icon = icon,
            Sound = sound,
            RemoveSound = removeSound,
        })
        { PollInterval = TimeSpan.FromMilliseconds(20) };

        // Two programs at the top: which one starts the game? The upload stops before sending anything, and says how to choose.
        using (var unclear = Upload())
        {
            var e = await Assert.ThrowsExactlyAsync<UpdateException>(() => unclear.UploadAsync());
            StringAssert.Contains(e.Message, "Which program starts the game?");
            StringAssert.Contains(e.Message, "Editor.exe, Tichmuv.exe");
            StringAssert.Contains(e.Message, "--launch");
            Assert.IsNull((await unclear.PreviewAsync()).Launch, "a dry run says so too");
        }

        Assert.IsNull(host.Catalog.Find("tichmuv@win-x64")?.Store.Current, "nothing was uploaded");
        using (var typo = Upload(launch: "Tichmov.exe"))
        {
            var e = await Assert.ThrowsExactlyAsync<UpdateException>(() => typo.UploadAsync());
            StringAssert.Contains(e.Message, "--launch Tichmov.exe is not a file in the build. Programs in the build: Editor.exe, Tichmuv.exe.");
        }

        // With the program, the name players see and an icon (a .png): uploaded, and all saved on the server.
        byte[] png = Png(256);
        using (var uploader = Upload(launch: "Tichmuv.exe", name: "The Legend of Tichmuv", icon: IcoFile.From(png)))
        {
            Assert.AreEqual("Tichmuv.exe", (await uploader.PreviewAsync()).Launch, "the dry run shows the program it would start");
            await uploader.UploadAsync();
            Assert.AreEqual("Tichmuv.exe", uploader.Launch);
        }

        Assert.AreEqual("Tichmuv.exe", host.Catalog.Find("tichmuv@win-x64")!.Store.Current!.Index.Launch);
        using var admin = host.Anonymous;
        admin.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Basic", Convert.ToBase64String(Encoding.UTF8.GetBytes("admin:" + Password)));
        var settings = (await admin.GetFromJsonAsync("api/admin/apps/tichmuv/settings", DeveUpdaterJson.Default.AppSettings))!;
        Assert.AreEqual("The Legend of Tichmuv", settings.DisplayName);
        Assert.AreEqual("Tichmuv.exe", settings.Platforms!["win-x64"].Launch, "for this system's build");
        CollectionAssert.AreEqual(png, await host.Client.GetByteArrayAsync("icon/tichmuv"), "Dampf shows the icon (the .png itself)");

        // The game's own sound: saved, given to Dampf (signed in) with a fingerprint in its list, and removed again.
        byte[] jingle = TestWav.Make(1.5, 44100, 2);
        using (var withSound = Upload(launch: "Tichmuv.exe", sound: jingle))
        {
            await withSound.UploadAsync();
        }

        CollectionAssert.AreEqual(jingle, await host.Client.GetByteArrayAsync("api/apps/tichmuv/sound"));
        using (var nobodyListens = host.Anonymous)
        {
            Assert.AreEqual(HttpStatusCode.Unauthorized, (await nobodyListens.GetAsync("api/apps/tichmuv/sound")).StatusCode, "only for Dampf");
        }

        var listed = (await host.Client.GetFromJsonAsync("api/dampf/games", DeveUpdaterJson.Default.ListAppInfo))!.Single(g => g.Name == "tichmuv");
        Assert.IsNotNull(listed.Sound, "the list says it has a sound (and which)");
        foreach (var (bad, why) in new[] { ("RIFF....MP3!"u8.ToArray(), "not a .wav"), (TestWav.Make(20), "too long") })
        {
            Assert.AreEqual(HttpStatusCode.BadRequest, (await admin.PutAsync("api/admin/apps/tichmuv/sound", new ByteArrayContent(bad))).StatusCode, why);
        }

        using (var quiet = Upload(launch: "Tichmuv.exe", removeSound: true))
        {
            await quiet.UploadAsync();
        }

        Assert.AreEqual(HttpStatusCode.NotFound, (await host.Client.GetAsync("api/apps/tichmuv/sound")).StatusCode);
        Assert.IsNull((await host.Client.GetFromJsonAsync("api/dampf/games", DeveUpdaterJson.Default.ListAppInfo))!.Single(g => g.Name == "tichmuv").Sound);

        // The same build again with the other program: nothing to send, but the program changes at once.
        using (var other = Upload(launch: "Editor.exe", name: "Tichmuv"))
        {
            await other.UploadAsync();
        }

        Assert.AreEqual("Editor.exe", host.Catalog.Find("tichmuv@win-x64")!.Store.Current!.Index.Launch);
        Assert.AreEqual("Tichmuv", host.Catalog.FindGame("tichmuv")!.DisplayName);

        // What the server refuses: a path out of the build, a name of two lines, something that is not an icon; and not without the password.
        foreach (var (body, why) in new[] { ("""{ "launch": "../evil.exe" }""", "out of the build"), ("""{ "launch": "C:/Windows/x.exe" }""", "a drive"), ("""{ "displayName": "a\nb" }""", "two lines"), ("""{ "launch": "x.exe", "platform": "mac" }""", "not a system") })
        {
            using var content = new StringContent(body, Encoding.UTF8, "application/json");
            Assert.AreEqual(HttpStatusCode.BadRequest, (await admin.PutAsync("api/admin/apps/tichmuv/settings", content)).StatusCode, why);
        }

        Assert.AreEqual(HttpStatusCode.BadRequest, (await admin.PutAsync("api/admin/apps/tichmuv/icon", new ByteArrayContent([1, 2, 3]))).StatusCode);
        Assert.AreEqual(HttpStatusCode.BadRequest, (await admin.PutAsync("api/admin/apps/dampf/settings", new StringContent("{}", Encoding.UTF8, "application/json"))).StatusCode, "not Dampf's");
        using var nobody = host.Anonymous;
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await nobody.PutAsync("api/admin/apps/tichmuv/icon", new ByteArrayContent(png))).StatusCode);
        host.Data.Write("apps/tichmuv/settings.json", "{ broken");
        using (var broken = Upload(name: "X"))
        {
            var e = await Assert.ThrowsExactlyAsync<UpdateException>(() => broken.UploadAsync());
            StringAssert.Contains(e.Message, "settings.json");
        }
    }

    [TestMethod]
    public async Task Upload_SendsEverythingOnce_ThenOnlyWhatChanged()
    {
        using var host = new TestServerHost(password: Password);
        using var build = new TestFolder();
        var pak = TestFolder.Random(1_000_000, 1);
        build.Write("Game.exe", Text(300_000));
        build.Write("Game/Content/Paks/pak0.pak", pak);
        build.Write("Game/Content/Paks/pak1.pak", TestFolder.Random(200_000, 2));
        build.Write("Game/old.txt", "goes away");

        var counting = new Counting(host.Factory.Server.CreateHandler());
        UploadStatus first;
        using (var uploader = Uploader(host, "upgame", build.Path, counting))
        {
            var stages = new List<UploadStage>();
            first = await uploader.UploadAsync(new Progress<UploadProgress>(p => stages.Add(p.Stage)));
        }

        Assert.AreEqual(UploadState.Published, first.State);
        Assert.AreEqual(1_500_009, first.BuildBytes);
        Assert.AreEqual(first.BuildBytes, first.NeededBytes, "a new app: everything is sent");
        Assert.IsLessThan(1_300_000, counting.Sent, "the exe (text) is sent compressed");
        var app = host.Catalog.Find("upgame@win-x64")!;
        Assert.AreEqual(first.Fingerprint, app.Store.Current!.Fingerprint);
        Assert.AreEqual("Game.exe", app.Store.Current.Index.Launch);
        CollectionAssert.AreEqual(pak, File.ReadAllBytes(BuildPaths.Combine(app.Store.Current.FilesDirectory, "Game/Content/Paks/pak0.pak")));

        // A player installs it.
        using var install = new TestFolder();
        using (var engine = host.Engine("upgame", install.Path))
        {
            await engine.UpdateAsync();
        }

        // v2: 30 KB inserted into the middle of pak0, a file deleted, a file added; pak1 and the exe unchanged.
        build.Write("Game/Content/Paks/pak0.pak", [.. pak[..500_000], .. TestFolder.Random(30_000, 3), .. pak[500_000..]]);
        File.Delete(build["Game/old.txt"]);
        build.Write("Game/new.ini", "[New]\n");
        long before = counting.Sent;
        UploadStatus second;
        using (var uploader = Uploader(host, "upgame", build.Path, counting))
        {
            second = await uploader.UploadAsync();
        }

        Assert.AreEqual(UploadState.Published, second.State);
        Assert.IsLessThan(30_000 + (3 * 64 * 1024), second.NeededBytes, $"only around the insert is needed ({second.NeededBytes} bytes)");
        Assert.IsLessThanOrEqualTo(second.NeededBytes, counting.Sent - before);
        Assert.AreEqual(second.BuildBytes - second.NeededBytes, second.ReusedBytes);
        var current = app.Store.Current!;
        Assert.AreEqual(second.Fingerprint, current.Fingerprint);
        Assert.IsNull(current.Index.Find("Game/old.txt"), "deleted locally, so not in the new build");
        Assert.IsFalse(File.Exists(BuildPaths.Combine(current.FilesDirectory, "Game/old.txt")));
        CollectionAssert.AreEqual(File.ReadAllBytes(build["Game/Content/Paks/pak1.pak"]), File.ReadAllBytes(BuildPaths.Combine(current.FilesDirectory, "Game/Content/Paks/pak1.pak")), "unchanged: linked to the previous build, which is gone now");
        Assert.AreEqual(1, Directory.GetDirectories(Path.Combine(app.Store.Directory, "builds")).Length, "the previous build was removed");
        Assert.IsFalse(Directory.Exists(Path.Combine(app.Store.Directory, "uploads", second.Id)), "the upload folder is cleaned up");

        // The player updates: the deleted file goes, the compressible exe would come compressed.
        using (var engine = host.Engine("upgame", install.Path))
        {
            var plan = await engine.UpdateAsync();
            Assert.AreEqual(2, plan.Files.Count, "pak0 and new.ini");
        }

        Assert.IsFalse(File.Exists(install["Game/old.txt"]));
        Assert.AreEqual("[New]\n", File.ReadAllText(install["Game/new.ini"]));

        // Uploading the same build again changes nothing.
        using (var uploader = Uploader(host, "upgame", build.Path))
        {
            var same = await uploader.UploadAsync();
            Assert.AreEqual(0, same.NeededBytes);
            Assert.AreEqual(current.Fingerprint, same.Fingerprint);
            StringAssert.Contains(same.Message, "identical");
        }
    }

    [TestMethod]
    public async Task CompressibleFiles_AreDownloadedCompressed()
    {
        using var host = new TestServerHost(password: Password);
        using var build = new TestFolder();
        build.Write("Game.exe", Text(2_000_000));
        build.Write("data.pak", TestFolder.Random(500_000, 4));
        using (var uploader = Uploader(host, "zipped", build.Path))
        {
            await uploader.UploadAsync();
        }

        using var install = new TestFolder();
        using var engine = host.Engine("zipped", install.Path);
        var plan = await engine.UpdateAsync();
        Assert.AreEqual(2_500_000, plan.DownloadBytes);
        CollectionAssert.AreEqual(Text(2_000_000), File.ReadAllBytes(install["Game.exe"]));
        long served = host.Factory.Services.GetRequiredService<SessionTracker>().ServedToday("zipped");
        Assert.IsLessThan(1_500_000, served, $"the exe came compressed, the random pak as is ({served} bytes on the wire for 2.5 MB)");
        Assert.IsGreaterThanOrEqualTo(500_000, served);

        // Without "?compress=br" (older downloaders): plain ranges.
        var fingerprint = host.Catalog.Find("zipped@win-x64")!.Store.Current!.Fingerprint;
        using var request = new HttpRequestMessage(HttpMethod.Get, $"api/apps/zipped/builds/{fingerprint}/files/Game.exe");
        request.Headers.Range = new RangeHeaderValue(0, 99);
        using var plain = await host.Client.SendAsync(request);
        Assert.AreEqual(HttpStatusCode.PartialContent, plain.StatusCode);
        Assert.AreEqual(100, (await plain.Content.ReadAsByteArrayAsync()).Length);
    }

    [TestMethod]
    public async Task TheUploaderInTheBuildFolder_LeavesItselfAndDownloaderStateOut()
    {
        using var host = new TestServerHost(password: Password);
        using var build = new TestFolder();
        build.Write("Game.exe", [1, 2, 3]);
        build.Write("Game/Content/a.pak", [4, 5, 6]);
        build.Write("deveupdater.exe", [7, 7, 7]);
        build.Write(".deveupdater/installed.json", "{}");
        build.Write(".deveupdater/staging/x.bin", [8]);
        using var uploader = Uploader(host, "self", build.Path, program: build["deveupdater.exe"]);
        CollectionAssert.AreEqual(new[] { ".deveupdater/installed.json", ".deveupdater/staging/x.bin", "deveupdater.exe" }, uploader.LeftOut.ToArray());
        await uploader.UploadAsync();
        var current = host.Catalog.Find("self@win-x64")!.Store.Current!;
        CollectionAssert.AreEqual(new[] { "Game.exe", "Game/Content/a.pak" }, current.Index.Files.Select(f => f.Path).ToArray());
        Assert.AreEqual("Game.exe", current.Index.Launch, "one program at the top again, so it knows what to start");

        // Builds copied into incoming/ leave the downloader's folder out as well.
        host.Put("copied", "Game.exe", [1]);
        host.Put("copied", ".deveupdater/installed.json", [2]);
        host.Publish("copied");
        Assert.AreEqual(1, host.Catalog.Find("copied@win-x64")!.Store.Current!.Index.Files.Count);
    }

    [TestMethod]
    public async Task ADryRun_SaysPerFileWhatWouldChange_AndChangesNothing()
    {
        using var host = new TestServerHost(password: Password);
        using var build = new TestFolder();
        var pak = TestFolder.Random(600_000, 11);
        build.Write("Game.exe", Text(100_000));
        build.Write("Game/Content/Paks/pak0.pak", pak);
        build.Write("Game/Content/Paks/pak1.pak", TestFolder.Random(100_000, 12));
        build.Write("Game/old.txt", "goes away");

        // A dry run for an app that does not exist yet: everything is new, and the app is not created.
        using (var uploader = Uploader(host, "drygame", build.Path))
        {
            var first = await uploader.PreviewAsync();
            Assert.IsFalse(first.AppExists);
            Assert.IsTrue(first.Files.All(f => f.Change == FileChange.New && f.TransferBytes == f.Size));
            Assert.AreEqual(first.BuildBytes, first.NeededBytes);
            Assert.AreEqual("Game.exe", first.Launch);
            Assert.IsNull(host.Catalog.Find("drygame@win-x64"), "a dry run creates nothing");
            Assert.IsFalse(Directory.Exists(Path.Combine(host.Catalog.AppsDirectory, "drygame")));
            await uploader.UploadAsync();
        }

        var app = host.Catalog.Find("drygame@win-x64")!;
        string fingerprint = app.Store.Current!.Fingerprint;

        // v2: 20 KB inserted into pak0, a file added, a file deleted, pak1 and the exe unchanged.
        build.Write("Game/Content/Paks/pak0.pak", [.. pak[..300_000], .. TestFolder.Random(20_000, 13), .. pak[300_000..]]);
        build.Write("Game/new.ini", "[New]\n");
        File.Delete(build["Game/old.txt"]);
        UploadPreview preview;
        using (var uploader = Uploader(host, "drygame", build.Path))
        {
            preview = await uploader.PreviewAsync();
        }

        var byPath = preview.Files.ToDictionary(f => f.Path);
        Assert.AreEqual(FileChange.Changed, byPath["Game/Content/Paks/pak0.pak"].Change);
        Assert.IsGreaterThanOrEqualTo(20_000, byPath["Game/Content/Paks/pak0.pak"].TransferBytes);
        Assert.IsLessThan(20_000 + (3 * 4096), byPath["Game/Content/Paks/pak0.pak"].TransferBytes, "only around the insert");
        Assert.AreEqual(620_000 - byPath["Game/Content/Paks/pak0.pak"].TransferBytes, byPath["Game/Content/Paks/pak0.pak"].ReusedBytes);
        Assert.AreEqual(new FileDifference("Game/new.ini", FileChange.New, 6, 6, 0), byPath["Game/new.ini"]);
        Assert.AreEqual(FileChange.Deleted, byPath["Game/old.txt"].Change);
        Assert.AreEqual(9, byPath["Game/old.txt"].Size, "the old size");
        Assert.AreEqual(FileChange.Unchanged, byPath["Game/Content/Paks/pak1.pak"].Change);
        Assert.AreEqual(FileChange.Unchanged, byPath["Game.exe"].Change);
        Assert.AreEqual(preview.Files.Sum(f => f.TransferBytes), preview.NeededBytes);
        Assert.AreEqual("Game/Content/Paks/pak0.pak", preview.Files[0].Path, "the largest transfer first");
        Assert.IsFalse(preview.Identical);
        Assert.AreEqual(fingerprint, preview.CurrentFingerprint);

        // Nothing changed on the server: same build, no upload, nobody told to wait.
        Assert.AreEqual(fingerprint, app.Store.Current!.Fingerprint);
        Assert.IsNull(app.Upload);
        Assert.IsFalse((await host.Client.GetFromJsonAsync("api/apps/drygame", DeveUpdaterJson.Default.AppInfo))!.NewBuildComing);

        // The real upload sends what the dry run said, and a dry run of the same build says "identical".
        using (var uploader = Uploader(host, "drygame", build.Path))
        {
            var done = await uploader.UploadAsync();
            Assert.AreEqual(preview.NeededBytes, done.NeededBytes);
            var again = await uploader.PreviewAsync();
            Assert.IsTrue(again.Identical);
            Assert.AreEqual(0, again.NeededBytes);
        }
    }

    [TestMethod]
    public async Task TheIgnoreList_LeavesFilesOutOfBuilds_AndIsEditedInTheDashboard()
    {
        using var host = new TestServerHost(password: Password);
        var auth = new AuthenticationHeaderValue("Basic", Convert.ToBase64String(Encoding.UTF8.GetBytes("admin:" + Password)));
        var client = host.Factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = auth;

        // A build copied into incoming/ that contains what the game wrote when it ran from the package folder.
        host.Put("ig", "Game.exe", [1, 2, 3]);
        host.Put("ig", "Game/Content/Paks/a.pak", TestFolder.Random(20_000, 21));
        host.Put("ig", "Game/Saved/Logs/Game.log", Encoding.UTF8.GetBytes("log"));
        host.Put("ig", "Game/Saved/Config/Windows/GameUserSettings.ini", Encoding.UTF8.GetBytes("[x]"));
        string first = host.Publish("ig");
        var app = host.Catalog.Find("ig@win-x64")!;
        Assert.AreEqual(4, app.Store.Current!.Index.Files.Count);

        // Saving the list in the dashboard applies it to the current build right away.
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await host.Client.PutAsync("api/dashboard/ig/ignore", new StringContent("Saved/"))).StatusCode, "the dashboard's password");
        var save = await client.PutAsync("api/dashboard/ig/ignore", new StringContent("# the game's own files\r\nSaved/\r\n"));
        Assert.AreEqual(HttpStatusCode.OK, save.StatusCode);
        StringAssert.Contains(await save.Content.ReadAsStringAsync(), "2 files");
        Assert.AreEqual("# the game's own files\nSaved/\n", File.ReadAllText(app.Store.IgnorePath), "kept in .dupignore");
        Assert.AreEqual("# the game's own files\nSaved/\n", await client.GetStringAsync("api/dashboard/ig/ignore"));
        CollectionAssert.AreEqual(new[] { "Game.exe", "Game/Content/Paks/a.pak" }, app.Store.Current!.Index.Files.Select(f => f.Path).ToArray());
        Assert.AreNotEqual(first, app.Store.Current.Fingerprint);
        Assert.AreEqual("# the game's own files\nSaved/\n", (await host.Client.GetFromJsonAsync("api/apps/ig", DeveUpdaterJson.Default.AppInfo))!.Ignore, "downloaders learn which files to leave alone");
        var row = (await client.GetFromJsonAsync("api/dashboard", ServerJson.Default.DashboardModel))!.Apps.Single(a => a.Name == "ig");
        Assert.AreEqual(1, row.IgnoreRules);

        // incoming/ is not published again because of the new list, and logs written there are no change.
        Assert.AreEqual(0, host.Catalog.Tick(DateTimeOffset.UtcNow.AddDays(1)).Count);
        host.Put("ig", "Game/Saved/Logs/Game-2.log", Encoding.UTF8.GetBytes("another log"));
        Assert.AreEqual(0, host.Catalog.Tick(DateTimeOffset.UtcNow.AddDays(2)).Count);
        Assert.AreEqual(0, host.Catalog.Tick(DateTimeOffset.UtcNow.AddDays(3)).Count);

        // Uploads leave them out too: the uploader does not even read them, and a dry run lists them.
        using var build = new TestFolder();
        build.Write("Game.exe", [1, 2, 3]);
        build.Write("Game/Content/Paks/a.pak", TestFolder.Random(20_000, 22));
        build.Write("Game/Saved/Logs/Game.log", "log");
        using (var uploader = Uploader(host, "ig", build.Path))
        {
            var preview = await uploader.PreviewAsync();
            Assert.AreEqual(FileChange.Ignored, preview.Files.Single(f => f.Path == "Game/Saved/Logs/Game.log").Change);
            Assert.AreEqual(1, uploader.Ignored.Count);
            await uploader.UploadAsync();
        }

        Assert.IsNull(app.Store.Current!.Index.Find("Game/Saved/Logs/Game.log"));

        // An older uploader that sends them anyway: the server leaves them out itself.
        var index = new BuildIndex(4096, BuildIndexer.HashFolder(build.Path, null, 4096));
        var raw = (await (await client.PostAsync("api/admin/apps/ig@win-x64/uploads/preview", new ByteArrayContent(index.ToBytes()))).Content.ReadFromJsonAsync(DeveUpdaterJson.Default.UploadPreview))!;
        Assert.AreEqual(FileChange.Ignored, raw.Files.Single(f => f.Path == "Game/Saved/Logs/Game.log").Change);
        Assert.IsTrue(raw.Identical, "without the ignored file it is the current build");

        // An empty list removes the file.
        await client.PutAsync("api/dashboard/ig/ignore", new StringContent("  "));
        Assert.IsFalse(File.Exists(app.Store.IgnorePath));
        Assert.AreEqual(HttpStatusCode.NotFound, (await client.GetAsync("api/dashboard/nope/ignore")).StatusCode);
        Assert.AreEqual(HttpStatusCode.NotFound, (await client.PutAsync("api/dashboard/nope/ignore", new StringContent("x"))).StatusCode);
    }

    [TestMethod]
    public async Task Uploads_NeedThePassword()
    {
        using var open = new TestServerHost();
        using var build = new TestFolder();
        build.Write("a.bin", [1, 2, 3]);
        using (var uploader = Uploader(open, "g", build.Path))
        {
            StringAssert.Contains((await Assert.ThrowsExactlyAsync<UpdateException>(() => uploader.UploadAsync())).Message, "switched off");
        }

        using var closed = new TestServerHost(password: Password);
        using (var uploader = Uploader(closed, "g", build.Path, password: "wrong"))
        {
            StringAssert.Contains((await Assert.ThrowsExactlyAsync<UpdateException>(() => uploader.UploadAsync())).Message, "password");
        }

        using (var uploader = Uploader(closed, "bad name", build.Path))
        {
            StringAssert.Contains((await Assert.ThrowsExactlyAsync<UpdateException>(() => uploader.UploadAsync())).Message, "not a valid app name");
        }

        Assert.AreEqual(HttpStatusCode.Unauthorized, (await closed.Client.GetAsync("api/admin/info")).StatusCode);
    }

    [TestMethod]
    public async Task AnUploadInProgress_MakesDownloadersWait_AndIsResumed()
    {
        using var host = new TestServerHost(password: Password);
        using var build = new TestFolder();
        build.Write("big.pak", TestFolder.Random(2_000_000, 5));
        var client = host.Factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Basic", Convert.ToBase64String(Encoding.UTF8.GetBytes("admin:" + Password)));

        // Start by hand: send the list and part of the blocks, then stop.
        var info = (await client.GetFromJsonAsync("api/admin/info", DeveUpdaterJson.Default.ServerInfo))!;
        Assert.AreEqual(4096, info.BlockSize);
        var index = new BuildIndex(info.BlockSize, BuildIndexer.HashFolder(build.Path, null, info.BlockSize));
        var start = await client.PostAsync("api/admin/apps/resumed@win-x64/uploads", new ByteArrayContent(index.ToBytes()));
        var status = (await start.Content.ReadFromJsonAsync(DeveUpdaterJson.Default.UploadStatus))!;
        Assert.AreEqual(UploadState.Receiving, status.State);
        Assert.AreEqual(2_000_000, status.NeededBytes);
        var range = status.Missing.Single();
        int half = range.Count / 2;
        byte[] data = BlockCompression.ReadBlocks(build.Path, index.Find(range.Path)!, info.BlockSize, range.First, half);
        Assert.AreEqual(HttpStatusCode.NoContent, (await client.PutAsync($"api/admin/apps/resumed@win-x64/uploads/{status.Id}/files/{range.File}/blocks/{range.First}", new ByteArrayContent(data))).StatusCode);

        // Meanwhile: players are told a new build is coming, and the dashboard shows the upload.
        var appInfo = (await host.Client.GetFromJsonAsync("api/apps/resumed", DeveUpdaterJson.Default.AppInfo))!;
        Assert.IsTrue(appInfo.NewBuildComing);
        Assert.IsGreaterThan(0.3, appInfo.NewBuildProgress!.Value);
        StringAssert.Contains(appInfo.Activity, "Receiving a new build by upload");
        var row = (await client.GetFromJsonAsync("api/dashboard", ServerJson.Default.DashboardModel))!.Apps.Single(a => a.Name == "resumed");
        Assert.AreEqual("Uploading", row.Activity);
        Assert.IsNotNull(row.PublishProgress);

        // Wrong requests are refused without harm.
        Assert.AreEqual(HttpStatusCode.BadRequest, (await client.PutAsync($"api/admin/apps/resumed@win-x64/uploads/{status.Id}/files/0/blocks/{half + 1}", new ByteArrayContent(new byte[4096]))).StatusCode, "a block that does not match its hash");
        Assert.AreEqual(HttpStatusCode.BadRequest, (await client.PutAsync($"api/admin/apps/resumed@win-x64/uploads/{status.Id}/files/9/blocks/0", new ByteArrayContent([1]))).StatusCode, "no such file");
        Assert.AreEqual(HttpStatusCode.NotFound, (await client.PutAsync("api/admin/apps/resumed@win-x64/uploads/nope/files/0/blocks/0", new ByteArrayContent([1]))).StatusCode);
        Assert.AreEqual(HttpStatusCode.BadRequest, (await client.PostAsync("api/admin/apps/resumed@win-x64/uploads", new ByteArrayContent([1, 2, 3]))).StatusCode, "not a file list");
        var early = (await (await client.PostAsync($"api/admin/apps/resumed@win-x64/uploads/{status.Id}/finish", null)).Content.ReadFromJsonAsync(DeveUpdaterJson.Default.UploadStatus))!;
        Assert.AreEqual(UploadState.Receiving, early.State, "finishing with blocks missing only says what is missing");

        // Running the uploader resumes: only the rest is sent.
        var counting = new Counting(host.Factory.Server.CreateHandler());
        using (var uploader = Uploader(host, "resumed", build.Path, counting, compress: false))
        {
            var done = await uploader.UploadAsync();
            Assert.AreEqual(UploadState.Published, done.State);
        }

        Assert.IsLessThan(1_200_000, counting.Sent, $"only the missing half was sent ({counting.Sent} bytes)");
        Assert.IsFalse((await host.Client.GetFromJsonAsync("api/apps/resumed", DeveUpdaterJson.Default.AppInfo))!.NewBuildComing);
    }

    [TestMethod]
    public async Task AnUploadedBuild_IsNotReplacedByAnOlderCopyInIncoming()
    {
        using var host = new TestServerHost(password: Password);
        host.Put("both", "Game.exe", [1, 2, 3]);
        string fromIncoming = host.Publish("both");
        using var build = new TestFolder();
        build.Write("Game.exe", [4, 5, 6]);

        // While an upload runs, incoming/ is left alone.
        var receiver = host.Factory.Services.GetRequiredService<UploadReceiver>();
        var session = receiver.Start("both@win-x64", new BuildIndex(4096, BuildIndexer.HashFolder(build.Path, null, 4096)).ToBytes());
        host.Put("both", "extra.txt", Encoding.UTF8.GetBytes("copied during the upload"));
        Assert.AreEqual(0, host.Catalog.Tick(DateTimeOffset.UtcNow.AddDays(1)).Count);
        receiver.Cancel(session);
        File.Delete(host.Data["incoming/both/win-x64/extra.txt"]);
        Assert.IsFalse(Directory.Exists(session.Directory), "set aside");
        Assert.IsTrue(Directory.Exists(Path.Combine(host.Catalog.Find("both@win-x64")!.Store.Directory, "uploads", "interrupted", session.Id)));

        using (var uploader = Uploader(host, "both", build.Path))
        {
            var done = await uploader.UploadAsync();
            Assert.AreNotEqual(fromIncoming, done.Fingerprint);
        }

        Assert.AreEqual(0, host.Catalog.Tick(DateTimeOffset.UtcNow.AddDays(2)).Count, "incoming/ (the old build) is not published over the upload");
        CollectionAssert.AreEqual(new byte[] { 4, 5, 6 }, File.ReadAllBytes(BuildPaths.Combine(host.Catalog.Find("both@win-x64")!.Store.Current!.FilesDirectory, "Game.exe")));
    }

    [TestMethod]
    public void IdleUploads_AreSetAside()
    {
        using var host = new TestServerHost(password: Password);
        var receiver = new UploadReceiver(host.Catalog, host.Signer) { IdleTimeout = TimeSpan.FromMinutes(1) };
        using var build = new TestFolder();
        build.Write("a.bin", TestFolder.Random(10_000, 6));
        var session = receiver.Start("idle@win-x64", new BuildIndex(4096, BuildIndexer.HashFolder(build.Path, null, 4096)).ToBytes());
        receiver.ExpireIdle(DateTimeOffset.UtcNow);
        Assert.AreEqual(UploadState.Receiving, session.State);
        receiver.ExpireIdle(DateTimeOffset.UtcNow.AddMinutes(5));
        Assert.AreEqual(UploadState.Failed, session.State);
        Assert.IsNull(host.Catalog.Find("idle@win-x64")!.Upload);
        StringAssert.Contains(host.Catalog.Find("idle@win-x64")!.ActivityText, "did not finish");
    }

    [TestMethod]
    public void Compression_IsUsedWhereItPays()
    {
        using var t = new TestFolder();
        t.Write("text.ini", Text(200_000));
        t.Write("random.pak", TestFolder.Random(200_000, 7));
        t.Write("tiny", [1]);
        Assert.IsTrue(BlockCompression.IsWorthCompressing(t["text.ini"], 4096, System.IO.Compression.CompressionLevel.Fastest));
        Assert.IsFalse(BlockCompression.IsWorthCompressing(t["random.pak"], 4096, System.IO.Compression.CompressionLevel.Fastest));
        Assert.IsFalse(BlockCompression.IsWorthCompressing(t["tiny"], 4096, System.IO.Compression.CompressionLevel.Fastest));
        Assert.IsFalse(BlockCompression.IsWorthCompressing(t["missing"], 4096, System.IO.Compression.CompressionLevel.Fastest));
        var data = Text(50_000);
        using var back = BlockCompression.Decompress(new MemoryStream(BlockCompression.Compress(data, System.IO.Compression.CompressionLevel.Optimal)));
        using var result = new MemoryStream();
        back.CopyTo(result);
        CollectionAssert.AreEqual(data, result.ToArray());

        Assert.IsTrue(FileLinks.LinkOrCopy(t["text.ini"], t["linked/text.ini"]) || OperatingSystem.IsWindows());
        File.Delete(t["text.ini"]);
        CollectionAssert.AreEqual(Text(200_000), File.ReadAllBytes(t["linked/text.ini"]), "a link keeps the data when the original goes");
    }
}
