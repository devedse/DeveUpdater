using DeveUpdater.Core.Index;
using DeveUpdater.Core.Publishing;

namespace DeveUpdater.Core.Tests;

using DeveUpdater.Tests;

[TestClass]
public sealed class PublishingTests
{
    private static readonly TimeSpan Settle = TimeSpan.FromSeconds(60);
    private static readonly DateTimeOffset T0 = new(2026, 11, 27, 12, 0, 0, TimeSpan.Zero);

    private static AppCatalog Catalog(TestFolder t, BuildSigner signer) => new(t.Path, Settle, 1024, signer);

    [TestMethod]
    public void Tick_WaitsUntilTheCopyHasSettled_ThenPublishes()
    {
        using var t = new TestFolder();
        using var signer = BuildSigner.Create();
        var catalog = Catalog(t, signer);
        t.Sub("incoming/game1");
        Assert.AreEqual(0, catalog.Tick(T0).Count);
        var app = catalog.Find("game1@win-x64")!;
        Assert.AreEqual(AppActivity.Idle, app.Activity);
        Assert.IsNull(app.ActivityText);
        CollectionAssert.AreEqual(new[] { "linux-arm64", "linux-x64", "win-arm64", "win-x64" }, Directory.GetDirectories(t["incoming/game1"]).Select(Path.GetFileName).Order().ToArray(), "a folder per system");

        t.Write("incoming/game1/win-x64/Game.exe", TestFolder.Random(5000, 1));
        Assert.AreEqual(0, catalog.Tick(T0.AddSeconds(5)).Count);
        Assert.AreEqual(AppActivity.Receiving, app.Activity);
        StringAssert.Contains(app.ActivityText, "1 files");

        t.Write("incoming/game1/win-x64/Game/a.pak", TestFolder.Random(3000, 2));
        Assert.AreEqual(0, catalog.Tick(T0.AddSeconds(50)).Count, "changed again: the clock restarts");
        Assert.AreEqual(0, catalog.Tick(T0.AddSeconds(100)).Count, "only 50 s quiet");
        var due = catalog.Tick(T0.AddSeconds(111));
        Assert.AreEqual(1, due.Count);

        Assert.AreEqual(PublishOutcome.Published, catalog.Publish(due[0]));
        var build = app.Store.Current!;
        Assert.AreEqual("Game.exe", build.Index.Launch);
        Assert.AreEqual(8000, build.Index.TotalSize);
        Assert.IsTrue(BuildSigner.Verify(signer.PublicKey, build.IndexBytes, build.Signature));
        CollectionAssert.AreEqual(File.ReadAllBytes(t["incoming/game1/win-x64/Game/a.pak"]), File.ReadAllBytes(Path.Combine(build.FilesDirectory, "Game", "a.pak")));
        Assert.AreEqual(AppActivity.Idle, app.Activity);
        Assert.AreEqual(100, app.PublishDone * 100 / app.PublishTotal);
        Assert.AreEqual(0, catalog.Tick(T0.AddSeconds(300)).Count, "incoming is what is live: nothing to do");
        Assert.IsNull(app.ActivityText);
    }

    [TestMethod]
    public void Publish_SameFilesAgain_ChangesNothingForPlayers()
    {
        using var t = new TestFolder();
        using var signer = BuildSigner.Create();
        var catalog = Catalog(t, signer);
        t.Write("incoming/g/win-x64/Game.exe", TestFolder.Random(4000, 3));
        catalog.Tick(T0);
        var app = catalog.Find("g@win-x64")!;
        Assert.AreEqual(PublishOutcome.Published, catalog.Publish(catalog.Tick(T0.AddMinutes(2)).Single()));
        string fingerprint = app.Store.Current!.Fingerprint;
        string dir = app.Store.Current.BuildDirectory;

        // The same build copied again: new file times, same bytes.
        File.SetLastWriteTimeUtc(t["incoming/g/win-x64/Game.exe"], DateTime.UtcNow.AddMinutes(1));
        catalog.Tick(T0.AddMinutes(3));
        Assert.AreEqual(PublishOutcome.Unchanged, catalog.Publish(catalog.Tick(T0.AddMinutes(5)).Single()));
        Assert.AreEqual(fingerprint, app.Store.Current!.Fingerprint);
        Assert.AreEqual(dir, app.Store.Current.BuildDirectory);
        Assert.AreEqual(1, Directory.GetDirectories(Path.Combine(t.Path, "apps", "g", "win-x64", "builds")).Length, "the copy was thrown away");
        Assert.AreEqual(0, catalog.Tick(T0.AddMinutes(10)).Count);

        // A real change replaces the build and deletes the old copy.
        t.Write("incoming/g/win-x64/new.txt", "new");
        catalog.Tick(T0.AddMinutes(11));
        Assert.AreEqual(PublishOutcome.Published, catalog.Publish(catalog.Tick(T0.AddMinutes(13)).Single()));
        Assert.AreNotEqual(fingerprint, app.Store.Current!.Fingerprint);
        Assert.IsFalse(Directory.Exists(dir));
    }

