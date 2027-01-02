using System.Text.Json;

namespace DeveUpdater.Client.Dampf;

/// <summary>What happened to a game.</summary>
public enum LogKind
{
    Installed,
    Updated,

    /// <summary>Its files were all checked, and what was not right was put right.</summary>
    Repaired,

    /// <summary>Stopped by the player (what was downloaded is kept).</summary>
    Stopped,
    Failed,

    /// <summary>Its folder was deleted by the player (the game stays in the list).</summary>
    Uninstalled,
}

/// <summary>One line of Dampf's log: what happened to which game, when, and how much it took.</summary>
public sealed record LogEntry
{
    public required DateTimeOffset At { get; init; }

    /// <summary>The game's name on the server.</summary>
    public required string Game { get; init; }

    public required string DisplayName { get; init; }

    public required LogKind Kind { get; init; }

    /// <summary>Done by itself ("update games by themselves"), not by the player.</summary>
    public bool ByItself { get; init; }

    /// <summary>When the build it got was published.</summary>
    public DateTimeOffset? Build { get; init; }

    /// <summary>Bytes downloaded, and bytes that came from the files the player already had.</summary>
    public long Downloaded { get; init; }

    public long FromOwnFiles { get; init; }

    /// <summary>How long it took.</summary>
    public double Seconds { get; init; }

    /// <summary>What went wrong (failed or stopped).</summary>
    public string? Problem { get; init; }

    /// <summary>Uninstalled: the disk space it gave back.</summary>
    public long Freed { get; init; }

    public bool Succeeded => Kind is LogKind.Installed or LogKind.Updated or LogKind.Repaired;
}

/// <summary>Dampf's log on disk (log.json in its data folder): the entries (newest last) and when each game was last looked at.</summary>
public sealed record DampfLogFile
{
    public List<LogEntry> Entries { get; init; } = [];

    /// <summary>Per game: until when the player has seen what happened to it (looked at it in Dampf).</summary>
    public Dictionary<string, DateTimeOffset> Seen { get; init; } = [];
}

/// <summary>
/// Dampf's log: every install, update, repair and failed or stopped update, kept next to its settings (the last
/// <see cref="MaxEntries"/>), and which of them the player has seen. A game that was installed or updated while the
/// player was not looking stands out in the list until they look at it.
/// </summary>
public sealed class DampfLog(string path)
{
    public const int MaxEntries = 300;

    private DampfLogFile _file = Read(path);

    /// <summary>Every entry, newest first.</summary>
    public IReadOnlyList<LogEntry> Entries => Enumerable.Reverse(_file.Entries).ToList();

    public void Add(LogEntry entry)
    {
        _file.Entries.Add(entry);
        if (_file.Entries.Count > MaxEntries)
        {
            _file.Entries.RemoveRange(0, _file.Entries.Count - MaxEntries);
        }

        Save();
    }

    /// <summary>The last time <paramref name="game"/> was installed, updated or repaired; null when the log does not know.</summary>
    public LogEntry? LastSuccess(string game) => _file.Entries.LastOrDefault(e => e.Game == game && e.Succeeded);

    /// <summary>Whether <paramref name="game"/> was installed or updated since the player last looked at it.</summary>
    public bool Unseen(string game)
        => LastSuccess(game) is { } last && (!_file.Seen.TryGetValue(game, out var seen) || seen < last.At);

    /// <summary>The player looked at <paramref name="game"/>: what happened to it so far is seen.</summary>
    public void MarkSeen(string game, DateTimeOffset at)
    {
        if (!Unseen(game))
        {
            return;
        }

        _file.Seen[game] = at;
        Save();
    }

    /// <summary>Writes the log as it is now, away from the window's thread (see <see cref="DiskQueue"/>).</summary>
    private void Save()
    {
        var now = new DampfLogFile { Entries = [.. _file.Entries], Seen = new(_file.Seen) };
        DiskQueue.Add(() =>
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                File.WriteAllText(path + ".new", JsonSerializer.Serialize(now, DampfJson.Default.DampfLogFile));
                File.Move(path + ".new", path, overwrite: true);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                // Only a log: kept in memory until it can be written.
            }
        });
    }

    private static DampfLogFile Read(string path)
    {
        try
        {
            return File.Exists(path) ? JsonSerializer.Deserialize(File.ReadAllText(path), DampfJson.Default.DampfLogFile) ?? new DampfLogFile() : new DampfLogFile();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException)
        {
            return new DampfLogFile(); // a broken log starts again
        }
    }
}

/// <summary>A day on the Log page: "Today", and what happened that day (newest first).</summary>
public sealed record LogDay(string Title, IReadOnlyList<LogLine> Lines);

/// <summary>A line on the Log page.</summary>
/// <param name="Title">"Lowbeam was updated".</param>
/// <param name="Detail">"By itself · build of 30 Dec 16:19 · 655 MB downloaded, 9.9 GB from your files · took 1 min 12 s".</param>
/// <param name="Time">"16:37".</param>
/// <param name="Problem">Whether it went wrong (stopped or failed).</param>
public sealed record LogLine(string Title, string Detail, string Time, Avalonia.Media.Imaging.Bitmap? Icon, bool Problem)
{
    public static LogLine Of(LogEntry e, Avalonia.Media.Imaging.Bitmap? icon)
    {
        string title = e.Kind switch
        {
            LogKind.Installed => $"{e.DisplayName} was installed",
            LogKind.Updated => $"{e.DisplayName} was updated",
            LogKind.Repaired => $"{e.DisplayName}: every file was checked",
            LogKind.Stopped => $"{e.DisplayName}: the update was stopped",
            LogKind.Uninstalled => $"{e.DisplayName} was uninstalled",
            _ => $"{e.DisplayName}: the update failed",
        };
        var parts = new List<string> { e.ByItself ? "By itself" : "By you" };
        if (e.Succeeded)
        {
            if (e.Build is { } build)
            {
                parts.Add($"build of {build.ToLocalTime():d MMM HH:mm}");
            }

            parts.Add(e.Downloaded == 0 && e.FromOwnFiles == 0 ? (e.Kind == LogKind.Repaired ? "every file was right" : "nothing needed changing")
                : e.FromOwnFiles == 0 ? $"{Core.Format.Bytes(e.Downloaded)} downloaded"
                : $"{Core.Format.Bytes(e.Downloaded)} downloaded, {Core.Format.Bytes(e.FromOwnFiles)} from your files");
        }
        else if (e.Kind == LogKind.Uninstalled)
        {
            parts.Add($"{Core.Format.Bytes(e.Freed)} freed");
        }
        else if (e.Problem != null)
        {
            parts.Add(e.Problem);
        }

        if (e.Seconds >= 1)
        {
            parts.Add("took " + Core.Format.Duration(TimeSpan.FromSeconds(e.Seconds)));
        }

        return new LogLine(title, string.Join(" · ", parts), $"{e.At.ToLocalTime():HH:mm}", icon, e.Kind is LogKind.Stopped or LogKind.Failed);
    }
}
