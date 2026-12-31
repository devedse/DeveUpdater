using System.Text.Json;
using System.Text.Json.Serialization;

namespace DeveUpdater.Client.Dampf;

/// <summary>A game Dampf saw on the server last time (so the list is there without the server).</summary>
public sealed record KnownGame
{
    public required string Name { get; init; }

    public required string DisplayName { get; init; }

    /// <summary>Hidden from players: shown only in Dampf's hidden mode (with the password for hidden games).</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool Hidden { get; init; }
}

/// <summary>
/// Dampf's settings: dampf-settings.json next to Dampf, a plain file to read and change (start Dampf again afterwards),
/// with Dampf's other data (each game's details, copies of the icons) in the .dampf folder beside it, so the whole
/// folder can be copied or moved. When Dampf's folder cannot be written (Program Files), they are in
/// %LOCALAPPDATA%\Dampf (~/.local/share/Dampf) instead. Not in the registry: the only thing there is "start with
/// Windows", which is how Windows starts programs at login.
/// </summary>
/// <remarks>
/// The tray, starting with the system and updating games by themselves are off until the player turns them on; Dampf
/// updating itself, sound and smoke are on. Dampf only changes the setting it changes (it reads the file first), so
/// what someone changed in the file meanwhile stays.
/// </remarks>
public sealed record DampfSettings
{
    /// <summary>The name of the settings file next to Dampf.</summary>
    public const string FileName = "dampf-settings.json";

    /// <summary>Where games are installed, each in its own folder: a folder next to Dampf ("Games"), or a full path.</summary>
    public string GamesFolder { get; init; } = "Games";

    /// <summary>Update installed games by themselves when there is a new build.</summary>
    public bool UpdateGames { get; init; }

    /// <summary>
    /// Update Dampf itself when it starts and there is a new version (else it only says so). On by default (and saved
    /// under a new name, so the "off" that Dampf 1.0.22 saved for everyone does not count).
    /// </summary>
    [JsonPropertyName("updateDampfItself")]
    public bool UpdateDampf { get; init; } = true;

    /// <summary>Keep running in the system tray when the window is closed.</summary>
    public bool Tray { get; init; }

    /// <summary>Start Dampf when the player logs in (to the tray when that is on, else minimised).</summary>
    public bool StartWithSystem { get; init; }

    public bool Sound { get; init; } = true;

    /// <summary>0 to 1.</summary>
    public double Volume { get; init; } = 0.8;

    /// <summary>Smoke and steam drifting through the window.</summary>
    public bool Smoke { get; init; } = true;

    /// <summary>The server the ticket is for.</summary>
    public string? Server { get; init; }

    /// <summary>What the server gave for the password (see <see cref="Core.Dampf.TicketFor"/>); null: not signed in.</summary>
    public string? Ticket { get; init; }

    /// <summary>What the server gave for the password for hidden games (null: never entered, or no longer right).</summary>
    public string? HiddenTicket { get; init; }

    /// <summary>The hidden games are shown (K, F and C together switch it), until switched back.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool ShowHidden { get; init; }

    /// <summary>The game shown last.</summary>
    public string? Selected { get; init; }

    public IReadOnlyList<KnownGame>? Games { get; init; }

    /// <summary>What the top of the file says (JSON comments, which Dampf skips when reading).</summary>
    private const string Header = """
        // Dampf's settings. Change them here, then start Dampf again.
        //   gamesFolder:  where games are installed, each in its own folder: a folder below Dampf's, written
        //                 relative to it ("Games"), or a full path elsewhere ("D:\\Games"). Games in the old
        //                 folder are not moved: move them along yourself, or Dampf installs them again.
        //   updateGames, updateDampfItself, tray, startWithSystem, sound, volume (0 to 1), smoke: as in Settings.
        //   ticket:       Dampf's sign-in (not the password). Remove it to be asked for the password again.

        """;

