using DeveUpdater.Core.Uploading;
using DeveUpdater.Tests;

namespace DeveUpdater.Core.Tests.IO;

[TestClass]
public sealed class FileLinksTests
{
    [TestMethod]
    public void TheNamesOfOneLinkedFile_HaveOneIdentity()
    {
        using var t = new TestFolder();
        t.Write("a.bin", TestFolder.Random(10_000, 1));
        t.Write("b.bin", TestFolder.Random(10_000, 1));
        Assert.IsTrue(FileLinks.LinkOrCopy(t["a.bin"], t["sub/linked.bin"]));

        var a = FileLinks.IdentityOf(t["a.bin"]);
        var linked = FileLinks.IdentityOf(t["sub/linked.bin"]);
        var b = FileLinks.IdentityOf(t["b.bin"]);
        Assert.IsNotNull(a);
        Assert.IsTrue(a.Value.SameAs(linked!.Value), "a link is the same data");
        Assert.IsFalse(a.Value.SameAs(b!.Value), "the same bytes in another file are other data");
        Assert.AreEqual(10_000, a.Value.Size);
        Assert.AreEqual(2, FileLinks.IdentityOf(t["a.bin"])!.Value.Links);
        Assert.IsNull(FileLinks.IdentityOf(t["missing.bin"]));
    }

    [TestMethod]
    public void TryReplaceWithLink_ReplacesTheFile_OnlyWhenTheOtherIsThere()
    {
        using var t = new TestFolder();
        var data = TestFolder.Random(10_000, 2);
        t.Write("published.bin", data);
        t.Write("copy.bin", data);

        Assert.IsTrue(FileLinks.TryReplaceWithLink(t["published.bin"], t["copy.bin"], orCopy: false));
        Assert.IsTrue(FileLinks.IdentityOf(t["copy.bin"])!.Value.SameAs(FileLinks.IdentityOf(t["published.bin"])!.Value));
        CollectionAssert.AreEqual(data, File.ReadAllBytes(t["copy.bin"]));

        t.Write("mine.bin", data);
        Assert.IsFalse(FileLinks.TryReplaceWithLink(t["gone.bin"], t["mine.bin"], orCopy: true), "nothing to link to");
        CollectionAssert.AreEqual(data, File.ReadAllBytes(t["mine.bin"]), "the file stays as it was");
        CollectionAssert.AreEquivalent(new[] { "copy.bin", "mine.bin", "published.bin" }, Directory.GetFiles(t.Path).Select(Path.GetFileName).ToArray(), "no temporary file is left");

        Assert.IsTrue(FileLinks.TryReplaceWithLink(t["published.bin"], t["new/folder/file.bin"], orCopy: false), "a file that is not there yet");
        CollectionAssert.AreEqual(data, File.ReadAllBytes(t["new/folder/file.bin"]));
    }
}
