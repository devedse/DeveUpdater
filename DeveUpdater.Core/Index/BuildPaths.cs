using System.Text;

namespace DeveUpdater.Core.Index;

/// <summary>Relative file paths inside a build: '/'-separated, compared byte by byte as UTF-8.</summary>
public static class BuildPaths
{
    /// <summary>Orders paths by their UTF-8 bytes (the same on every machine and in every culture).</summary>
    public static IComparer<string> Comparer { get; } = Comparer<string>.Create(Compare);

    /// <summary>
    /// Compares two paths by their UTF-8 bytes. (string.CompareOrdinal compares UTF-16 units, which orders some
    /// characters differently; UTF-8 order is what other implementations of the format would use.)
    /// </summary>
    public static int Compare(string? a, string? b)
    {
        if (ReferenceEquals(a, b))
        {
            return 0;
        }

        if (a == null || b == null)
        {
            return a == null ? -1 : 1;
        }

        Span<byte> x = a.Length <= 256 ? stackalloc byte[a.Length * 3] : new byte[Encoding.UTF8.GetMaxByteCount(a.Length)];
        Span<byte> y = b.Length <= 256 ? stackalloc byte[b.Length * 3] : new byte[Encoding.UTF8.GetMaxByteCount(b.Length)];
        int nx = Encoding.UTF8.GetBytes(a, x), ny = Encoding.UTF8.GetBytes(b, y);
        return x[..nx].SequenceCompareTo(y[..ny]);
    }

    /// <summary>Whether <paramref name="path"/> is a safe relative path (see <see cref="Validate"/>).</summary>
    public static bool IsValid(string path, out string reason)
    {
        if (string.IsNullOrEmpty(path))
        {
            reason = "empty path";
            return false;
        }

        if (path.Contains('\\') || path.Contains('\0'))
        {
            reason = "backslash or NUL in the path";
            return false;
        }

        if (path.StartsWith('/') || (path.Length >= 2 && path[1] == ':'))
        {
            reason = "absolute path";
            return false;
        }

        foreach (var part in path.Split('/'))
        {
            if (part is "" or "." or "..")
            {
                reason = "empty, '.' or '..' segment";
                return false;
            }
        }

        reason = string.Empty;
        return true;
    }

    /// <summary>
    /// Rejects paths that could point outside the install folder: empty, absolute ("/x", "C:x"), with "." or ".."
    /// segments, empty segments ("a//b"), backslashes or NUL characters.
    /// </summary>
    /// <exception cref="InvalidDataException">The path is not safe.</exception>
    public static void Validate(string path)
    {
        if (!IsValid(path, out var reason))
        {
            throw new InvalidDataException($"Unsafe path in the build: '{path}' ({reason}).");
        }
    }

    /// <summary>The downloader's own folder in an install (state, staging); never part of a build.</summary>
    public const string StateFolder = ".deveupdater";

    /// <summary>
    /// Whether <paramref name="path"/> is in the top-level .deveupdater folder, which is the downloader's bookkeeping
    /// and never part of a build (in case a build is uploaded or copied from a folder where the downloader also ran).
    /// </summary>
    public static bool IsStateFolder(string path) => path == StateFolder || path.StartsWith(StateFolder + "/", StringComparison.OrdinalIgnoreCase);

    /// <summary>The full path of <paramref name="path"/> below <paramref name="root"/> (after <see cref="Validate"/>).</summary>
    public static string Combine(string root, string path)
    {
        Validate(path);
        return Path.Combine([root, .. path.Split('/')]);
    }

    /// <summary>The build path of <paramref name="fullPath"/> below <paramref name="root"/>: "Game/Binaries/Win64/Game.exe".</summary>
    public static string Relative(string root, string fullPath) => Path.GetRelativePath(root, fullPath).Replace(Path.DirectorySeparatorChar, '/');
}
