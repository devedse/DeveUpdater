using DeveUpdater.Core.Index;
using DeveUpdater.Core.Publishing;

namespace DeveUpdater.Core.Tests;

using DeveUpdater.Tests;

[TestClass]
public sealed class IndexTests
{
    private const int Block = 1024;

    private static IReadOnlyList<IndexedFile> Hash(string folder) => BuildIndexer.HashFolder(folder, null, Block);

    [TestMethod]
    public void HashFolder_CutsFilesIntoBlocks_AndTheIndexRoundTrips()
    {
        using var t = new TestFolder();
        t.Write("Game.exe", TestFolder.Random(3000, 1));
        t.Write("Game/Content/a.pak", TestFolder.Random(2048, 2));
        t.Write("Game/empty.txt", []);
        var files = Hash(t.Path);

        Assert.AreEqual(3, files.Count);
        CollectionAssert.AreEqual(new[] { "Game.exe", "Game/Content/a.pak", "Game/empty.txt" }, files.Select(f => f.Path).ToArray());
        Assert.AreEqual(3, files[0].Blocks.Count, "3000 bytes = 2 full blocks + a 952-byte block");
        Assert.AreEqual(952, files[0].BlockLength(2, Block));
        Assert.AreEqual(2, files[1].Blocks.Count);
        Assert.AreEqual(0, files[2].Blocks.Count);
        Assert.AreEqual(BlockHash.Of(TestFolder.Random(3000, 1).AsSpan(2048)), files[0].Blocks[2]);

        var index = new BuildIndex(Block, files, "Game.exe", "-windowed");
        var back = BuildIndex.Parse(index.ToBytes());
        Assert.AreEqual(index.Fingerprint, back.Fingerprint);
        Assert.AreEqual("Game.exe", back.Launch);
        Assert.AreEqual("-windowed", back.Arguments);
        Assert.AreEqual(5048, back.TotalSize);
        Assert.AreEqual(5, back.TotalBlocks);
        CollectionAssert.AreEqual(files[0].Hash, back.Find("Game.exe")!.Hash);
        Assert.IsNull(back.Find("nope"));
        Assert.AreEqual(32, back.Fingerprint.Length);
    }

    [TestMethod]
    public void Fingerprint_IsDeterministic_AndChangesOnlyWithContentOrLaunch()
    {
        using var a = new TestFolder();
        using var b = new TestFolder();
        foreach (var t in new[] { a, b })
        {
            t.Write("z.bin", TestFolder.Random(5000, 3));
            t.Write("A/b.bin", TestFolder.Random(100, 4));
        }

        File.SetLastWriteTimeUtc(b["z.bin"], new DateTime(2001, 1, 1, 0, 0, 0, DateTimeKind.Utc));
        string fa = new BuildIndex(Block, Hash(a.Path)).Fingerprint;
        Assert.AreEqual(fa, new BuildIndex(Block, Hash(b.Path)).Fingerprint, "same bytes, other folder and file times");
        CollectionAssert.AreEqual(new BuildIndex(Block, Hash(a.Path)).ToBytes(), new BuildIndex(Block, Hash(b.Path).Reverse()).ToBytes(), "order of the input does not matter");
        Assert.AreNotEqual(fa, new BuildIndex(Block, Hash(a.Path), "z.bin").Fingerprint, "another program to start");
        Assert.AreNotEqual(fa, new BuildIndex(2048, BuildIndexer.HashFolder(a.Path, null, 2048)).Fingerprint, "another block size");
        b.Write("A/b.bin", TestFolder.Random(100, 5));
        Assert.AreNotEqual(fa, new BuildIndex(Block, Hash(b.Path)).Fingerprint, "other content");
    }

    [TestMethod]
    public void HashFolder_CopiesExactlyWhatItHashed()
    {
        using var t = new TestFolder();
        var big = TestFolder.Random((5 << 20) + 17, 6); // more than one 4 MiB chunk
        t.Write("src/big.pak", big);
        t.Write("src/x/y/small.ini", "[x]\n");
        t.Write("src/empty", []);
        long progress = 0;
        var files = BuildIndexer.HashFolder(t["src"], t["copy"], Block, 3, n => Interlocked.Add(ref progress, n));
        CollectionAssert.AreEqual(big, File.ReadAllBytes(t["copy/big.pak"]));
        Assert.AreEqual("[x]\n", File.ReadAllText(t["copy/x/y/small.ini"]));
        Assert.AreEqual(0, new FileInfo(t["copy/empty"]).Length);
        Assert.AreEqual(big.Length + 4, progress);
        Assert.AreEqual(new BuildIndex(Block, files).Fingerprint, new BuildIndex(Block, Hash(t["copy"])).Fingerprint);
    }

