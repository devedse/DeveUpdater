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
            ("linux-aarch64", "linux-arm64"), ("linux-arm64", "linux-arm64"), ("macos-arm64", "osx-arm64"), ("default", null), ("", null), (" ", null),
        })
        {
            Assert.IsTrue(Platforms.TryParse(text, out var platform), text);
            Assert.AreEqual(expected, platform, text);
        }

        foreach (var text in new[] { "win x64", "../x", "-x64", "win-", "WIN-X64!" })
        {
            Assert.IsFalse(Platforms.TryParse(text, out _), text);
        }

        Assert.IsTrue(Platforms.IsValid(Platforms.Current), Platforms.Current);
        Assert.AreEqual("Windows (ARM)", Platforms.Label("win-arm64"));
        Assert.AreEqual("Default", Platforms.Label(null));
        Assert.AreEqual("freebsd-x64", Platforms.Label("freebsd-x64"));
    }

    [TestMethod]
    public void TryChoose_GivesEachPcABuildItCanRun()
    {
        string? Choose(string? wanted, params string?[] available) => Platforms.TryChoose(wanted, available, out var chosen) ? chosen ?? "default" : "none";

        Assert.AreEqual("win-arm64", Choose("win-arm64", null, "win-x64", "win-arm64"), "its own");
        Assert.AreEqual("win-x64", Choose("win-arm64", null, "win-x64"), "Windows on ARM runs x64");
        Assert.AreEqual("default", Choose("win-arm64", null, "linux-arm64"));
        Assert.AreEqual("default", Choose("win-x64", null, "win-arm64"), "an x64 PC never gets ARM");
        Assert.AreEqual("none", Choose("win-x64", "win-arm64"));
        Assert.AreEqual("none", Choose("linux-arm64", "win-x64", "linux-x64"), "Linux on ARM does not run x64");
        Assert.AreEqual("linux-x64", Choose("linux-x64", "win-x64", "linux-x64"));
        Assert.AreEqual("default", Choose(null, null, "win-arm64"), "an older downloader: the default build");
        Assert.AreEqual("win-x64", Choose(null, "linux-x64", "win-x64"));
        Assert.AreEqual("linux-x64", Choose(null, "linux-arm64", "linux-x64"));
        Assert.AreEqual("none", Choose("win-x64"));
        Assert.AreEqual("none", Choose(null));
    }

    [TestMethod]
    public void SlotKeys_NameABuildOfASystem()
    {
        Assert.AreEqual("game", Platforms.SlotKey("game", null));
        Assert.AreEqual("game@win-arm64", Platforms.SlotKey("game", "win-arm64"));
        Assert.AreEqual(("game", (string?)"win-arm64"), Platforms.SplitSlotKey("game@win-arm64"));
        Assert.AreEqual(("game", (string?)null), Platforms.SplitSlotKey("game"));
        Assert.IsTrue(AppCatalog.IsValidSlotKey("game@linux-x64"));
        Assert.IsTrue(AppCatalog.IsValidSlotKey("game"));
        Assert.IsFalse(AppCatalog.IsValidSlotKey("game@"));
        Assert.IsFalse(AppCatalog.IsValidSlotKey("game@../x"));
        Assert.IsFalse(AppCatalog.IsValidSlotKey("@win-x64"));
        Assert.IsFalse(AppCatalog.IsValidSlotKey("a@b@win-x64"));
    }

    [TestMethod]
    public void OfProgram_ReadsTheSystemFromTheHeader()
    {
        using var t = new TestFolder();
        byte[] Pe(ushort machine)
        {
            var bytes = new byte[512];
            bytes[0] = (byte)'M';
            bytes[1] = (byte)'Z';
            BitConverter.GetBytes(0x80).CopyTo(bytes, 0x3C);
            "PE\0\0"u8.CopyTo(bytes.AsSpan(0x80));
            BitConverter.GetBytes(machine).CopyTo(bytes, 0x84);
            return bytes;
        }

        byte[] Elf(ushort machine, bool bigEndian = false)
        {
            var bytes = new byte[128];
            "\u007fELF"u8.CopyTo(bytes);
            bytes[4] = 2;
            bytes[5] = bigEndian ? (byte)2 : (byte)1;
            bytes[18] = bigEndian ? (byte)(machine >> 8) : (byte)machine;
            bytes[19] = bigEndian ? (byte)machine : (byte)(machine >> 8);
            return bytes;
        }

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
        Assert.AreEqual(("Game.exe", "-log"), settings.For(null));
        Assert.AreEqual(("Game.exe", "-log"), settings.For("win-arm64"));
        Assert.AreEqual(("Game.x86_64", "-log"), settings.For("linux-x64"), "what is not set comes from above");

        using var t = new TestFolder();
        var loaded = AppSettings.Load(t.Write("settings.json", """{ "launch": "Game.exe", "platforms": { "linux-x64": { "launch": "Game.x86_64", "arguments": "-vulkan" } } }"""u8.ToArray()), out var problem);
        Assert.IsNull(problem);
        Assert.AreEqual(("Game.x86_64", "-vulkan"), loaded.For("linux-x64"), "as written in settings.json");
        Assert.AreEqual(("Game.exe", null), loaded.For(null));
    }
}
