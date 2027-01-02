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

            // On Windows, "Game/C:/x.dll" would become C:\x.dll and "a/b:c" a hidden stream of the file a\b.
            if (part.Contains(':'))
            {
                reason = "':' in a name (a drive or a hidden NTFS stream on Windows)";
                return false;
            }

            // Windows drops these from the end of a name, so "a." would be the file "a" and "..." the parent folder.
            if (part.EndsWith('.') || part.EndsWith(' '))
            {
                reason = "a name that ends in '.' or ' '";
                return false;
            }

            if (IsDeviceName(part))
            {
                reason = "a Windows device name (CON, NUL, COM1, …)";
                return false;
            }
        }

        reason = string.Empty;
        return true;
    }

    /// <summary>
    /// Whether Windows opens a device instead of a file for <paramref name="name"/>: CON, PRN, AUX, NUL, COM0-9 and
    /// LPT0-9 (also ¹²³), with any extension ("nul.txt") and in any case.
    /// </summary>
    private static bool IsDeviceName(string name)
    {
        int dot = name.IndexOf('.');
        var stem = (dot < 0 ? name.AsSpan() : name.AsSpan(0, dot)).TrimEnd(' ');
        if (stem.Length == 3)
        {
            return stem.Equals("CON", StringComparison.OrdinalIgnoreCase) || stem.Equals("PRN", StringComparison.OrdinalIgnoreCase)
                || stem.Equals("AUX", StringComparison.OrdinalIgnoreCase) || stem.Equals("NUL", StringComparison.OrdinalIgnoreCase);
        }

        return stem.Length == 4
            && (stem.StartsWith("COM", StringComparison.OrdinalIgnoreCase) || stem.StartsWith("LPT", StringComparison.OrdinalIgnoreCase))
            && (char.IsAsciiDigit(stem[3]) || stem[3] is '¹' or '²' or '³');
    }

    /// <summary>
    /// Rejects paths that could point outside the install folder or at something that is not a plain file there:
    /// empty, absolute ("/x", "C:x"), with "." or ".." segments, empty segments ("a//b"), backslashes, NUL characters,
    /// ':' anywhere, names ending in '.' or ' ', and Windows device names ("nul.txt"). The server checks uploads with
    /// it, and the downloader every path of a build it installs.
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
    /// <exception cref="InvalidDataException">The path is not safe, or would still end up outside <paramref name="root"/>.</exception>
    public static string Combine(string root, string path)
    {
        Validate(path);
        string full = Path.Combine([root, .. path.Split('/')]);

        // Validate should rule this out; checked again on the result, because a file outside the folder must never be written.
        // Only the shape of the paths counts here. A "~" is taken out first: Windows looks a name with one up on the disk
        // (it may be a short name, like PROGRA~1), which made every such file about twenty times slower.
        string under = Path.GetFullPath(Shape(root));
        if (!Path.EndsInDirectorySeparator(under))
        {
            under += Path.DirectorySeparatorChar;
        }

        if (!Path.GetFullPath(Shape(full)).StartsWith(under, StringComparison.Ordinal))
        {
            throw new InvalidDataException($"Unsafe path in the build: '{path}' (it points outside the folder).");
        }

        return full;

        static string Shape(string some) => some.Replace('~', '_');
    }

    /// <summary>The build path of <paramref name="fullPath"/> below <paramref name="root"/>: "Game/Binaries/Win64/Game.exe".</summary>
    public static string Relative(string root, string fullPath) => Path.GetRelativePath(root, fullPath).Replace(Path.DirectorySeparatorChar, '/');
}
