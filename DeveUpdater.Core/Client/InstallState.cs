using System.Text.Json;

namespace DeveUpdater.Core.Client;

/// <summary>A file the downloader installed, as it was right after installing it.</summary>
/// <param name="Modified">Last write time (UTC ticks) right after installing.</param>
/// <param name="Hash">The file's hash in the build index (<see cref="Index.IndexedFile.HashHex"/>).</param>
public sealed record InstalledFile(string Path, long Size, long Modified, string Hash);

/// <summary>
/// What the downloader knows about the install folder: which build is installed, and every file it put there with its
/// size, time and hash. Kept in <c>.deveupdater/installed.json</c> inside the install folder.
/// </summary>
/// <remarks>
/// <para>This is the local "integrity cache". A file whose size and last write time are still what they were right
/// after installing is taken to be unchanged without reading it, so "is everything up to date?" takes a fraction of a
/// second even for a large game, and an update only looks inside the files that changed. "Check all files" ignores the
/// cache and reads everything (for damage that does not change a file's time).</para>
/// <para>It is also the list of files the downloader may delete: a file of the old build that is not in the new one is
/// deleted, but a file the downloader did not install (saves, logs, mods) is never touched.</para>
/// </remarks>
public sealed record InstallState
{
    /// <summary>The installed build, or null when nothing was installed (yet).</summary>
    public string? Fingerprint { get; init; }

    public List<InstalledFile> Files { get; init; } = [];

    /// <summary>The program to start (relative to the install folder), from the installed build.</summary>
    public string? Launch { get; init; }

    public string? Arguments { get; init; }

    /// <summary>The installed build's block size (the file hashes depend on it); 0 in states written before it was kept.</summary>
    public int BlockSize { get; init; }

    /// <summary>The state in <paramref name="path"/>; an empty state when it is missing or unreadable.</summary>
    public static InstallState Load(string path)
    {
        try
        {
            return File.Exists(path) ? JsonSerializer.Deserialize(File.ReadAllBytes(path), DeveUpdaterJson.Default.InstallState) ?? new InstallState() : new InstallState();
        }
        catch (Exception e) when (e is JsonException or IOException or UnauthorizedAccessException)
        {
            return new InstallState();
        }
    }

    public void Save(string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        string temp = path + ".tmp";
        File.WriteAllBytes(temp, JsonSerializer.SerializeToUtf8Bytes(this, DeveUpdaterJson.Default.InstallState));
        File.Move(temp, path, overwrite: true);
    }
}

/// <summary>
/// The list of moves and deletes of an install that has started (<c>.deveupdater/swap.json</c>). If the downloader is
/// stopped half-way, the next start finishes the list, so the game is never left half old and half new.
/// </summary>
public sealed record SwapJournal
{
    public required string Fingerprint { get; init; }

    /// <summary>Files to move from the staging folder into the install folder.</summary>
    public List<string> Moves { get; init; } = [];

    /// <summary>Files of the old build to delete.</summary>
    public List<string> Deletes { get; init; } = [];
}

/// <summary>The downloader's own settings (per app, in the user's local application data).</summary>
public sealed record ClientSettings
{
    /// <summary>Where the game is installed; null until the player has chosen (the default is used then).</summary>
    public string? InstallDirectory { get; init; }

    /// <summary>
    /// The downloader (its system, e.g. "win-x64") the player chose to keep when offered the one made for their PC's
    /// processor: they are not asked again.
    /// </summary>
    public string? KeepDownloader { get; init; }

    /// <summary>
    /// The system whose build the player chose to install because the game has none for their PC's (the Windows build
    /// on Linux): used, without asking again, until there is a build for their PC.
    /// </summary>
    public string? OtherBuild { get; init; }

    public static ClientSettings Load(string path)
    {
        try
        {
            return File.Exists(path) ? JsonSerializer.Deserialize(File.ReadAllBytes(path), DeveUpdaterJson.Default.ClientSettings) ?? new ClientSettings() : new ClientSettings();
        }
        catch (Exception e) when (e is JsonException or IOException or UnauthorizedAccessException)
        {
            return new ClientSettings();
        }
    }

    public void Save(string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, JsonSerializer.SerializeToUtf8Bytes(this, DeveUpdaterJson.Default.ClientSettings));
    }
}
