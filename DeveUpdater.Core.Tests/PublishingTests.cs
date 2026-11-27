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
        var app = catalog.Find("game1")!;
        Assert.AreEqual(AppActivity.Idle, app.Activity);
        StringAssert.Contains(app.ActivityText, "Waiting for a build");

        t.Write("incoming/game1/Game.exe", TestFolder.Random(5000, 1));
        Assert.AreEqual(0, catalog.Tick(T0.AddSeconds(5)).Count);
        Assert.AreEqual(AppActivity.Receiving, app.Activity);
        StringAssert.Contains(app.ActivityText, "1 files");

        t.Write("incoming/game1/Game/a.pak", TestFolder.Random(3000, 2));
        Assert.AreEqual(0, catalog.Tick(T0.AddSeconds(50)).Count, "changed again: the clock restarts");
        Assert.AreEqual(0, catalog.Tick(T0.AddSeconds(100)).Count, "only 50 s quiet");
        var due = catalog.Tick(T0.AddSeconds(111));
        Assert.AreEqual(1, due.Count);

        Assert.AreEqual(PublishOutcome.Published, catalog.Publish(due[0]));
        var build = app.Store.Current!;
        Assert.AreEqual("Game.exe", build.Index.Launch);
        Assert.AreEqual(8000, build.Index.TotalSize);
        Assert.IsTrue(BuildSigner.Verify(signer.PublicKey, build.IndexBytes, build.Signature));
        CollectionAssert.AreEqual(File.ReadAllBytes(t["incoming/game1/Game/a.pak"]), File.ReadAllBytes(Path.Combine(build.FilesDirectory, "Game", "a.pak")));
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
        t.Write("incoming/g/Game.exe", TestFolder.Random(4000, 3));
        catalog.Tick(T0);
        var app = catalog.Find("g")!;
        Assert.AreEqual(PublishOutcome.Published, catalog.Publish(catalog.Tick(T0.AddMinutes(2)).Single()));
        string fingerprint = app.Store.Current!.Fingerprint;
        string dir = app.Store.Current.BuildDirectory;

        // The same build copied again: new file times, same bytes.
        File.SetLastWriteTimeUtc(t["incoming/g/Game.exe"], DateTime.UtcNow.AddMinutes(1));
        catalog.Tick(T0.AddMinutes(3));
        Assert.AreEqual(PublishOutcome.Unchanged, catalog.Publish(catalog.Tick(T0.AddMinutes(5)).Single()));
        Assert.AreEqual(fingerprint, app.Store.Current!.Fingerprint);
        Assert.AreEqual(dir, app.Store.Current.BuildDirectory);
        Assert.AreEqual(1, Directory.GetDirectories(Path.Combine(t.Path, "apps", "g", "builds")).Length, "the copy was thrown away");
        Assert.AreEqual(0, catalog.Tick(T0.AddMinutes(10)).Count);

        // A real change replaces the build and deletes the old copy.
        t.Write("incoming/g/new.txt", "new");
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
        t.Write("incoming/g/a.bin", TestFolder.Random(100_000, 4));
        catalog.Tick(T0);
        var app = catalog.Tick(T0.AddMinutes(2)).Single();
        t.Write("incoming/g/b.bin", "arrived after the snapshot");
        Assert.AreEqual(PublishOutcome.SourceChanged, app.Store.Publish(app.IncomingDirectory, app.Seen!, signer, 1024));
        Assert.IsNull(app.Store.Current);
        Assert.AreEqual(PublishOutcome.SourceChanged, catalog.Publish(app));
        Assert.AreEqual(AppActivity.Receiving, app.Activity);
        StringAssert.Contains(app.ActivityText, "changed while");
        Assert.AreEqual(0, Directory.GetDirectories(Path.Combine(t.Path, "apps", "g", "builds")).Length, "no half copies left");

        // A file that shrinks or vanishes while it is read counts as "still copying" too.
        File.WriteAllBytes(t["incoming/g/a.bin"], new byte[10]);
        // Deleted once, from the first progress report (on Windows a second delete of a file that is still open fails).
        int deleted = 0;
        Assert.AreEqual(PublishOutcome.SourceChanged, app.Store.Publish(app.IncomingDirectory, SourceSnapshot.Take(t["incoming/g"]), signer, 1024, _ =>
        {
            if (Interlocked.Exchange(ref deleted, 1) == 0)
            {
                File.Delete(t["incoming/g/b.bin"]);
            }
        }));
    }

    [TestMethod]
    public void Catalog_RemembersWhatIsLive_AcrossRestarts()
    {
        using var t = new TestFolder();
        using var signer = BuildSigner.Create();
        var first = Catalog(t, signer);
        t.Write("incoming/g/Game.exe", TestFolder.Random(4000, 5));
        first.Tick(T0);
        first.Publish(first.Tick(T0.AddMinutes(2)).Single());
        string fingerprint = first.Find("g")!.Store.Current!.Fingerprint;
        Directory.CreateDirectory(Path.Combine(t.Path, "apps", "g", "builds", ".new-leftover"));

        var second = Catalog(t, signer);
        Assert.AreEqual(0, second.Tick(T0.AddMinutes(3)).Count, "already live: not published again");
        Assert.AreEqual(fingerprint, second.Find("g")!.Store.Current!.Fingerprint);
        Assert.IsFalse(Directory.Exists(Path.Combine(t.Path, "apps", "g", "builds", ".new-leftover")), "leftovers are cleaned up");

        // Damaged state counts as "no build": the next tick publishes again.
        File.WriteAllText(Path.Combine(t.Path, "apps", "g", "current.json"), "{ not json");
        var third = Catalog(t, signer);
        third.Tick(T0.AddMinutes(4));
        Assert.IsNull(third.Find("g")!.Store.Current);
        Assert.AreEqual(1, third.Tick(T0.AddMinutes(6)).Count);
    }

    [TestMethod]
    public void Settings_NameAndProgram_ApplyWithoutRehashing()
    {
        using var t = new TestFolder();
        using var signer = BuildSigner.Create();
        var catalog = Catalog(t, signer);
        t.Write("incoming/g/A.exe", "a");
        t.Write("incoming/g/B.exe", "b");
        catalog.Tick(T0);
        var app = catalog.Find("g")!;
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
        Assert.AreEqual(app.Store.Current.Fingerprint, new AppBuildStore("g", t["apps/g"]).Current!.Fingerprint, "saved");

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

        t.Write("incoming/g/a.bin", "x");
        catalog.Tick(T0);
        var app = catalog.Tick(T0.AddMinutes(2)).Single();
        t.Sub("apps/g");
        File.WriteAllText(Path.Combine(t.Path, "apps", "g", "builds"), "a file where the builds folder should be");
        Assert.AreEqual(PublishOutcome.SourceChanged, catalog.Publish(app));
        Assert.AreEqual(AppActivity.Failed, app.Activity);
        StringAssert.Contains(app.ActivityText, "Publishing failed");
        Assert.AreEqual(0, catalog.Tick(T0.AddMinutes(10)).Count, "not retried with the same files");
        File.Delete(Path.Combine(t.Path, "apps", "g", "builds"));
        t.Write("incoming/g/b.bin", "y");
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
