using System.Net;
using DeveUpdater.Core.Client;
using DeveUpdater.Core.Index;
using DeveUpdater.Core.Publishing;

namespace DeveUpdater.Core.Tests;

using DeveUpdater.Tests;

/// <summary>A server (catalog + fake HTTP) and a player's install folder, for whole updates.</summary>
internal sealed class World : IDisposable
{
    public const int Block = 4096;
    private DateTimeOffset _now = new(2026, 11, 27, 12, 0, 0, TimeSpan.Zero);

    public World()
    {
        Signer = BuildSigner.Create();
        Catalog = new AppCatalog(T.Path, TimeSpan.FromSeconds(60), Block, Signer);
        T.Sub("incoming/game");
        Catalog.Tick(_now);
        Server = new FakeServer(Catalog);
    }

    public TestFolder T { get; } = new();

    public BuildSigner Signer { get; }

    public AppCatalog Catalog { get; }

    public FakeServer Server { get; }

    public string Install => T["install"];

    public string Incoming(string path) => T["incoming/game/win-x64/" + path];

    public void Put(string path, byte[] data) => T.Write("incoming/game/win-x64/" + path, data);

    public void Put(string path, string text) => T.Write("incoming/game/win-x64/" + path, text);

    public void Remove(string path) => File.Delete(Incoming(path));

    /// <summary>Publishes incoming/game as it is now; returns the new fingerprint.</summary>
    public string Publish()
    {
        _now = _now.AddMinutes(10);
        Catalog.Tick(_now);
        var app = Catalog.Tick(_now.AddMinutes(2)).Single();
        var outcome = Catalog.Publish(app);
        Assert.IsTrue(outcome is PublishOutcome.Published or PublishOutcome.Unchanged, outcome.ToString());
        return app.Store.Current!.Fingerprint;
    }

    public PublishedBuild Current => Catalog.Find("game@win-x64")!.Store.Current!;

    public UpdateEngine Engine(byte[]? publicKey = null, int maxRange = 64 * 1024) => new(new UpdateEngineOptions
    {
        Server = FakeServer.Address,
        App = "game",
        PublicKey = publicKey ?? Signer.PublicKey,
        InstallDirectory = Install,
        Handler = Server,
        Threads = 2,
        MaxRangeBytes = maxRange,
        ClientVersion = "1.0.7",
    });

    /// <summary>Every file of the current build is in the install folder with exactly the same bytes.</summary>
    public void AssertInstalled()
    {
        foreach (var file in Current.Index.Files)
        {
            string installed = BuildPaths.Combine(Install, file.Path);
            Assert.IsTrue(File.Exists(installed), file.Path);
            CollectionAssert.AreEqual(File.ReadAllBytes(BuildPaths.Combine(Current.FilesDirectory, file.Path)), File.ReadAllBytes(installed), file.Path);
        }
    }

    public void Dispose()
    {
        Signer.Dispose();
        T.Dispose();
    }
}

