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
    public async Task TheFileList_IsFetchedRightAfterACheckThatNeedsIt_AndOnlyOnce()
    {
        using var w = new World();
        w.Put("Game.exe", TestFolder.Random(50_000, 1));
        w.Publish();
        int lists = 0, signatures = 0;
        w.Server.Intercept = r =>
        {
            string path = r.RequestUri!.AbsolutePath;
            if (path.EndsWith("/index", StringComparison.Ordinal))
            {
                Interlocked.Increment(ref lists);
            }
            else if (path.EndsWith("/index.sig", StringComparison.Ordinal))
            {
                Interlocked.Increment(ref signatures);
            }

            return null;
        };

        using (var engine = new UpdateEngine(new UpdateEngineOptions { Server = FakeServer.Address, App = "game", PublicKey = w.Signer.PublicKey, InstallDirectory = w.Install, Handler = w.Server, PrefetchIndex = true }))
        {
            Assert.AreEqual(InstallStatus.NotInstalled, (await engine.CheckAsync()).Status);
            await engine.UpdateAsync();
        }

        Assert.AreEqual((1, 1), (lists, signatures), "the update used it, instead of fetching it again");
        w.AssertInstalled();

        // Without PrefetchIndex (the command line's check), a check fetches nothing more.
        using (var engine = w.Engine())
        {
            Assert.AreEqual(InstallStatus.UpToDate, (await engine.CheckAsync()).Status);
        }

        Assert.AreEqual(1, lists);
    }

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
    public async Task Installing_SaysHowFarItIs()
    {
        using var w = new World();
        for (int i = 0; i < 8; i++)
        {
            w.Put($"f{i}.bin", TestFolder.Random(5_000, 300 + i));
        }

        w.Publish();
        var seen = new List<UpdateProgress>();
        using var engine = w.Engine();
        engine.BeforeMove = _ => Thread.Sleep(60); // reports come at most ten times a second
        await engine.UpdateAsync(progress: new SyncProgress(seen));
        w.AssertInstalled();
        var installing = seen.Where(p => p.Stage == UpdateStage.Installing).ToList();
        Assert.IsGreaterThan(3, installing.Select(p => p.Done).Distinct().Count(), "not only the start and the end");
        Assert.IsTrue(installing.Zip(installing.Skip(1)).All(p => p.First.Done <= p.Second.Done), "it never goes back: " + string.Join(", ", installing.Select(p => p.Done)));
        Assert.IsTrue(installing.All(p => p.Total == 8 && p.Done <= 8), "counted in files");
    }

    [TestMethod]
    public async Task Installing_CanBeStoppedBeforeTheFirstFileIsMoved_AndNothingIsDownloadedAgain()
    {
        using var w = new World();
        w.Put("a.bin", TestFolder.Random(20_000, 320));
        w.Put("b.bin", TestFolder.Random(20_000, 321));
        w.Publish();
        using var engine = w.Engine();
        await engine.UpdateAsync();
        string before = engine.State.Fingerprint!;
        w.Put("a.bin", TestFolder.Random(20_000, 322));
        w.Publish();

        using var stop = new CancellationTokenSource();
        bool moved = false;
        engine.BeforeMove = _ => moved = true;
        await Assert.ThrowsAsync<OperationCanceledException>(() => engine.UpdateAsync(progress: new StopWhenInstalling(stop), token: stop.Token));
        Assert.IsFalse(moved, "stopped before a file was moved");
        Assert.AreEqual(before, engine.State.Fingerprint, "the old build is still there, whole");
        Assert.AreEqual(InstallStatus.UpdateAvailable, (await engine.CheckAsync()).Status);

        long served = w.Server.BytesServed;
        await engine.UpdateAsync();
        w.AssertInstalled();
        Assert.AreEqual(served, w.Server.BytesServed, "what was downloaded is used");
    }

    private sealed class StopWhenInstalling(CancellationTokenSource stop) : IProgress<UpdateProgress>
    {
        public void Report(UpdateProgress value)
        {
            if (value.Stage == UpdateStage.Installing)
            {
                stop.Cancel();
            }
        }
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

    [TestMethod]
    public void ACaseOnlyRename_IsNotDeleted_WhereCaseDoesNotCount()
    {
        using var t = new TestFolder();
        t.Write("old/Data/Foo.pak", TestFolder.Random(10_000, 80));
        t.Write("old/content/a.bin", TestFolder.Random(10_000, 81));
        t.Write("old/gone.txt", "goes away");
        t.Write("new/Data/foo.pak", TestFolder.Random(10_000, 80));
        t.Write("new/Content/a.bin", TestFolder.Random(10_000, 82));
        var index = new BuildIndex(World.Block, BuildIndexer.HashFolder(t["new"], null, World.Block));
        var state = new InstallState
        {
            Fingerprint = "v1",
            Files = BuildIndexer.HashFolder(t["old"], null, World.Block).Select(f => new InstalledFile(f.Path, f.Size, File.GetLastWriteTimeUtc(BuildPaths.Combine(t["old"], f.Path)).Ticks, f.HashHex)).ToList(),
        };

        UpdatePlan PlanFor(bool ignoreCase) => UpdatePlanner.Plan(index, index.ToBytes(), [], t["old"], state, [], false, 1, ignoreCase: ignoreCase);
        CollectionAssert.AreEquivalent(new[] { "gone.txt" }, PlanFor(ignoreCase: true).Deletes.ToList(), "Data/Foo.pak is the new Data/foo.pak, content/a.bin the new Content/a.bin");
        CollectionAssert.AreEquivalent(new[] { "Data/Foo.pak", "content/a.bin", "gone.txt" }, PlanFor(ignoreCase: false).Deletes.ToList(), "where case counts, they are other files");
    }

    [TestMethod]
    public async Task ACaseOnlyRename_KeepsTheFile_UnderItsNewName()
    {
        using var w = new World();
        if (!UpdatePlanner.IgnoresCase(w.T.Path))
        {
            Assert.Inconclusive("Needs a file system that ignores case (Windows, macOS); the planner test covers the logic.");
            return;
        }

        var pak = TestFolder.Random(50_000, 83);
        w.Put("Game.exe", TestFolder.Random(10_000, 84));
        w.Put("Data/Foo.pak", pak);
        w.Put("content/a.bin", TestFolder.Random(10_000, 85));
        w.Publish();
        using var engine = w.Engine();
        await engine.UpdateAsync();

        w.Remove("Data/Foo.pak");
        w.Put("Data/foo.pak", pak);
        Directory.Delete(w.Incoming("content"), recursive: true);
        w.Put("Content/a.bin", TestFolder.Random(10_000, 86));
        w.Publish();
        var plan = await engine.UpdateAsync();
        Assert.AreEqual(0, plan.Deletes.Count);
        w.AssertInstalled();
        CollectionAssert.AreEqual(new[] { "foo.pak" }, Directory.GetFiles(w.T["install/Data"]).Select(f => Path.GetFileName(f)).ToArray(), "the file has the new build's name");
        Assert.AreEqual(InstallStatus.UpToDate, (await engine.CheckAsync()).Status);
        Assert.IsTrue((await engine.VerifyAsync()).AllGood);
    }

    [TestMethod]
    public async Task StoppingAgainAndAgain_FinishesTheStagedFileInPlace()
    {
        using var w = new World();
        w.Put("big.pak", TestFolder.Random(1 << 20, 50));
        w.Publish();
        using var engine = w.Engine(maxRange: World.Block * 4);
        for (int run = 0; run < 2; run++)
        {
            using var cancel = new CancellationTokenSource();
            int requests = 0;
            w.Server.AfterFileRequest = _ =>
            {
                if (Interlocked.Increment(ref requests) == 10)
                {
                    cancel.Cancel();
                }
            };
            await Assert.ThrowsAsync<OperationCanceledException>(() => engine.UpdateAsync(token: cancel.Token));
            Assert.IsFalse(Directory.Exists(engine.InterruptedDirectory), "nothing is set aside: no second copy on the disk");
            Assert.AreEqual(1 << 20, new FileInfo(Path.Combine(engine.StagingDirectory, "big.pak")).Length);
        }

        w.Server.AfterFileRequest = null;
        var plan = await engine.UpdateAsync();
        w.AssertInstalled();
        Assert.IsGreaterThan(0, plan.LocalBytes, "what was downloaded before is kept where it is");
        Assert.IsLessThanOrEqualTo((1 << 20) + (2 * 8 * 4 * World.Block), w.Server.BytesServed, "at most what was on its way when it was stopped is downloaded twice");
    }

    [TestMethod]
    public async Task AnInterruptedInstall_WaitsForAFileInUse_AndIsFinishedLater()
    {
        if (!OperatingSystem.IsWindows() && Environment.IsPrivilegedProcess)
        {
            Assert.Inconclusive("Running as root: a read-only folder does not stop root.");
            return;
        }

        using var w = new World();
        w.Put("Game.exe", TestFolder.Random(30_000, 60));
        w.Put("data.bin", TestFolder.Random(30_000, 61));
        w.Publish();
        using (var engine = w.Engine())
        {
            await engine.UpdateAsync();
        }

        w.Put("Game.exe", TestFolder.Random(30_000, 62));
        w.Put("data.bin", TestFolder.Random(30_000, 63));
        w.Publish();
        using (var engine = w.Engine())
        {
            engine.BeforeMove = _ => throw new IOException("power cut");
            await Assert.ThrowsExactlyAsync<IOException>(() => engine.UpdateAsync());
        }

        string journal = w.T["install/.deveupdater/swap.json"];
        Assert.IsTrue(File.Exists(journal));

        // The game is running: on Windows it keeps Game.exe open; elsewhere a read-only folder stops the move the same way.
        var running = OperatingSystem.IsWindows() ? File.Open(w.T["install/Game.exe"], FileMode.Open, FileAccess.Read, FileShare.None) : null;
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(w.Install, UnixFileMode.UserRead | UnixFileMode.UserExecute);
        }

        try
        {
            using var next = w.Engine();
            var e = await Assert.ThrowsExactlyAsync<FileInUseException>(() => next.CheckAsync());
            Assert.AreEqual("Game.exe", e.Path);
            Assert.IsTrue(File.Exists(journal), "the install's list is kept, to finish it later");
        }
        finally
        {
            running?.Dispose();
            if (!OperatingSystem.IsWindows())
            {
                File.SetUnixFileMode(w.Install, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            }
        }

        using (var later = w.Engine())
        {
            Assert.AreEqual(InstallStatus.UpToDate, (await later.CheckAsync()).Status);
        }

        w.AssertInstalled();
        Assert.IsFalse(File.Exists(journal));

        // A list that cannot be read is dropped: the next update just looks at the files.
        File.WriteAllText(journal, "{ not json");
        using var last = w.Engine();
        Assert.AreEqual(InstallStatus.UpToDate, (await last.CheckAsync()).Status);
        Assert.IsFalse(File.Exists(journal));
    }

    [TestMethod]
    public async Task TwoDownloadersOnOneFolder_TheSecondIsTurnedAway()
    {
        using var w = new World();
        w.Put("a.bin", TestFolder.Random(50_000, 64));
        w.Publish();
        using var first = w.Engine();
        var plan = await first.PrepareAsync();
        using (var second = w.Engine())
        {
            StringAssert.Contains((await Assert.ThrowsExactlyAsync<UpdateException>(() => second.UpdateAsync())).Message, "Another downloader");
            Assert.AreEqual(InstallStatus.NotInstalled, (await second.CheckAsync()).Status, "looking is fine");
            Assert.IsFalse((await second.PrepareAsync(dryRun: true)).NothingToDo, "and so is a dry run");
        }

        await first.ApplyAsync(plan);
        w.AssertInstalled();
        using var third = w.Engine();
        Assert.IsTrue((await third.PrepareAsync()).NothingToDo, "the lock is let go once the install is done");
    }

    [TestMethod]
    public async Task StagedFilesThatDisappearBeforeTheInstall_AreNotTrusted()
    {
        using var w = new World();
        w.Put("a.bin", TestFolder.Random(40_000, 65));
        w.Put("b.bin", TestFolder.Random(40_000, 66));
        w.Publish();
        using var engine = w.Engine();
        await engine.UpdateAsync();
        w.Put("a.bin", TestFolder.Random(40_000, 67));
        w.Put("c.bin", TestFolder.Random(20_000, 68));
        string v2 = w.Publish();

        // The install stops at a file in use; meanwhile something takes the staged files away.
        var plan = await engine.PrepareAsync();
        using (File.Open(w.T["install/a.bin"], FileMode.Open, FileAccess.Read, FileShare.None))
        {
            await Assert.ThrowsExactlyAsync<FileInUseException>(() => engine.ApplyAsync(plan));
        }

        File.Delete(Path.Combine(engine.StagingDirectory, "a.bin"));
        File.Delete(Path.Combine(engine.StagingDirectory, "c.bin"));
        await engine.ApplyAsync(plan);

        Assert.AreEqual(v2, engine.State.Fingerprint);
        Assert.AreEqual(InstallStatus.NeedsRepair, (await engine.CheckAsync()).Status, "the old a.bin and the missing c.bin are not taken for the new ones");
        CollectionAssert.AreEqual(
            new[] { ("a.bin", VerifyProblemKind.Damaged), ("c.bin", VerifyProblemKind.Missing) },
            (await engine.VerifyAsync()).Problems.Select(p => (p.Path, p.Kind)).ToArray());

        await engine.UpdateAsync();
        w.AssertInstalled();
        Assert.AreEqual(InstallStatus.UpToDate, (await engine.CheckAsync()).Status);
    }

    [TestMethod]
    public async Task AFileThatBecomesAFolder_AndAFolderThatBecomesAFile_AreInstalled()
    {
        using var w = new World();
        w.Put("Game.exe", TestFolder.Random(10_000, 70));
        w.Put("Data", TestFolder.Random(10_000, 71));
        w.Put("Saves/slot.bin", TestFolder.Random(10_000, 72));
        w.Publish();
        using (var engine = w.Engine())
        {
            await engine.UpdateAsync();

            w.Remove("Data");
            w.Put("Data/inside.bin", TestFolder.Random(10_000, 73));
            Directory.Delete(w.Incoming("Saves"), recursive: true);
            w.Put("Saves", TestFolder.Random(10_000, 74));
            w.Publish();
            await engine.UpdateAsync();
            w.AssertInstalled();
            Assert.AreEqual(InstallStatus.UpToDate, (await engine.CheckAsync()).Status);

            // A folder of the player's where the new build has a file: they are told, and nothing of theirs is deleted.
            w.T.Write("install/Mods/mine.txt", "mine");
            w.Put("Mods", TestFolder.Random(1000, 75));
            w.Publish();
            StringAssert.Contains((await Assert.ThrowsExactlyAsync<UpdateException>(() => engine.UpdateAsync())).Message, "Mods is a folder");
            Assert.AreEqual("mine", File.ReadAllText(w.T["install/Mods/mine.txt"]));
        }

        File.Delete(w.T["install/Mods/mine.txt"]); // the player moves it away; the empty folder stays
        using var next = w.Engine();
        Assert.AreEqual(InstallStatus.UpToDate, (await next.CheckAsync()).Status, "the install is finished at the next start");
        w.AssertInstalled();
    }

    [TestMethod]
    public async Task ABigFileListOnASlowConnection_IsNotCutOff_ButOneThatStops_Is()
    {
        using var w = new World();
        w.Put("a.bin", TestFolder.Random(100_000, 76));
        string fingerprint = w.Publish();
        byte[] index = w.Current.IndexBytes;
        bool stall = false;
        w.Server.Intercept = r => r.RequestUri!.AbsolutePath.EndsWith("/index", StringComparison.Ordinal)
            ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(new SlowStream(index, stall ? 16 : index.Length)) }
            : null;
        using var client = new ServerClient(FakeServer.Address, "game", "1.0.7", w.Server) { RequestTimeout = TimeSpan.FromMilliseconds(200), StallTimeout = TimeSpan.FromSeconds(5) };
        Assert.IsGreaterThan(10 * 16, index.Length, "long enough to take longer than the request timeout");

        var (bytes, _) = await client.GetIndexAsync(fingerprint, CancellationToken.None);
        CollectionAssert.AreEqual(index, bytes, "16 bytes every 50 ms: slower than the request timeout, but it keeps coming");

        stall = true;
        using var impatient = new ServerClient(FakeServer.Address, "game", "1.0.7", w.Server) { RequestTimeout = TimeSpan.FromSeconds(5), StallTimeout = TimeSpan.FromMilliseconds(300) };
        StringAssert.Contains((await Assert.ThrowsExactlyAsync<UpdateException>(() => impatient.GetIndexAsync(fingerprint, CancellationToken.None))).Message, "nothing arrived");
    }

    /// <summary>Gives 16 bytes every 50 ms, and after <c>stopAt</c> bytes nothing at all.</summary>
    private sealed class SlowStream(byte[] data, int stopAt) : Stream
    {
        private int _position;

        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => data.Length;

        public override long Position { get => _position; set => throw new NotSupportedException(); }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            await Task.Delay(_position >= stopAt && _position < data.Length ? Timeout.InfiniteTimeSpan : TimeSpan.FromMilliseconds(50), cancellationToken);
            int n = Math.Min(Math.Min(16, buffer.Length), data.Length - _position);
            data.AsSpan(_position, n).CopyTo(buffer.Span);
            _position += n;
            return n;
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) => ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        public override int Read(byte[] buffer, int offset, int count) => ReadAsync(buffer, offset, count, CancellationToken.None).GetAwaiter().GetResult();

        public override void Flush()
        {
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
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