    [TestMethod]
    public void Publish_FilesChangingDuringTheCopy_AreNotPublished()
    {
        using var t = new TestFolder();
        using var signer = BuildSigner.Create();
        var catalog = Catalog(t, signer);
        t.Write("incoming/g/win-x64/a.bin", TestFolder.Random(100_000, 4));
        catalog.Tick(T0);
        var app = catalog.Tick(T0.AddMinutes(2)).Single();
        t.Write("incoming/g/win-x64/b.bin", "arrived after the snapshot");
        Assert.AreEqual(PublishOutcome.SourceChanged, app.Store.Publish(app.IncomingDirectory, app.Seen!, signer, 1024));
        Assert.IsNull(app.Store.Current);
        Assert.AreEqual(PublishOutcome.SourceChanged, catalog.Publish(app));
        Assert.AreEqual(AppActivity.Receiving, app.Activity);
        StringAssert.Contains(app.ActivityText, "changed while");
        Assert.AreEqual(0, Directory.GetDirectories(Path.Combine(t.Path, "apps", "g", "win-x64", "builds")).Length, "no half copies left");

        // A file that shrinks or vanishes while it is read counts as "still copying" too.
        File.WriteAllBytes(t["incoming/g/win-x64/a.bin"], new byte[10]);
        // Deleted once, from the first progress report (on Windows a second delete of a file that is still open fails).
        int deleted = 0;
        Assert.AreEqual(PublishOutcome.SourceChanged, app.Store.Publish(app.IncomingDirectory, SourceSnapshot.Take(t["incoming/g/win-x64"]), signer, 1024, _ =>
        {
            if (Interlocked.Exchange(ref deleted, 1) == 0)
            {
                File.Delete(t["incoming/g/win-x64/b.bin"]);
            }
        }));
    }

    [TestMethod]
    public void Catalog_RemembersWhatIsLive_AcrossRestarts()
    {
        using var t = new TestFolder();
        using var signer = BuildSigner.Create();
        var first = Catalog(t, signer);
        t.Write("incoming/g/win-x64/Game.exe", TestFolder.Random(4000, 5));
        first.Tick(T0);
        first.Publish(first.Tick(T0.AddMinutes(2)).Single());
        string fingerprint = first.Find("g@win-x64")!.Store.Current!.Fingerprint;
        Directory.CreateDirectory(Path.Combine(t.Path, "apps", "g", "win-x64", "builds", ".new-leftover"));

        var second = Catalog(t, signer);
        Assert.AreEqual(0, second.Tick(T0.AddMinutes(3)).Count, "already live: not published again");
        Assert.AreEqual(fingerprint, second.Find("g@win-x64")!.Store.Current!.Fingerprint);
        Assert.IsFalse(Directory.Exists(Path.Combine(t.Path, "apps", "g", "win-x64", "builds", ".new-leftover")), "leftovers are cleaned up");

        // Damaged state counts as "no build": the next tick publishes again.
        File.WriteAllText(Path.Combine(t.Path, "apps", "g", "win-x64", "current.json"), "{ not json");
        var third = Catalog(t, signer);
        third.Tick(T0.AddMinutes(4));
        Assert.IsNull(third.Find("g@win-x64")!.Store.Current);
        Assert.AreEqual(1, third.Tick(T0.AddMinutes(6)).Count);
    }