[TestClass]
public sealed class EngineTests
{
    [TestMethod]
    public async Task FreshInstall_DownloadsEverything()
    {
        using var w = new World();
        w.Put("Game.exe", TestFolder.Random(70_000, 1));
        w.Put("Game/Content/Paks/pak0.pak", TestFolder.Random(300_000, 2));
        w.Put("Game/empty.txt", []);
        string fingerprint = w.Publish();
        using var engine = w.Engine();

        var check = await engine.CheckAsync();
        Assert.AreEqual(InstallStatus.NotInstalled, check.Status);
        Assert.AreEqual(370_000, check.App.TotalSize);

        var progress = new List<UpdateProgress>();
        var plan = await engine.UpdateAsync(progress: new SyncProgress(progress));
        w.AssertInstalled();
        Assert.AreEqual(370_000, plan.DownloadBytes);
        Assert.AreEqual(0, plan.LocalBytes);
        Assert.AreEqual(370_000, w.Server.BytesServed);
        StringAssert.Contains(plan.Summary, "370 KB to download");
        Assert.AreEqual(fingerprint, engine.State.Fingerprint);
        Assert.AreEqual("Game.exe", engine.State.Launch);
        Assert.AreEqual(3, engine.State.Files.Count);
        Assert.AreEqual(InstallStatus.UpToDate, (await engine.CheckAsync()).Status);
        Assert.IsFalse(Directory.Exists(engine.StagingDirectory), "staging is cleaned up");
        CollectionAssert.IsSubsetOf(new[] { UpdateStage.Checking, UpdateStage.Downloading, UpdateStage.Installing }, progress.Select(p => p.Stage).Distinct().ToList());
        Assert.AreEqual(1.0, progress.Where(p => p.Stage == UpdateStage.Downloading).Max(p => p.Fraction));

        var reports = w.Server.Reports.ToList();
        Assert.AreEqual("done", reports[^1].State);
        Assert.AreEqual(370_000, reports[^1].BytesDownloaded);
        Assert.AreEqual("1.0.7", reports[^1].ClientVersion);
        Assert.IsNull(reports[^1].FromFingerprint);
        Assert.IsTrue(reports.Any(r => r.State == "downloading"));
    }

    [TestMethod]
    public async Task Update_DownloadsOnlyWhatChanged()
    {
        using var w = new World();
        var big = TestFolder.Random(2 << 20, 3);
        var moved = TestFolder.Random(90_000, 4);
        w.Put("Game.exe", TestFolder.Random(50_000, 5));
        w.Put("Game/Paks/big.pak", big);
        w.Put("Game/Old/moved.bin", moved);
        w.Put("Game/Gone/deleted.bin", TestFolder.Random(30_000, 6));
        string v1 = w.Publish();
        using var engine = w.Engine();
        await engine.UpdateAsync();
        w.T.Write("install/Game/Saved/save.sav", "the player's save");
        w.T.Write("install/Game/Gone/mod.txt", "a file the player added next to a deleted one");

        // v2: scattered edits, an insert that shifts the rest of the file, an append, a moved file, a deleted file, a new file.
        var rng = new Random(7);
        var changed = new List<byte>(big);
        for (int i = 0; i < 8; i++)
        {
            int at = rng.Next(0, changed.Count - 5000);
            for (int k = 0; k < 3000; k++)
            {
                changed[at + k] ^= 0x5A;
            }
        }

        changed.InsertRange(700_000, TestFolder.Random(40_000, 8));
        changed.AddRange(TestFolder.Random(100_000, 9));
        w.Put("Game/Paks/big.pak", changed.ToArray());
        w.Remove("Game/Old/moved.bin");
        w.Put("Game/New/moved-here.bin", moved);
        w.Remove("Game/Gone/deleted.bin");
        w.Put("Game/new.ini", "[Settings]\nNew=1\n");
        string v2 = w.Publish();
        Assert.AreNotEqual(v1, v2);

        Assert.AreEqual(InstallStatus.UpdateAvailable, (await engine.CheckAsync()).Status);
        long servedBefore = w.Server.BytesServed;
        var plan = await engine.PrepareAsync();
        Assert.AreEqual(3, plan.Files.Count, "big.pak, moved-here.bin and new.ini; Game.exe is unchanged");
        CollectionAssert.AreEquivalent(new[] { "Game/Gone/deleted.bin", "Game/Old/moved.bin" }, plan.Deletes.ToList());
        await engine.ApplyAsync(plan);
        w.AssertInstalled();

        long newBytes = (8 * 3000) + 40_000 + 100_000 + 17;
        long downloaded = w.Server.BytesServed - servedBefore;
        Assert.AreEqual(plan.DownloadBytes, downloaded);
        Assert.IsLessThan(newBytes + (20 * World.Block), downloaded, $"downloaded {downloaded} for {newBytes} new bytes");
        Assert.IsGreaterThanOrEqualTo(newBytes, downloaded);
        Assert.AreEqual("the player's save", File.ReadAllText(w.T["install/Game/Saved/save.sav"]), "files the player made are left alone");
        Assert.IsTrue(File.Exists(w.T["install/Game/Gone/mod.txt"]));
        Assert.IsFalse(File.Exists(w.T["install/Game/Gone/deleted.bin"]));
        Assert.IsFalse(Directory.Exists(w.T["install/Game/Old"]), "a folder that became empty is removed");
        Assert.AreEqual(v2, engine.State.Fingerprint);
        Assert.AreEqual(v1, w.Server.Reports.Last().FromFingerprint);
    }