    [TestMethod]
    public void Parse_RejectsDamagedOrForeignData()
    {
        using var t = new TestFolder();
        t.Write("a.bin", TestFolder.Random(2500, 7));
        byte[] good = new BuildIndex(Block, Hash(t.Path)).ToBytes();

        void Rejected(byte[] data, string why) => Assert.ThrowsExactly<InvalidDataException>(() => BuildIndex.Parse(data), why);
        Rejected(good[..^1], "truncated");
        Rejected([.. good, 0], "extra byte");
        Rejected("NotAnIndexAtAll!"u8.ToArray(), "wrong magic");
        var newer = (byte[])good.Clone();
        newer[16] = 2;
        Rejected(newer, "newer format");
        var badBlockSize = (byte[])good.Clone();
        badBlockSize[20] = 1; badBlockSize[21] = 0;
        Rejected(badBlockSize, "block size 1");
        var hugeCount = (byte[])good.Clone();
        int countAt = good.Length - (3 * 24) - 4;
        hugeCount[countAt + 3] = 0x7F;
        Rejected(hugeCount, "more blocks than bytes left");

        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => new BuildIndex(100, []));
        var file = Hash(t.Path)[0];
        Assert.ThrowsExactly<InvalidDataException>(() => new BuildIndex(Block, [file, file]), "listed twice");
        Assert.ThrowsExactly<InvalidDataException>(() => new BuildIndex(Block, [file with { Size = 99999 }]), "block count does not fit the size");
        Assert.ThrowsExactly<InvalidDataException>(() => new BuildIndex(Block, [file], "missing.exe"), "launch not in the build");
        Assert.ThrowsExactly<InvalidDataException>(() => new BuildIndex(Block, [file with { Path = "../evil" }]));
    }

    [TestMethod]
    public void BuildPaths_OrderAndSafety()
    {
        Assert.IsLessThan(0, BuildPaths.Compare("A", "a"), "byte order: upper case first");
        Assert.IsLessThan(0, BuildPaths.Compare("a/b", "a0"), "'/' (0x2F) sorts before '0' (0x30)");
        Assert.IsLessThan(0, BuildPaths.Compare("\uFF21", "\U0001F600"), "UTF-8 order, not UTF-16 order");
        Assert.AreEqual(0, BuildPaths.Compare(null, null));
        Assert.IsLessThan(0, BuildPaths.Compare(null, "a"));
        Assert.IsGreaterThan(0, BuildPaths.Compare("a", null));
        string longName = new('x', 300);
        Assert.IsGreaterThan(0, BuildPaths.Compare(longName + "b", longName + "a"));

        foreach (var bad in new[] { "", "/abs", "C:/x", "a//b", "a/./b", "../x", "a/..", "a\\b", "a\0b" })
        {
            Assert.IsFalse(BuildPaths.IsValid(bad, out var reason), bad);
            Assert.IsFalse(string.IsNullOrEmpty(reason));
            Assert.ThrowsExactly<InvalidDataException>(() => BuildPaths.Validate(bad));
        }

        Assert.IsTrue(BuildPaths.IsValid("Game/..pak/x.y", out _));
        Assert.AreEqual(Path.Combine("/root", "a", "b"), BuildPaths.Combine("/root", "a/b"));
        Assert.AreEqual("a/b", BuildPaths.Relative("/root", Path.Combine("/root", "a", "b")));

        // A "~" (a short name on Windows, like PROGRA~1) is part of the name like any other character, also in the folder's.
        Assert.AreEqual(Path.Combine("/ro~1", "a~1", "b~2.pak"), BuildPaths.Combine("/ro~1", "a~1/b~2.pak"));
        Assert.ThrowsExactly<InvalidDataException>(() => BuildPaths.Combine("/ro~1", "a~1/../../x~1"));
    }

    [TestMethod]
    public void BuildPaths_RejectWhatWindowsWouldTurnIntoSomethingElse()
    {
        // A drive in the middle ("Game/C:/…" becomes C:\… on Windows), NTFS streams ("a/b:c"), device names with or
        // without an extension, and names Windows trims ("a." is "a", "..." the parent folder).
        foreach (var bad in new[] { "Game/C:/Windows/x.dll", "a/b:c", "a:", "CON", "nul.txt", "Game/aux", "Game/Com1.log", "lpt9.dat.bak", "Game/COM\u00B9", "nul .txt", "a/foo.", "a/foo ", "a /b", "a/..." })
        {
            Assert.IsFalse(BuildPaths.IsValid(bad, out var reason), bad);
            Assert.IsFalse(string.IsNullOrEmpty(reason));
            Assert.ThrowsExactly<InvalidDataException>(() => BuildPaths.Combine("/root", bad), bad);
        }

        foreach (var good in new[] { "Game/console.txt", "Game/nullable.dll", "COM10", "LPT", "auxiliary/x", "Game/.pak", ".hidden", "a b/c d.txt", "Game/con-fig.ini" })
        {
            Assert.IsTrue(BuildPaths.IsValid(good, out var reason), $"{good}: {reason}");
        }

        string root = Path.Combine(Path.GetTempPath(), "root");
        Assert.AreEqual(Path.Combine(root, "Game", "x.dll"), BuildPaths.Combine(root, "Game/x.dll"));
        Assert.AreEqual(Path.Combine(root, "Game", "x.dll"), BuildPaths.Combine(root + Path.DirectorySeparatorChar, "Game/x.dll"));
        string top = Path.GetPathRoot(root)!;
        Assert.AreEqual(top + "x.dll", BuildPaths.Combine(top, "x.dll"), "a drive's root works too");
    }

    [TestMethod]
    public void IgnoreList_WorksLikeAGitignore()
    {
        var list = IgnoreList.Parse("""
            # Written by the game:
            Saved/
            *.log
            /Top/Only/
            **/Crashes/
            Engine/**/*.pdb
            !Saved/keep.ini
            \Back\Slashes\
            """);
        Assert.AreEqual(7, list.Count);
        Assert.IsTrue(list.IsIgnored("Lowbeam/Saved/Logs/Lowbeam.log"), "a folder anywhere, and everything in it");
        Assert.IsTrue(list.IsIgnored("Saved/Config/Windows/GameUserSettings.ini"));
        Assert.IsTrue(list.IsIgnored("lowbeam/saved/x.txt"), "upper and lower case do not matter");
        Assert.IsFalse(list.IsIgnored("Lowbeam/SavedGames/x.txt"), "a whole folder name only");
        Assert.IsFalse(list.IsIgnored("Lowbeam/Saved"), "Saved/ means a folder: a file called Saved stays");
        Assert.IsTrue(list.IsIgnored("anything.log"));
        Assert.IsTrue(list.IsIgnored("a/b/c.log"), "* within a folder name, at any depth");
        Assert.IsTrue(list.IsIgnored("Top/Only/x.bin"));
        Assert.IsFalse(list.IsIgnored("Deeper/Top/Only/x.bin"), "a leading / counts from the top");
        Assert.IsTrue(list.IsIgnored("Engine/Binaries/Win64/Crashes/dump.dmp"));
        Assert.IsTrue(list.IsIgnored("Engine/Binaries/Win64/x.pdb"), "** spans folders");
        Assert.IsFalse(list.IsIgnored("Game/x.pdb"));
        Assert.IsFalse(list.IsIgnored("Saved/keep.ini"), "! makes an exception");
        Assert.IsTrue(list.IsIgnored("Back/Slashes/x"), "backslashes work too");
        Assert.IsFalse(list.IsIgnored("Lowbeam/Content/Paks/Lowbeam-Windows.pak"));
        Assert.IsFalse(IgnoreList.Empty.IsIgnored("Saved/x"));
        Assert.AreEqual(0, IgnoreList.Parse("  \n# only a comment\n").Count);
        Assert.AreEqual(0, IgnoreList.Parse("/\n!\n").Count, "nothing left after the slashes: no rule");
        Assert.AreEqual(0, IgnoreList.Load("/nonexistent/.dupignore").Count);
    }

    [TestMethod]
    public void ExecutableDetector_KnowsProgramsAndScripts()
    {
        Assert.IsTrue(ExecutableDetector.LooksExecutable([0x7F, (byte)'E', (byte)'L', (byte)'F', 2]));
        Assert.IsTrue(ExecutableDetector.LooksExecutable("#!/bin/sh\n"u8));
        Assert.IsTrue(ExecutableDetector.LooksExecutable([0xCF, 0xFA, 0xED, 0xFE]));
        Assert.IsFalse(ExecutableDetector.LooksExecutable("MZ\x90\0"u8), "a Windows program needs no mark");
        Assert.IsFalse(ExecutableDetector.LooksExecutable("#"u8));
        Assert.IsFalse(ExecutableDetector.LooksExecutable([]));

        using var t = new TestFolder();
        t.Write("Game.sh", "#!/bin/sh\necho hi\n");
        t.Write("data.pak", "PAK!");
        var files = Hash(t.Path);
        Assert.IsTrue(files.Single(f => f.Path == "Game.sh").Executable);
        Assert.IsFalse(files.Single(f => f.Path == "data.pak").Executable);
    }

    [TestMethod]
    public void LaunchDetector_PicksTheOnlyProgramOrAsks()
    {
        IndexedFile F(string path, bool exe = false) => new(path, 0, exe, []);
        Assert.AreEqual("Game.exe", LaunchDetector.Choose([F("Game.exe"), F("Engine/Binaries/Win64/CrashReportClient.exe"), F("a.pak")], null, out var p1));
        Assert.IsNull(p1);
        Assert.AreEqual("Game.sh", LaunchDetector.Choose([F("Game.sh", true), F("Game/Binaries/Linux/Game", true)], null, out _));
        Assert.IsNull(LaunchDetector.Choose([F("A.exe"), F("B.exe")], null, out var p2));
        StringAssert.Contains(p2, "several programs");
        Assert.IsNull(LaunchDetector.Choose([F("readme.txt")], null, out var p3));
        StringAssert.Contains(p3, "no program");
        Assert.AreEqual("Game/Binaries/Win64/Game-Win64-Shipping.exe", LaunchDetector.Choose([F("A.exe"), F("Game/Binaries/Win64/Game-Win64-Shipping.exe")], "\\Game\\Binaries\\Win64\\Game-Win64-Shipping.exe", out _));
        Assert.AreEqual("A.exe", LaunchDetector.Choose([F("A.exe")], "missing.exe", out var p4), "falls back to the guess");
        StringAssert.Contains(p4, "not part of the build");
        Assert.AreEqual("Game.x86_64", LaunchDetector.Choose([F("Game.x86_64", true), F("UnityPlayer.so", true), F("libfmod.so.13", true), F("Game_Data/data.unity3d")], null, out var p5), "a Unity Linux build: the libraries are not programs");
        Assert.IsNull(p5);

        // Godot (MyGame.exe and its console version), Unity, installers of what a game needs: the game.
        Assert.AreEqual("Tichmuv.exe", LaunchDetector.Choose([F("Tichmuv.exe"), F("Tichmuv.console.exe"), F("Tichmuv.pck")], null, out _));
        Assert.AreEqual("Game.exe", LaunchDetector.Choose([F("Game.exe"), F("UnityCrashHandler64.exe"), F("UE4PrereqSetup_x64.exe"), F("vc_redist.x64.exe")], null, out _));

        // A build that is all in one folder (a zip unpacked into its own folder): the program in there.
        Assert.AreEqual("The Broken Wheel/Wheel.exe", LaunchDetector.Choose([F("The Broken Wheel/Wheel.exe"), F("The Broken Wheel/Wheel_Data/a.assets"), F("The Broken Wheel/UnityCrashHandler64.exe")], null, out var p6));
        Assert.IsNull(p6);

        // When it cannot tell: which programs there are, and how to choose.
        Assert.IsNull(LaunchDetector.Choose([F("Game/Binaries/Win64/Game.exe"), F("Tools/Editor.exe"), F("readme.txt")], null, out var p7));
        StringAssert.Contains(p7, "Programs in the build: Tools/Editor.exe, Game/Binaries/Win64/Game.exe.", "the shallowest first");
        StringAssert.Contains(p7, "--launch");
    }

    [TestMethod]
    public void Signer_SignsAndVerifies_AndKeepsItsKey()
    {
        using var t = new TestFolder();
        byte[] data = "index bytes"u8.ToArray();
        string keyPath = t["server/signing-key.pem"];
        byte[] publicKey, signature;
        using (var signer = BuildSigner.LoadOrCreate(keyPath))
        {
            publicKey = signer.PublicKey;
            signature = signer.Sign(data);
        }

        Assert.AreEqual(64, signature.Length);
        Assert.IsTrue(BuildSigner.Verify(publicKey, data, signature));
        Assert.IsFalse(BuildSigner.Verify(publicKey, "other bytes"u8, signature), "tampered data");
        using var other = BuildSigner.Create();
        Assert.IsFalse(BuildSigner.Verify(other.PublicKey, data, signature), "another server's key");
        Assert.IsFalse(BuildSigner.Verify([1, 2, 3], data, signature), "not a key");
        using var reloaded = BuildSigner.LoadOrCreate(keyPath);
        CollectionAssert.AreEqual(publicKey, reloaded.PublicKey, "the key is kept");
        if (!OperatingSystem.IsWindows())
        {
            Assert.AreEqual(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(keyPath));
        }
    }

    [TestMethod]
    public void Format_SaysSizesAndTimesInWords()
    {
        Assert.AreEqual("999 bytes", Format.Bytes(999));
        Assert.AreEqual("1.5 KB", Format.Bytes(1500));
        Assert.AreEqual("412 MB", Format.Bytes(412_000_000));
        Assert.AreEqual("8.1 GB", Format.Bytes(8_100_000_000));
        Assert.AreEqual("less than a second", Format.Duration(TimeSpan.FromMilliseconds(300)));
        Assert.AreEqual("45 s", Format.Duration(TimeSpan.FromSeconds(44.2)));
        Assert.AreEqual("3 min", Format.Duration(TimeSpan.FromMinutes(3.2)));
        Assert.AreEqual("2 h 5 min", Format.Duration(TimeSpan.FromMinutes(125)));
    }
}