    [TestMethod]
    public void TheOldLayout_IsMovedToABuildPerSystem_KeepingTheBuilds()
    {
        using var t = new TestFolder();
        using var signer = BuildSigner.Create();
        byte[] Exe(ushort machine)
        {
            var bytes = TestFolder.Random(4096, machine);
            bytes[0] = (byte)'M';
            bytes[1] = (byte)'Z';
            BitConverter.GetBytes(0x80).CopyTo(bytes, 0x3C);
            "PE\0\0"u8.CopyTo(bytes.AsSpan(0x80));
            BitConverter.GetBytes(machine).CopyTo(bytes, 0x84);
            return bytes;
        }

        // Publish with today's layout, then rearrange the folders as servers before 1.0.19 had them: a default build
        // (an x64 one) in apps/g and incoming/g, the ARM build in apps/g/platforms/win-arm64 and incoming/g@win-arm64.
        var catalog = Catalog(t, signer);
        t.Write("incoming/g/win-x64/Game.exe", Exe(0x8664));
        t.Write("incoming/g/win-x64/Game_Data/data.bin", TestFolder.Random(5000, 1));
        t.Write("incoming/g/win-arm64/Game.exe", Exe(0xAA64));
        catalog.Tick(T0);
        foreach (var due in catalog.Tick(T0.AddMinutes(2)))
        {
            catalog.Publish(due);
        }

        string x64 = catalog.Find("g@win-x64")!.Store.Current!.Fingerprint, arm = catalog.Find("g@win-arm64")!.Store.Current!.Fingerprint;
        foreach (var entry in Directory.EnumerateFileSystemEntries(t["apps/g/win-x64"]).ToList())
        {
            Directory.Move(entry, Path.Combine(t["apps/g"], Path.GetFileName(entry)));
        }

        Directory.CreateDirectory(t["apps/g/platforms"]);
        Directory.Move(t["apps/g/win-arm64"], t["apps/g/platforms/win-arm64"]);
        Directory.Delete(t["apps/g/win-x64"]);
        foreach (var entry in Directory.EnumerateFileSystemEntries(t["incoming/g/win-x64"]).ToList())
        {
            Directory.Move(entry, Path.Combine(t["incoming/g"], Path.GetFileName(entry)));
        }

        Directory.Move(t["incoming/g/win-arm64"], t["incoming/g@win-arm64"]);
        foreach (string empty in new[] { "win-x64", "linux-x64", "linux-arm64" })
        {
            Directory.Delete(t["incoming/g/" + empty]);
        }

        var restarted = Catalog(t, signer);
        CollectionAssert.AreEquivalent(new[] { "apps/g/platforms/win-arm64 → apps/g/win-arm64", "apps/g (its default build) → apps/g/win-x64", "incoming/g@win-arm64 → incoming/g/win-arm64", "incoming/g → incoming/g/win-x64" }, restarted.Migrated.ToArray());
        Assert.AreEqual(0, restarted.Tick(T0.AddMinutes(3)).Count, "nothing to publish: incoming/ is what is live");
        Assert.AreEqual(0, restarted.Tick(T0.AddMinutes(10)).Count);
        Assert.AreEqual(x64, restarted.Find("g@win-x64")!.Store.Current!.Fingerprint, "the same builds: players stay up to date");
        Assert.AreEqual(arm, restarted.Find("g@win-arm64")!.Store.Current!.Fingerprint);
        Assert.IsTrue(File.Exists(t["incoming/g/win-x64/Game_Data/data.bin"]));
        Assert.IsFalse(Directory.Exists(t["apps/g/platforms"]));
        Assert.IsNull(restarted.FindGame("g")!.Problem);
        Assert.IsEmpty(Catalog(t, signer).Migrated, "once");

        // Files copied into incoming/g itself afterwards are not published; the dashboard says where they belong.
        t.Write("incoming/g/Game.exe", Exe(0x8664));
        restarted.Tick(T0.AddMinutes(11));
        StringAssert.Contains(restarted.FindGame("g")!.Problem, "incoming/g has Game.exe outside its system folders");
    }

    [TestMethod]
    public void ACopyInPublish_WaitsWhileTheSameBuildIsUploaded()
    {
        using var t = new TestFolder();
        using var signer = BuildSigner.Create();
        var catalog = Catalog(t, signer);
        t.Write("incoming/g/win-x64/Game.exe", TestFolder.Random(4000, 6));
        catalog.Tick(T0);
        var due = catalog.Tick(T0.AddMinutes(2)).Single();

        // Queued for publishing, and then an upload of the same build starts before the worker gets to it.
        var receiver = new Uploading.UploadReceiver(catalog, signer, 1);
        var index = new Index.BuildIndex(1024, BuildIndexer.HashFolder(t["incoming/g/win-x64"], null, 1024));
        receiver.Start("g@win-x64", index.ToBytes());
        Assert.AreEqual(PublishOutcome.Busy, catalog.Publish(due));
        Assert.AreEqual(AppActivity.Uploading, due.Activity, "the upload carries on");
        Assert.IsNull(due.Store.Current);
    }

    [TestMethod]
    public void ADanglingLink_InIncoming_IsLeftOut()
    {
        if (OperatingSystem.IsWindows())
        {
            return; // creating symbolic links needs extra rights there
        }

        using var t = new TestFolder();
        using var signer = BuildSigner.Create();
        var catalog = Catalog(t, signer);
        t.Write("incoming/g/win-x64/Game.exe", TestFolder.Random(4000, 7));
        File.CreateSymbolicLink(t["incoming/g/win-x64/gone.bin"], t["nowhere/gone.bin"]);
        catalog.Tick(T0);
        Assert.AreEqual(PublishOutcome.Published, catalog.Publish(catalog.Tick(T0.AddMinutes(2)).Single()));
        Assert.AreEqual(1, catalog.Find("g@win-x64")!.Store.Current!.Index.Files.Count, "only the real file");
        Assert.AreEqual(0, catalog.Tick(T0.AddMinutes(10)).Count, "and it is not published again and again");
    }

