using DeveUpdater.Core.Client;
using DeveUpdater.Core.Index;
using DeveUpdater.Core.Publishing;
using DeveUpdater.Tests;

namespace DeveUpdater.Core.Tests;

[TestClass]
public sealed class StagedFilesTests
{
    [TestMethod]
    public void EachNewFile_IsReportedOnce_WhenItsLastBlockIsInPlace()
    {
        const int Block = 1024;
        using var t = new TestFolder();
        var moved = TestFolder.Random(2500, 1);
        var twice = TestFolder.Random(Block, 2);
        t.Write("build/new.bin", TestFolder.Random(3000, 3));             // downloaded
        t.Write("build/moved.bin", moved);                                  // copied from a file the player has
        t.Write("build/twice.bin", [.. twice, .. twice]);                   // its second block repeats the first
        t.Write("install/old.bin", moved);
        var index = new BuildIndex(Block, BuildIndexer.HashFolder(t["build"], null, Block));
        var old = new FileInfo(t["install/old.bin"]);
        var state = new InstallState { Files = [new InstalledFile("old.bin", old.Length, old.LastWriteTimeUtc.Ticks, index.Find("moved.bin")!.HashHex)] };
        var plan = UpdatePlanner.Plan(index, index.ToBytes(), [], t["install"], state, [], false, 1);
        int IndexOf(string path) => plan.Files.Select((f, i) => (f, i)).Single(x => x.f.File.Path == path).i;

        using var staged = StagedFiles.Create(plan, t["staging"]);
        var completed = new List<string>();
        staged.WhenComplete(plan, f => completed.Add(plan.Files[f].File.Path));

        // The blocks that are downloaded: the file is complete with its last one, and only once.
        int fresh = IndexOf("new.bin");
        var data = File.ReadAllBytes(t["build/new.bin"]);
        for (int k = 0; k < plan.Files[fresh].Blocks.Length; k++)
        {
            Assert.IsEmpty(completed, "not before its last block");
            Assert.IsTrue(BlockAssembly.WriteVerified(plan, staged, fresh, k, data.AsSpan(k * Block, plan.Files[fresh].File.BlockLength(k, Block))));
        }

        staged.BlockReady(fresh, 0);
        CollectionAssert.AreEqual(new[] { "new.bin" }, completed, "a block reported twice counts once");

        // The blocks copied from the player's files.
        Assert.IsEmpty(BlockAssembly.CopyLocalBlocks(plan, staged, 1));
        CollectionAssert.AreEqual(new[] { "new.bin", "moved.bin" }, completed);

        // A file with a repeated block is completed at the very end (CopyRepeatedBlocks): not reported.
        int repeated = IndexOf("twice.bin");
        Assert.IsTrue(BlockAssembly.WriteVerified(plan, staged, repeated, 0, twice));
        BlockAssembly.CopyRepeatedBlocks(plan, staged);
        CollectionAssert.AreEqual(new[] { "new.bin", "moved.bin" }, completed);
    }
}