    private static string LocalFolder => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData, Environment.SpecialFolderOption.Create), "Dampf");

    /// <summary>Where Dampf 1.0.22 and 1.0.23 kept their settings (moved next to Dampf now).</summary>
    public static string OldPath => Path.Combine(LocalFolder, "settings.json");

    /// <summary>
    /// The settings file and the folder for Dampf's other data: next to Dampf (in <paramref name="programDirectory"/>)
    /// when it can be written there, else in %LOCALAPPDATA%\Dampf (and always for a development build).
    /// </summary>
    public static (string File, string Data) Locate(string? programDirectory)
        => programDirectory != null && CanWrite(programDirectory)
            ? (Path.Combine(programDirectory, FileName), Path.Combine(programDirectory, ".dampf"))
            : (Path.Combine(LocalFolder, "settings.json"), LocalFolder);

    private static bool CanWrite(string directory)
    {
        string probe = Path.Combine(directory, $".dampf-{Guid.NewGuid():N}.tmp");
        try
        {
            File.WriteAllBytes(probe, []);
            File.Delete(probe);
            return true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>
    /// Moves the settings of an earlier Dampf (<paramref name="oldFile"/>, with the games' details beside it) to
    /// <paramref name="file"/> once, so nobody has to enter the password again. Does nothing when there is a file already.
    /// </summary>
    public static void MoveIn(string oldFile, string file, string data)
    {
        if (File.Exists(file) || !File.Exists(oldFile) || Path.GetFullPath(oldFile) == Path.GetFullPath(file))
        {
            return;
        }

        if (TryLoad(oldFile, out _) is { } old)
        {
            old.Save(file);
        }

        try
        {
            string games = Path.Combine(Path.GetDirectoryName(oldFile)!, "games");
            if (Directory.Exists(games) && !Directory.Exists(Path.Combine(data, "games")))
            {
                foreach (string from in Directory.EnumerateFiles(games, "*", SearchOption.AllDirectories))
                {
                    string to = Path.Combine(data, "games", Path.GetRelativePath(games, from));
                    Directory.CreateDirectory(Path.GetDirectoryName(to)!);
                    File.Copy(from, to, overwrite: false);
                }
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // Only the choice "the Windows build on Linux" per game; asked again otherwise.
        }
    }

    /// <summary>
    /// The settings in <paramref name="path"/>; null when there is no such file (no <paramref name="problem"/>), or when
    /// it cannot be read (with the <paramref name="problem"/>: someone made a typo in it).
    /// </summary>
    public static DampfSettings? TryLoad(string path, out string? problem)
    {
        problem = null;
        try
        {
            if (!File.Exists(path))
            {
                return null;
            }

            return JsonSerializer.Deserialize(File.ReadAllText(path), DampfJson.Default.DampfSettings) ?? throw new JsonException("The file is empty.");
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException)
        {
            problem = e.Message;
            return null;
        }
    }

    /// <summary>The settings in <paramref name="path"/>; the defaults when there are none or they cannot be read.</summary>
    public static DampfSettings Load(string path) => TryLoad(path, out _) ?? new DampfSettings();

    /// <summary>Saves to <paramref name="path"/> (written to a new file first, so a crash never leaves half a file); false when that failed.</summary>
    public bool Save(string path)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            string temp = path + ".new";
            File.WriteAllText(temp, Header + JsonSerializer.Serialize(this, DampfJson.Default.DampfSettings) + Environment.NewLine);
            File.Move(temp, path, overwrite: true);
            return true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return false; // only a convenience: Dampf works without them
        }
    }

    /// <summary>
    /// How <paramref name="folder"/> is written in the file: relative to <paramref name="baseDirectory"/> (Dampf's
    /// folder) when it is below it ("Games", "Games/Old", with forward slashes, which Windows understands too), so the
    /// whole folder can be moved; as it is when it is anywhere else (another disk, or beside Dampf's folder).
    /// </summary>
    public static string Relative(string? folder, string baseDirectory)
    {
        if (string.IsNullOrWhiteSpace(folder))
        {
            return "Games";
        }

        try
        {
            string full = ResolveFolder(folder, baseDirectory), root = Path.GetFullPath(baseDirectory);
            string relative = Path.GetRelativePath(root, full);
            bool below = !Path.IsPathRooted(relative) && relative != ".." && !relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal)
                && !relative.StartsWith("../", StringComparison.Ordinal);
            if (!below)
            {
                return folder; // elsewhere: a full path (or what was written, such as ~/Games)
            }

            return OperatingSystem.IsWindows() ? relative.Replace('\\', '/') : relative;
        }
        catch (Exception e) when (e is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return folder;
        }
    }

    /// <summary>
    /// <paramref name="folder"/> as a full path: a relative one is taken from <paramref name="baseDirectory"/> (Dampf's
    /// folder); "~" is the home folder, and %NAME% environment variables are filled in.
    /// </summary>
    public static string ResolveFolder(string? folder, string baseDirectory)
    {
        string f = Environment.ExpandEnvironmentVariables(string.IsNullOrWhiteSpace(folder) ? "Games" : folder.Trim());
        if (f == "~" || f.StartsWith("~/", StringComparison.Ordinal) || f.StartsWith("~\\", StringComparison.Ordinal))
        {
            f = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), f.Length > 2 ? f[2..] : string.Empty);
        }

        return Path.GetFullPath(Path.Combine(baseDirectory, f));
    }
}

/// <summary>JSON for Dampf's settings, generated at compile time (works in trimmed programs).</summary>
[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, WriteIndented = true, ReadCommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true, DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull, UseStringEnumConverter = true)]
[JsonSerializable(typeof(DampfSettings))]
[JsonSerializable(typeof(DampfLogFile))]
public sealed partial class DampfJson : JsonSerializerContext;