    [TestMethod]
    public async Task AFileThatBecomesIgnored_StaysWithThePlayer()
    {
        using var w = new World();
        w.Put("Game.exe", TestFolder.Random(20_000, 47));
        w.Put("Game/Saved/Config/GameUserSettings.ini", "[Defaults]\nQuality=1\n");
        w.Put("Game/Saved/Logs/Game.log", "a log that slipped into the build");
        w.Publish();
        using var engine = w.Engine();
        await engine.UpdateAsync();

        // The player changes their settings; then the server's ignore list takes Saved/ out of the build.
        w.T.Write("install/Game/Saved/Config/GameUserSettings.ini", "[Defaults]\nQuality=3\n");
        File.SetLastWriteTimeUtc(w.T["install/Game/Saved/Config/GameUserSettings.ini"], DateTime.UtcNow.AddMinutes(5)); // written later, as a game does
        Assert.AreEqual(InstallStatus.NeedsRepair, (await engine.CheckAsync()).Status, "before: the changed settings look like damage");
        var app = w.Catalog.Find("game@win-x64")!;
        app.Store.SaveIgnore("Saved/\n");
        Assert.AreEqual(2, w.Catalog.ApplySettingsNow(app));
        Assert.AreEqual(1, w.Current.Index.Files.Count);

        Assert.AreEqual(InstallStatus.UpdateAvailable, (await engine.CheckAsync()).Status);
        var plan = await engine.UpdateAsync();
        Assert.AreEqual(0, plan.Deletes.Count, "ignored files are not deleted");
        Assert.AreEqual(0, plan.DownloadBytes);
        Assert.AreEqual("[Defaults]\nQuality=3\n", File.ReadAllText(w.T["install/Game/Saved/Config/GameUserSettings.ini"]), "the player's settings stay");
        Assert.IsTrue(File.Exists(w.T["install/Game/Saved/Logs/Game.log"]));
        Assert.AreEqual(1, engine.State.Files.Count, "they are the player's files now, not the downloader's");
        Assert.AreEqual(InstallStatus.UpToDate, (await engine.CheckAsync()).Status);
    }

    [TestMethod]
    public async Task ADryRun_SaysWhatAnUpdateWouldDo_AndTouchesNothing()
    {
        using var w = new World();
        var pak = TestFolder.Random(400_000, 40);
        w.Put("Game.exe", TestFolder.Random(30_000, 41));
        w.Put("Game/a.pak", pak);
        w.Put("Game/old.txt", "goes away");
        w.Publish();
        using var engine = w.Engine();
        await engine.UpdateAsync();

        w.Put("Game/a.pak", [.. pak[..200_000], .. TestFolder.Random(10_000, 42), .. pak[200_000..]]);
        w.Put("Game/new.ini", "[x]");
        w.Remove("Game/old.txt");
        w.Publish();

        static string Snapshot(string root) => string.Join("\n", Directory.EnumerateFileSystemEntries(root, "*", SearchOption.AllDirectories).Order()
            .Select(p => File.Exists(p) ? $"{p} {new FileInfo(p).Length} {File.GetLastWriteTimeUtc(p).Ticks}" : p));
        string before = Snapshot(w.Install);
        long served = w.Server.BytesServed;
        var plan = await engine.PrepareAsync(dryRun: true);
        var report = engine.Differences(plan).ToDictionary(d => d.Path);
        Assert.AreEqual(FileChange.Changed, report["Game/a.pak"].Change);
        Assert.IsLessThan(10_000 + (3 * World.Block), report["Game/a.pak"].TransferBytes);
        Assert.AreEqual(FileChange.New, report["Game/new.ini"].Change);
        Assert.AreEqual(3, report["Game/new.ini"].TransferBytes);
        Assert.AreEqual(new FileDifference("Game/old.txt", FileChange.Deleted, 9, 0, 0), report["Game/old.txt"]);
        Assert.AreEqual(FileChange.Unchanged, report["Game.exe"].Change);
        Assert.AreEqual(plan.DownloadBytes, report.Values.Sum(d => d.TransferBytes));
        Assert.AreEqual(before, Snapshot(w.Install), "a dry run changes nothing in the install folder");
        Assert.AreEqual(served, w.Server.BytesServed, "and downloads no file");
        await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => engine.ApplyAsync(plan));

