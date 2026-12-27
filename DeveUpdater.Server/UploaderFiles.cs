namespace DeveUpdater.Server;

/// <summary>The command line tool (deveupdater) for one system, ready to hand out.</summary>
public sealed record UploaderFile(string Rid, string Path, string FileName, long Size);

/// <summary>
/// The command line tool (deveupdater: upload, update, verify) for each system, which the dashboard offers for
/// download. The Docker image has them in /app/uploader/{rid}/, built together with the server, so they are always
/// the server's own version.
/// </summary>
public sealed class UploaderFiles(ServerOptions options)
{
    /// <summary>Where the tool is when this server has none (a development run).</summary>
    public const string ReleasesUrl = "https://github.com/devedse/DeveUpdater/releases/latest";

    /// <summary>Every system this server has the tool for: x64 before ARM, and Windows before Linux.</summary>
    public IReadOnlyList<UploaderFile> All
    {
        get
        {
            if (options.UploaderDirectory is not { } root || !Directory.Exists(root))
            {
                return [];
            }

            return Directory.EnumerateDirectories(root)
                .Select(d => System.IO.Path.GetFileName(d))
                .Select(rid => new FileInfo(System.IO.Path.Combine(root, rid, FileNameFor(rid))))
                .Where(f => f.Exists)
                .Select(f => new UploaderFile(f.Directory!.Name, f.FullName, f.Name, f.Length))
                .OrderBy(u => u.Rid.EndsWith("-x64", StringComparison.Ordinal) ? 0 : 1)
                .ThenBy(u => u.Rid.StartsWith("win", StringComparison.Ordinal) ? 0 : u.Rid.StartsWith("linux", StringComparison.Ordinal) ? 1 : 2)
                .ThenBy(u => u.Rid, StringComparer.Ordinal)
                .ToList();
        }
    }

    /// <summary>The tool for <paramref name="rid"/>; null when this server does not have it.</summary>
    /// <remarks>Also takes what <c>uname -m</c> says (linux-x86_64, linux-aarch64), so that one command fetches the
    /// right one on any Linux machine.</remarks>
    public UploaderFile? Find(string rid) => All.FirstOrDefault(u => u.Rid == Normalize(rid));

    /// <summary>"linux-x86_64" → "linux-x64", "linux-aarch64" → "linux-arm64"; anything else stays as it is.</summary>
    public static string Normalize(string rid)
    {
        int dash = rid.LastIndexOf('-');
        if (dash < 0)
        {
            return rid;
        }

        string arch = rid[(dash + 1)..].ToLowerInvariant() switch
        {
            "x86_64" or "amd64" => "x64",
            "aarch64" => "arm64",
            var other => other,
        };
        return rid[..(dash + 1)].ToLowerInvariant() + arch;
    }

    /// <summary>"deveupdater.exe" on Windows, "deveupdater" elsewhere.</summary>
    public static string FileNameFor(string rid) => rid.StartsWith("win", StringComparison.Ordinal) ? "deveupdater.exe" : "deveupdater";
}
