using System.Text.Json;
using System.Text.Json.Serialization;

namespace DeveUpdater.Client.Dampf;

/// <summary>A game Dampf saw on the server last time (so the list is there without the server).</summary>
public sealed record KnownGame
{
    public required string Name { get; init; }

    public required string DisplayName { get; init; }
}

/// <summary>
/// Dampf's own settings, in %LOCALAPPDATA%\Dampf\settings.json (~/.local/share/Dampf on Linux). The tray, starting with
/// the system and updating games by themselves are off until the player turns them on; Dampf updating itself, sound and
/// smoke are on. Each game has its own settings in games\{name} next to these.
/// </summary>
public sealed record DampfSettings
{
    /// <summary>The server the ticket is for.</summary>
    public string? Server { get; init; }

    /// <summary>What the server gave for the password (see <see cref="Core.Dampf.TicketFor"/>); null: not signed in.</summary>
    public string? Ticket { get; init; }

    /// <summary>Keep running in the system tray when the window is closed.</summary>
    public bool Tray { get; init; }

    /// <summary>Start Dampf when the player logs in (to the tray when that is on, else minimised).</summary>
    public bool StartWithSystem { get; init; }

    /// <summary>Update installed games by themselves when there is a new build.</summary>
    public bool UpdateGames { get; init; }

    /// <summary>
    /// Update Dampf itself when it starts and there is a new version (else it only says so). On by default (and saved
    /// under a new name, so the "off" that Dampf 1.0.22 saved for everyone does not count).
    /// </summary>
    [JsonPropertyName("updateDampfItself")]
    public bool UpdateDampf { get; init; } = true;

    public bool Sound { get; init; } = true;

    /// <summary>0 to 1.</summary>
    public double Volume { get; init; } = 0.8;

    /// <summary>Smoke and steam drifting through the window.</summary>
    public bool Smoke { get; init; } = true;

    /// <summary>The game shown last.</summary>
    public string? Selected { get; init; }

    public IReadOnlyList<KnownGame>? Games { get; init; }

    public static string DefaultPath => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData, Environment.SpecialFolderOption.Create), "Dampf", "settings.json");

    /// <summary>The settings in <paramref name="path"/>; the defaults when there are none or they cannot be read.</summary>
    public static DampfSettings Load(string path)
    {
        try
        {
            return File.Exists(path) ? JsonSerializer.Deserialize(File.ReadAllText(path), DampfJson.Default.DampfSettings) ?? new DampfSettings() : new DampfSettings();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException)
        {
            return new DampfSettings();
        }
    }

    /// <summary>Saves to <paramref name="path"/> (written to a new file first, so a crash never leaves half a file).</summary>
    public void Save(string path)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            string temp = path + ".new";
            File.WriteAllText(temp, JsonSerializer.Serialize(this, DampfJson.Default.DampfSettings));
            File.Move(temp, path, overwrite: true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // Only a convenience: Dampf works without them.
        }
    }
}

/// <summary>JSON for Dampf's settings, generated at compile time (works in trimmed programs).</summary>
[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, WriteIndented = true, ReadCommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true, DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(DampfSettings))]
public sealed partial class DampfJson : JsonSerializerContext;