        var real = await engine.UpdateAsync();
        Assert.AreEqual(plan.DownloadBytes, real.DownloadBytes, "the real update does what the dry run said");
        w.AssertInstalled();
    }

    [TestMethod]
    public async Task Verify_FindsDamagedMissingAndStrayFiles_WithoutTheServer()
    {
        using var w = new World();
        w.Put("Game.exe", TestFolder.Random(30_000, 43));
        w.Put("Game/Content/Paks/a.pak", TestFolder.Random(100_000, 44));
        w.Put("Game/b.bin", TestFolder.Random(10_000, 45));
        w.Put("Game/c.bin", TestFolder.Random(10_000, 46));
        w.Publish();
        using (var engine = w.Engine())
        {
            await engine.UpdateAsync();
            Assert.AreEqual(World.Block, engine.State.BlockSize, "the block size is kept, the hashes depend on it");
        }

        using var offline = new UpdateEngine(new UpdateEngineOptions { Server = new Uri("http://nowhere.invalid/"), App = "game", PublicKey = [], InstallDirectory = w.Install });
        var good = await offline.VerifyAsync();
        Assert.IsTrue(good.AllGood);
        Assert.AreEqual(4, good.FilesChecked);
        Assert.AreEqual(150_000, good.BytesChecked);

        var pak = File.ReadAllBytes(w.T["install/Game/Content/Paks/a.pak"]);
        var time = File.GetLastWriteTimeUtc(w.T["install/Game/Content/Paks/a.pak"]);
        pak[50_000] ^= 1;
        File.WriteAllBytes(w.T["install/Game/Content/Paks/a.pak"], pak);
        File.SetLastWriteTimeUtc(w.T["install/Game/Content/Paks/a.pak"], time);
        File.Delete(w.T["install/Game/b.bin"]);
        File.WriteAllBytes(w.T["install/Game/c.bin"], new byte[5]);
        w.T.Write("install/Game/Content/Paks/old-patch_P.pak", [1, 2, 3]);
        w.T.Write("install/Game/Saved/save.sav", "mine");

        var bad = await offline.VerifyAsync();
        Assert.IsFalse(bad.AllGood);
        CollectionAssert.AreEqual(
            new[] { ("Game/Content/Paks/a.pak", VerifyProblemKind.Damaged), ("Game/b.bin", VerifyProblemKind.Missing), ("Game/c.bin", VerifyProblemKind.WrongSize) },
            bad.Problems.Select(p => (p.Path, p.Kind)).ToArray());
        Assert.AreEqual(5, bad.Problems.Single(p => p.Kind == VerifyProblemKind.WrongSize).ActualSize);
        CollectionAssert.AreEqual(new[] { "Game/Content/Paks/old-patch_P.pak" }, bad.ExtraContainers.ToArray(), "a stray pak is pointed out");
        CollectionAssert.Contains(bad.Extra.ToList(), "Game/Saved/save.sav");
        CollectionAssert.AreEqual(pak, File.ReadAllBytes(w.T["install/Game/Content/Paks/a.pak"]), "verify repairs nothing");

        using var empty = new UpdateEngine(new UpdateEngineOptions { Server = new Uri("http://nowhere.invalid/"), App = "game", PublicKey = [], InstallDirectory = w.T["nothing"] });
        var none = await empty.VerifyAsync();
        Assert.IsNull(none.Fingerprint);
        Assert.IsFalse(none.AllGood);
    }

    [TestMethod]
    public async Task UpToDate_UsesTheCache_AndRepairsChangedFiles()
    {
        using var w = new World();
        w.Put("a.bin", TestFolder.Random(100_000, 10));
        w.Put("b.bin", TestFolder.Random(100_000, 11));
        w.Publish();
        using var engine = w.Engine();
        await engine.UpdateAsync();

        var again = await engine.PrepareAsync();
        Assert.IsTrue(again.NothingToDo);
        Assert.AreEqual("Everything is up to date.", again.Summary);
        long served = w.Server.BytesServed;

        // Damage that changes the file's time is noticed without "check all files".
        var bytes = File.ReadAllBytes(w.T["install/b.bin"]);
        bytes[50_000] ^= 1;
        File.WriteAllBytes(w.T["install/b.bin"], bytes);
        File.SetLastWriteTimeUtc(w.T["install/b.bin"], DateTime.UtcNow.AddMinutes(5));
        Assert.AreEqual(InstallStatus.NeedsRepair, (await engine.CheckAsync()).Status);
        var repair = await engine.UpdateAsync();
        Assert.AreEqual(1, repair.Files.Count);
        Assert.AreEqual(World.Block, w.Server.BytesServed - served, "one block downloaded, the rest copied");
        w.AssertInstalled();

        // Damage that keeps the time is only found by reading everything.
        bytes = File.ReadAllBytes(w.T["install/a.bin"]);
        var time = File.GetLastWriteTimeUtc(w.T["install/a.bin"]);
        bytes[10] ^= 1;
        File.WriteAllBytes(w.T["install/a.bin"], bytes);
        File.SetLastWriteTimeUtc(w.T["install/a.bin"], time);
        Assert.AreEqual(InstallStatus.UpToDate, (await engine.CheckAsync()).Status);
        Assert.IsTrue((await engine.PrepareAsync()).NothingToDo);
        var full = await engine.UpdateAsync(checkAllFiles: true);
        Assert.AreEqual(1, full.Files.Count, "b.bin is fine and left alone");
        Assert.AreEqual(1, full.DownloadBlocks);
        w.AssertInstalled();
    }

    [TestMethod]
    public async Task ExistingCopyWithoutState_IsAdoptedWithoutDownloading()
    {
        using var w = new World();
        w.Put("Game.exe", TestFolder.Random(20_000, 12));
        w.Put("Game/a.pak", TestFolder.Random(200_000, 13));
        w.Put("Game/small.txt", "tail only");
        w.Publish();
        foreach (var f in Directory.EnumerateFiles(w.Current.FilesDirectory, "*", SearchOption.AllDirectories))
        {
            w.T.Write("install/" + BuildPaths.Relative(w.Current.FilesDirectory, f), File.ReadAllBytes(f));
        }

        using var engine = w.Engine();
        Assert.AreEqual(InstallStatus.NotInstalled, (await engine.CheckAsync()).Status);
        var plan = await engine.UpdateAsync();
        Assert.AreEqual(0, plan.Files.Count, "every file is found in place");
        Assert.AreEqual(0, w.Server.BytesServed);
        Assert.AreEqual(InstallStatus.UpToDate, (await engine.CheckAsync()).Status);
    }

    [TestMethod]
    public async Task NewBuildDuringTheDownload_StartsOverWithoutLosingAnything()
    {
        using var w = new World();
        w.Put("base.pak", TestFolder.Random(100_000, 14));
        w.Publish();
        using var engine = w.Engine(maxRange: World.Block * 4);
        await engine.UpdateAsync();

        w.Put("big.pak", TestFolder.Random(1 << 20, 15));
        w.Publish();
        long before = w.Server.BytesServed;
        bool switched = false;
        int requests = 0;
        w.Server.Intercept = r =>
        {
            // The 6th file request publishes v3 before it is answered; requests arriving meanwhile wait for that.
            lock (w)
            {
                if (r.RequestUri!.AbsolutePath.Contains("/files/", StringComparison.Ordinal) && ++requests == 6)
                {
                    switched = true;
                    w.Put("note.txt", "v3");
                    w.Publish();
                }
            }

            return null;
        };

        var messages = new List<UpdateProgress>();
        var plan = await engine.UpdateAsync(progress: new SyncProgress(messages));
        Assert.IsTrue(switched);
        w.AssertInstalled();
        Assert.AreEqual(w.Current.Fingerprint, plan.Fingerprint);
        Assert.IsTrue(messages.Any(m => m.Text.Contains("starting over", StringComparison.Ordinal)));
        long total = w.Server.BytesServed - before;
        Assert.IsLessThan((1 << 20) + (16 * 4 * World.Block), total, $"{total} bytes: what was downloaded before the switch is reused");
    }

    [TestMethod]
    public async Task CancelledDownload_IsReusedNextTime()
    {
        using var w = new World();
        w.Put("big.pak", TestFolder.Random(1 << 20, 16));
        w.Publish();
        using var engine = w.Engine(maxRange: World.Block * 4);
        using var cancel = new CancellationTokenSource();
        w.Server.AfterFileRequest = n =>
        {
            if (n == 20)
            {
                cancel.Cancel();
            }
        };

        await Assert.ThrowsExactlyAsync<TaskCanceledException>(() => engine.UpdateAsync(token: cancel.Token)).ContinueWith(_ => { }, TaskScheduler.Default);
        long first = w.Server.BytesServed;
        Assert.IsGreaterThan(0, first);
        Assert.AreEqual("cancelled", w.Server.Reports.Last().State);
        w.Server.AfterFileRequest = null;

        var plan = await engine.UpdateAsync();
        w.AssertInstalled();
        Assert.IsGreaterThan(0, plan.LocalBytes, "the interrupted download is searched");
        // At most the 8 ranges that were on their way when it was cancelled are downloaded twice.
        Assert.IsLessThanOrEqualTo((1 << 20) + (8 * 4 * World.Block), w.Server.BytesServed, "barely more than the file once");
        Assert.IsFalse(Directory.Exists(engine.InterruptedDirectory));
    }

    [TestMethod]
    public async Task InterruptedInstall_IsFinishedAtTheNextStart()
    {
        using var w = new World();
        w.Put("a.bin", TestFolder.Random(10_000, 17));
        w.Put("b.bin", TestFolder.Random(10_000, 18));
        w.Put("c.bin", TestFolder.Random(10_000, 19));
        w.Publish();
        using (var engine = w.Engine())
        {
            int moves = 0;
            engine.BeforeMove = _ =>
            {
                if (++moves == 2)
                {
                    throw new IOException("power cut");
                }
            };
            await Assert.ThrowsExactlyAsync<IOException>(() => engine.UpdateAsync());
            Assert.IsNull(engine.State.Fingerprint);
        }

        using var next = w.Engine();
        Assert.AreEqual(InstallStatus.UpToDate, (await next.CheckAsync()).Status);
        w.AssertInstalled();
    }

    [TestMethod]
    public async Task AFileListNotSignedByTheServer_IsRefused()
    {
        using var w = new World();
        w.Put("a.bin", "x");
        w.Publish();
        using var other = BuildSigner.Create();
        using var wrongKey = w.Engine(other.PublicKey);
        var e = await Assert.ThrowsExactlyAsync<UpdateException>(() => wrongKey.PrepareAsync());
        StringAssert.Contains(e.Message, "not signed by the server");

        w.Server.Intercept = r => r.RequestUri!.AbsolutePath.EndsWith("index", StringComparison.Ordinal)
            ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(new BuildIndex(World.Block, []).ToBytes()) }
            : null;
        using var engine = w.Engine();
        await Assert.ThrowsExactlyAsync<UpdateException>(() => engine.PrepareAsync());
        Assert.IsFalse(Directory.Exists(w.T["install/.deveupdater/staging"]));
    }

    [TestMethod]
    public async Task ALocalFileThatChangesBeforeTheBuild_IsDownloadedInstead()
    {
        using var w = new World();
        var data = TestFolder.Random(200_000, 20);
        w.Put("a.pak", data);
        w.Publish();
        using var engine = w.Engine();
        await engine.UpdateAsync();
        w.Put("a.pak", [.. data, .. TestFolder.Random(1000, 21)]);
        w.Publish();
        var plan = await engine.PrepareAsync();
        Assert.IsGreaterThan(0, plan.LocalBlocks);

        using (var file = File.OpenWrite(w.T["install/a.pak"]))
        {
            file.Write(new byte[100_000]);
        }

        await engine.ApplyAsync(plan);
        w.AssertInstalled();
    }

    [TestMethod]
    public async Task ServerProblems_AreRetriedOrExplained()
    {
        using var w = new World();
        w.Put("a.bin", TestFolder.Random(50_000, 22));
        using var engine = w.Engine();
        Assert.AreEqual(InstallStatus.NoBuild, (await engine.CheckAsync()).Status);
        StringAssert.Contains((await Assert.ThrowsExactlyAsync<UpdateException>(() => engine.PrepareAsync())).Message, "no build");
        w.Publish();

        int failures = 0;
        w.Server.Intercept = r => r.RequestUri!.AbsolutePath.Contains("/files/", StringComparison.Ordinal) && Interlocked.Increment(ref failures) <= 2
            ? new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)
            : null;
        await engine.UpdateAsync();
        w.AssertInstalled();
        Assert.AreEqual(3, failures, "two failures, then it worked");

        w.Server.Intercept = _ => throw new HttpRequestException("connection refused");
        StringAssert.Contains((await Assert.ThrowsExactlyAsync<UpdateException>(() => engine.CheckAsync())).Message, "Could not reach the server");

        w.Server.Intercept = r => r.RequestUri!.AbsolutePath.EndsWith("/game", StringComparison.Ordinal)
            ? new HttpResponseMessage(HttpStatusCode.InternalServerError) { Content = new StringContent("disk full") }
            : null;
        StringAssert.Contains((await Assert.ThrowsExactlyAsync<UpdateException>(() => engine.CheckAsync())).Message, "500");

        using var unknown = new UpdateEngine(new UpdateEngineOptions { Server = FakeServer.Address, App = "nope", PublicKey = w.Signer.PublicKey, InstallDirectory = w.T["other"], Handler = w.Server });
        w.Server.Intercept = null;
        StringAssert.Contains((await Assert.ThrowsExactlyAsync<UpdateException>(() => unknown.CheckAsync())).Message, "does not know");

        w.Put("b.bin", TestFolder.Random(50_000, 23));
        w.Publish();
        w.Server.Intercept = r => r.Headers.Range != null ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(new byte[100_000]) } : null;
        StringAssert.Contains((await Assert.ThrowsExactlyAsync<UpdateException>(() => engine.UpdateAsync())).Message, "Range");
        Assert.AreEqual("failed", w.Server.Reports.Last().State);
    }

    [TestMethod]
    public async Task AFileInUse_StopsTheInstall_AndTryingAgainDoesNotDownloadAgain()
    {
        using var w = new World();
        w.Put("Game.exe", TestFolder.Random(30_000, 24));
        w.Publish();
        using var engine = w.Engine();
        await engine.UpdateAsync();
        w.Put("Game.exe", TestFolder.Random(30_000, 25));
        w.Publish();
        var plan = await engine.PrepareAsync();
        long served;
        using (File.Open(w.T["install/Game.exe"], FileMode.Open, FileAccess.Read, FileShare.None))
        {
            var e = await Assert.ThrowsExactlyAsync<FileInUseException>(() => engine.ApplyAsync(plan));
            Assert.AreEqual("Game.exe", e.Path);
            StringAssert.Contains(e.Message, "Close it and try again");
            served = w.Server.BytesServed;
        }

        await engine.ApplyAsync(plan);
        Assert.AreEqual(served, w.Server.BytesServed);
        w.AssertInstalled();
    }

    [TestMethod]
    public async Task RepeatedBlocks_AreDownloadedOnce()
    {
        using var w = new World();
        w.Put("zeros.bin", new byte[World.Block * 10]);
        w.Put("more-zeros.bin", [.. new byte[World.Block * 3], .. TestFolder.Random(100, 26)]);
        w.Publish();
        using var engine = w.Engine();
        var plan = await engine.UpdateAsync();
        Assert.AreEqual(2, plan.DownloadBlocks, "one block of zeros and the short tail");
        w.AssertInstalled();
    }

    [TestMethod]
    public async Task ProgramsGetTheirExecutableMark_AndLaunchStartsTheGame()
    {
        if (OperatingSystem.IsWindows())
        {
            Assert.Inconclusive("Executable marks are a Linux and macOS thing.");
            return;
        }

        using var w = new World();
        w.Put("Game.sh", "#!/bin/sh\necho started > \"$(dirname \"$0\")/started.txt\"\n");
        w.Put("readme.txt", "not a program");
        w.Publish();
        using var engine = w.Engine();
        await engine.UpdateAsync();
        Assert.IsTrue(File.GetUnixFileMode(w.T["install/Game.sh"]).HasFlag(UnixFileMode.UserExecute));
        Assert.IsFalse(File.GetUnixFileMode(w.T["install/readme.txt"]).HasFlag(UnixFileMode.UserExecute));
        using var process = engine.Launch()!;
        await process.WaitForExitAsync();
        Assert.AreEqual("started", File.ReadAllText(w.T["install/started.txt"]).Trim());
    }

    [TestMethod]
    public async Task NoProgramToStart_LaunchReturnsNull()
    {
        using var w = new World();
        w.Put("a.txt", "x");
        w.Put("b.txt", "y");
        w.Publish();
        using var engine = w.Engine();
        Assert.IsNull(engine.Launch(), "nothing installed");
        await engine.UpdateAsync();
        Assert.IsNull(engine.Launch());
    }

    [TestMethod]
    public void InstallState_ToleratesMissingAndBrokenFiles()
    {
        using var t = new TestFolder();
        Assert.IsNull(InstallState.Load(t["none.json"]).Fingerprint);
        t.Write("bad.json", "{ nope");
        Assert.IsEmpty(InstallState.Load(t["bad.json"]).Files);
        new ClientSettings { InstallDirectory = "/games/x" }.Save(t["s/settings.json"]);
        Assert.AreEqual("/games/x", ClientSettings.Load(t["s/settings.json"]).InstallDirectory);
        Assert.IsNull(ClientSettings.Load(t["bad.json"]).InstallDirectory);
        Assert.IsNull(ClientSettings.Load(t["none.json"]).InstallDirectory);
    }

    /// <summary>An IProgress that records on the reporting thread (Progress&lt;T&gt; would post to the thread pool).</summary>
    private sealed class SyncProgress(List<UpdateProgress> list) : IProgress<UpdateProgress>
    {
        public void Report(UpdateProgress value)
        {
            lock (list)
            {
                list.Add(value);
            }
        }
    }
}
