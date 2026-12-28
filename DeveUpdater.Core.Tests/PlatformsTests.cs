using DeveUpdater.Core.Publishing;
using DeveUpdater.Tests;

namespace DeveUpdater.Core.Tests;

[TestClass]
public sealed class PlatformsTests
{
    [TestMethod]
    public void TryParse_TakesWhatPeopleType()
    {
        foreach (var (text, expected) in new (string, string?)[]
        {
            ("win-x64", "win-x64"), ("windows", "win-x64"), ("Windows", "win-x64"), ("win", "win-x64"), ("windows-arm64", "win-arm64"),
            ("win-aarch64", "win-arm64"), ("linux", "linux-x64"), ("linux-x86_64", "linux-x64"), ("Linux-AMD64", "linux-x64"),
            ("linux-aarch64", "linux-arm64"), ("linux-arm64", "linux-arm64"), ("linux-arm", "linux-arm64"),
        })
        {
            Assert.IsTrue(Platforms.TryParse(text, out var platform), text);
            Assert.AreEqual(expected, platform, text);
        }

        foreach (var text in new[] { "win x64", "../x", "-x64", "win-", "WIN-X64!", "default", "", " ", "macos-arm64", "freebsd-x64", "win-x86" })
        {
            Assert.IsFalse(Platforms.TryParse(text, out _), text);
        }

        Assert.IsTrue(Platforms.IsValid(Platforms.Current), Platforms.Current);
        Assert.AreEqual("Windows ARM64", Platforms.Label("win-arm64"));
        Assert.AreEqual("Linux x64", Platforms.Label("linux-x64"));
        Assert.AreEqual("freebsd-x64", Platforms.Label("freebsd-x64"));
        Assert.AreEqual("Windows", Platforms.OsLabel("win-arm64"));
    }

    [TestMethod]
    public void TryChoose_GivesEachPcABuildItCanRun()
    {
        string Choose(string? wanted, params string[] available) => Platforms.TryChoose(wanted, available, out var chosen) ? chosen : "none";

        Assert.AreEqual("win-arm64", Choose("win-arm64", "win-x64", "win-arm64"), "its own");
        Assert.AreEqual("win-x64", Choose("win-arm64", "win-x64"), "Windows on ARM runs x64");
        Assert.AreEqual("none", Choose("win-arm64", "linux-arm64"));
        Assert.AreEqual("none", Choose("win-x64", "win-arm64"), "an x64 PC never gets ARM");
        Assert.AreEqual("none", Choose("linux-arm64", "win-x64", "linux-x64"), "Linux on ARM does not run x64 by itself");
        Assert.AreEqual("none", Choose("linux-x64", "win-x64"), "a Linux PC is asked first (see Alternative)");
        Assert.AreEqual("linux-x64", Choose("linux-x64", "win-x64", "linux-x64"));
        Assert.AreEqual("win-x64", Choose(null, "linux-x64", "win-x64"), "an older downloader, which does not say: Windows x64");
        Assert.AreEqual("linux-x64", Choose(null, "linux-arm64", "linux-x64"));
        Assert.AreEqual("none", Choose("win-x64"));
        Assert.AreEqual("none", Choose(null));
    }

    [TestMethod]
    public void Alternative_OffersABuildThatRunsWithHelp()
    {
        Assert.AreEqual(("win-x64", "Proton or Wine"), Platforms.Alternative("linux-x64", ["win-x64", "win-arm64"]));
        Assert.AreEqual(("linux-x64", "FEX or Box64"), Platforms.Alternative("linux-arm64", ["win-x64", "linux-x64"]));
        Assert.AreEqual("win-x64", Platforms.Alternative("linux-arm64", ["win-x64"])?.Platform);
        Assert.IsNull(Platforms.Alternative("linux-x64", ["win-arm64"]), "ARM does not run on an x64 PC");
        Assert.IsNull(Platforms.Alternative("win-x64", ["linux-x64"]));
    }

    [TestMethod]
    public void SlotKeys_NameABuildOfASystem()
    {
        Assert.AreEqual("game@win-arm64", Platforms.SlotKey("game", "win-arm64"));
        Assert.AreEqual(("game", (string?)"win-arm64"), Platforms.SplitSlotKey("game@win-arm64"));
        Assert.AreEqual(("game", (string?)null), Platforms.SplitSlotKey("game"));
        Assert.IsTrue(AppCatalog.IsValidSlotKey("game@linux-x64"));
        Assert.IsFalse(AppCatalog.IsValidSlotKey("game"), "every build is a system's");
        Assert.IsFalse(AppCatalog.IsValidSlotKey("game@"));
        Assert.IsFalse(AppCatalog.IsValidSlotKey("game@windows"), "the exact name");
        Assert.IsFalse(AppCatalog.IsValidSlotKey("game@../x"));
        Assert.IsFalse(AppCatalog.IsValidSlotKey("@win-x64"));
        Assert.IsFalse(AppCatalog.IsValidSlotKey("a@b@win-x64"));
        StringAssert.Contains(AppCatalog.InvalidSlotKeyMessage("game"), "--platform");
    }

