namespace DeveUpdater.Core.Tests;

/// <summary>Random bytes and scratch folders for the hashing, scanning and file tests.</summary>
internal static class TestData
{
    public static byte[] RandomBytes(Random rnd, int length)
    {
        var b = new byte[length];
        rnd.NextBytes(b);
        return b;
    }

    /// <summary>A fresh empty folder below the system temp folder; delete it with <see cref="DeleteDirectory"/>.</summary>
    public static string CreateTempDirectory()
    {
        var dir = Path.Combine(Path.GetTempPath(), "deveupdater-core-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        return dir;
    }

    public static void DeleteDirectory(string dir)
    {
        if (Directory.Exists(dir))
        {
            Directory.Delete(dir, recursive: true);
        }
    }
}
