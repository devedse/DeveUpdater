using DeveUpdater.Tests;

namespace DeveUpdater.Core.Tests;

/// <summary>The server's details at the end of Dampf's program file (see <see cref="BrandingTrailer"/>).</summary>
[TestClass]
public sealed class BrandingTrailerTests
{
    private static readonly Branding Server = new() { App = Dampf.Name, DisplayName = Dampf.DisplayName, ServerUrl = "https://dup.example.org/", PublicKey = "AAECAw==" };

    [TestMethod]
    public void TheDetails_AreReadBackFromTheEndOfTheProgram()
    {
        using var t = new TestFolder();
        byte[] program = TestFolder.Random(100_000, 1);
        t.Write("Dampf.exe", [.. program, .. BrandingTrailer.For(Server)]);
        Assert.AreEqual(Server, BrandingTrailer.Read(t["Dampf.exe"]));
        CollectionAssert.AreEqual(program, File.ReadAllBytes(t["Dampf.exe"])[..program.Length], "the program before it stays as it was");
    }

    [TestMethod]
    public void WithoutDetails_OrWithBrokenOnes_ThereAreNone()
    {
        using var t = new TestFolder();
        t.Write("plain", TestFolder.Random(1000, 2));
        t.Write("tiny", [1, 2]);
        t.Write("empty", []);
        byte[] trailer = BrandingTrailer.For(Server);
        t.Write("cut", [.. TestFolder.Random(10, 3), .. trailer[^24..]]); // a length that points before the start of the file
        byte[] garbled = [.. TestFolder.Random(1000, 4), .. trailer];
        garbled[1000] = (byte)'#'; // not JSON any more
        t.Write("garbled", garbled);
        byte[] huge = [.. TestFolder.Random(1000, 5), .. trailer];
        huge[^20] = 0xFF; // an impossible length
        huge[^19] = 0xFF;
        t.Write("huge", huge);
        foreach (string name in new[] { "plain", "tiny", "empty", "cut", "garbled", "huge", "missing" })
        {
            Assert.IsNull(BrandingTrailer.Read(t[name]), name);
        }

        Assert.IsNull(BrandingTrailer.Read(null));
    }
}