    [TestMethod]
    public void OfBuild_ReadsTheSystemFromTheGamesPrograms()
    {
        using var t = new TestFolder();
        t.Write("unity/HoldTheGap.exe", Pe(0xAA64));
        t.Write("unity/UnityCrashHandler64.exe", Pe(0x8664));
        t.Write("unity/GameAssembly.dll", Pe(0x8664));
        Assert.AreEqual("win-arm64", Platforms.OfBuild(t["unity"]), "the game, not its crash handler or a DLL");

        t.Write("linux/Game.x86_64", Elf(0x3E));
        t.Write("linux/UnityPlayer.so", Elf(0x3E));
        t.Write("linux/crashpad_handler", Elf(0x3E));
        t.Write("linux/Game_Data/level0", TestFolder.Random(100, 1));
        Assert.AreEqual("linux-x64", Platforms.OfBuild(t["linux"]));

        t.Write("mixed/A.exe", Pe(0x8664));
        t.Write("mixed/B.exe", Pe(0xAA64));
        Assert.IsNull(Platforms.OfBuild(t["mixed"]), "two games for different systems: cannot tell");
        Assert.IsNull(Platforms.OfBuild(t["nothing"]));

        t.Write("self/deveupdater.exe", Pe(0xAA64));
        t.Write("self/Game.exe", Pe(0x8664));
        Assert.AreEqual("win-x64", Platforms.OfBuild(t["self"], f => Path.GetFileName(f) == "deveupdater.exe"), "the uploader itself left out");
    }

    private static byte[] Pe(ushort machine)
    {
        var bytes = new byte[512];
        bytes[0] = (byte)'M';
        bytes[1] = (byte)'Z';
        BitConverter.GetBytes(0x80).CopyTo(bytes, 0x3C);
        "PE\0\0"u8.CopyTo(bytes.AsSpan(0x80));
        BitConverter.GetBytes(machine).CopyTo(bytes, 0x84);
        return bytes;
    }

    private static byte[] Elf(ushort machine, bool bigEndian = false)
    {
        var bytes = new byte[128];
        "\u007fELF"u8.CopyTo(bytes);
        bytes[4] = 2;
        bytes[5] = bigEndian ? (byte)2 : (byte)1;
        bytes[18] = bigEndian ? (byte)(machine >> 8) : (byte)machine;
        bytes[19] = bigEndian ? (byte)machine : (byte)(machine >> 8);
        return bytes;
    }

    [TestMethod]
    public void OfProgram_ReadsTheSystemFromTheHeader()
    {
        using var t = new TestFolder();
        Assert.AreEqual("win-x64", Platforms.OfProgram(t.Write("a.exe", Pe(0x8664))));
        Assert.AreEqual("win-arm64", Platforms.OfProgram(t.Write("b.exe", Pe(0xAA64))));
        Assert.IsNull(Platforms.OfProgram(t.Write("c.exe", Pe(0x014C))), "32-bit x86");
        Assert.AreEqual("linux-x64", Platforms.OfProgram(t.Write("d", Elf(0x3E))));
        Assert.AreEqual("linux-arm64", Platforms.OfProgram(t.Write("e", Elf(0xB7))));
        Assert.AreEqual("linux-arm64", Platforms.OfProgram(t.Write("f", Elf(0xB7, bigEndian: true))));
        Assert.IsNull(Platforms.OfProgram(t.Write("g.txt", TestFolder.Random(500, 1))));
        Assert.IsNull(Platforms.OfProgram(t.Write("h.exe", [(byte)'M', (byte)'Z', .. new byte[100]])), "MZ without a PE header");
        Assert.IsNull(Platforms.OfProgram(t["missing.exe"]));
    }

    [TestMethod]
    public void Settings_CanBeDifferentPerSystem()
    {
        var settings = new AppSettings
        {
            Launch = "Game.exe",
            Arguments = "-log",
            Platforms = new() { ["linux-x64"] = new AppSettings { Launch = "Game.x86_64" } },
        };
        Assert.AreEqual(("Game.exe", "-log"), settings.For("win-x64"));
        Assert.AreEqual(("Game.exe", "-log"), settings.For("win-arm64"));
        Assert.AreEqual(("Game.x86_64", "-log"), settings.For("linux-x64"), "what is not set comes from above");

        using var t = new TestFolder();
        var loaded = AppSettings.Load(t.Write("settings.json", """{ "launch": "Game.exe", "platforms": { "linux-x64": { "launch": "Game.x86_64", "arguments": "-vulkan" } } }"""u8.ToArray()), out var problem);
        Assert.IsNull(problem);
        Assert.AreEqual(("Game.x86_64", "-vulkan"), loaded.For("linux-x64"), "as written in settings.json");
        Assert.AreEqual(("Game.exe", null), loaded.For("win-x64"));
    }
}