    [TestMethod]
    public void Settings_NameAndProgram_ApplyWithoutRehashing()
    {
        using var t = new TestFolder();
        using var signer = BuildSigner.Create();
        var catalog = Catalog(t, signer);
        t.Write("incoming/g/win-x64/A.exe", "a");
        t.Write("incoming/g/win-x64/B.exe", "b");
        catalog.Tick(T0);
        var app = catalog.Find("g@win-x64")!;
        catalog.Publish(catalog.Tick(T0.AddMinutes(2)).Single());
        Assert.IsNull(app.Store.Current!.Index.Launch);
        StringAssert.Contains(app.Problem, "several programs");
        Assert.AreEqual("g", app.DisplayName);
        string before = app.Store.Current.Fingerprint;

        t.Write("apps/g/settings.json", """{ "displayName": "Unreal Game", "launch": "B.exe", "arguments": "-log", /* comments are fine */ }""");
        File.SetLastWriteTimeUtc(t["apps/g/settings.json"], DateTime.UtcNow.AddSeconds(5));
        catalog.Tick(T0.AddMinutes(3));
        Assert.AreEqual("Unreal Game", app.DisplayName);
        Assert.AreEqual("B.exe", app.Store.Current!.Index.Launch);
        Assert.AreEqual("-log", app.Store.Current.Index.Arguments);
        Assert.AreNotEqual(before, app.Store.Current.Fingerprint);
        Assert.IsNull(app.Problem);
        Assert.IsTrue(BuildSigner.Verify(signer.PublicKey, app.Store.Current.IndexBytes, app.Store.Current.Signature));
        Assert.AreEqual(app.Store.Current.Fingerprint, new AppBuildStore("g@win-x64", t["apps/g/win-x64"], t["apps/g"], "win-x64").Current!.Fingerprint, "saved");

        t.Write("apps/g/settings.json", "{ broken");
        File.SetLastWriteTimeUtc(t["apps/g/settings.json"], DateTime.UtcNow.AddSeconds(10));
        catalog.Tick(T0.AddMinutes(4));
        StringAssert.Contains(app.Problem, "could not be read");
        Assert.AreEqual("g", app.DisplayName);
    }

    [TestMethod]
    public void Catalog_SkipsBadNames_AndRetriesFailuresOnlyAfterAChange()
    {
        using var t = new TestFolder();
        using var signer = BuildSigner.Create();
        var catalog = Catalog(t, signer);
        t.Sub("incoming/bad name");
        t.Sub("incoming/.hidden");
        catalog.Tick(T0);
        Assert.AreEqual(0, catalog.Apps.Count);
        Assert.IsTrue(AppCatalog.IsValidName("Game_1.x-y"));
        Assert.IsFalse(AppCatalog.IsValidName(new string('a', 65)));

        t.Write("incoming/g/win-x64/a.bin", "x");
        catalog.Tick(T0);
        var app = catalog.Tick(T0.AddMinutes(2)).Single();
        t.Sub("apps/g/win-x64");
        File.WriteAllText(Path.Combine(t.Path, "apps", "g", "win-x64", "builds"), "a file where the builds folder should be");
        Assert.AreEqual(PublishOutcome.SourceChanged, catalog.Publish(app));
        Assert.AreEqual(AppActivity.Failed, app.Activity);
        StringAssert.Contains(app.ActivityText, "Publishing failed");
        Assert.AreEqual(0, catalog.Tick(T0.AddMinutes(10)).Count, "not retried with the same files");
        File.Delete(Path.Combine(t.Path, "apps", "g", "win-x64", "builds"));
        t.Write("incoming/g/win-x64/b.bin", "y");
        catalog.Tick(T0.AddMinutes(11));
        Assert.AreEqual(1, catalog.Tick(T0.AddMinutes(13)).Count, "retried after a change");
    }

    [TestMethod]
    public void Snapshot_SeesSizesAndTimes()
    {
        using var t = new TestFolder();
        Assert.IsTrue(SourceSnapshot.Take(t["missing"]).IsEmpty);
        t.Write("a", "1");
        var one = SourceSnapshot.Take(t.Path);
        Assert.AreEqual(one.Hash, SourceSnapshot.Take(t.Path).Hash);
        File.SetLastWriteTimeUtc(t["a"], new DateTime(2000, 1, 1, 0, 0, 0, DateTimeKind.Utc));
        Assert.AreNotEqual(one.Hash, SourceSnapshot.Take(t.Path).Hash);
        Assert.AreEqual(1, one.TotalSize);
    }
}
