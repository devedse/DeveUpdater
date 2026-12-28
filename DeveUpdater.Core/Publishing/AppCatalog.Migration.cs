using System.Text.Json;
using DeveUpdater.Core.Index;

namespace DeveUpdater.Core.Publishing;

public sealed partial class AppCatalog
{
    /// <summary>What <see cref="MigrateOldLayout"/> moved when the server started ("incoming/game → incoming/game/win-x64"); empty when nothing.</summary>
    public IReadOnlyList<string> Migrated { get; private set; } = [];

    /// <summary>
    /// Brings data of servers before 1.0.19, which had a "default" build without a system, to the current layout: the
    /// default build becomes the build of the system its program is for (apps/{game}/current.json, builds/ and uploads/
    /// → apps/{game}/{system}/; the files in incoming/{game}/ → incoming/{game}/{system}/), apps/{game}/platforms/{system}/
    /// → apps/{game}/{system}/, and incoming/{game}@{system}/ → incoming/{game}/{system}/. Only moves within the data
    /// folder: nothing is deleted, and nothing is moved onto something that is already there (that is reported on the
    /// dashboard instead). The builds keep their ids, so players stay up to date.
    /// </summary>
    private void MigrateOldLayout()
    {
        var notes = new List<string>();
        var defaults = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var dir in Directory.EnumerateDirectories(AppsDirectory))
        {
            string game = Path.GetFileName(dir);
            if (!IsValidName(game))
            {
                continue;
            }

            string platforms = Path.Combine(dir, "platforms");
            if (Directory.Exists(platforms))
            {
                foreach (var sub in Directory.EnumerateDirectories(platforms))
                {
                    string platform = Path.GetFileName(sub), target = Path.Combine(dir, platform);
                    if (Platforms.IsValid(platform) && !Directory.Exists(target))
                    {
                        Directory.Move(sub, target);
                        notes.Add($"apps/{game}/platforms/{platform} → apps/{game}/{platform}");
                    }
                }

                DeleteIfEmpty(platforms);
            }

            if (File.Exists(Path.Combine(dir, "current.json")))
            {
                string platform = SystemOfOldDefault(dir);
                string target = Path.Combine(dir, platform), shown = platform;
                if (File.Exists(Path.Combine(target, "current.json")))
                {
                    // That system has its own build already: keep the old default build aside (not served).
                    shown = "old-default-build-" + DateTime.UtcNow.ToString("yyyyMMdd-HHmmss", System.Globalization.CultureInfo.InvariantCulture);
                    target = Path.Combine(dir, shown);
                }

                Directory.CreateDirectory(target);
                foreach (string part in new[] { "builds", "uploads" })
                {
                    if (Directory.Exists(Path.Combine(dir, part)) && !Directory.Exists(Path.Combine(target, part)))
                    {
                        Directory.Move(Path.Combine(dir, part), Path.Combine(target, part));
                    }
                }

                File.Move(Path.Combine(dir, "current.json"), Path.Combine(target, "current.json"), overwrite: false);
                defaults[game] = platform;
                notes.Add($"apps/{game} (its default build) → apps/{game}/{shown}");
            }
        }

        foreach (var dir in Directory.EnumerateDirectories(IncomingDirectory))
        {
            var (game, platform) = Platforms.SplitSlotKey(Path.GetFileName(dir));
            string target = Path.Combine(IncomingDirectory, game, platform ?? string.Empty);
            if (platform != null && IsValidName(game) && Platforms.IsValid(platform) && IsMissingOrEmpty(target))
            {
                DeleteIfEmpty(target);
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                Directory.Move(dir, target);
                notes.Add($"incoming/{game}@{platform} → incoming/{game}/{platform}");
            }
        }

        foreach (var dir in Directory.EnumerateDirectories(IncomingDirectory))
        {
            string game = Path.GetFileName(dir);
            if (!IsValidName(game) || StrayEntries(dir) is not { Count: > 0 } stray)
            {
                continue;
            }

            // The copy of an old default build: into the folder of the system it is for.
            string platform = Platforms.OfBuild(dir) ?? defaults.GetValueOrDefault(game) ?? "win-x64";
            string target = Path.Combine(dir, platform);
            if (!IsMissingOrEmpty(target))
            {
                continue;
            }

            Directory.CreateDirectory(target);
            foreach (string name in stray)
            {
                string from = Path.Combine(dir, name), to = Path.Combine(target, name);
                if (Directory.Exists(from))
                {
                    Directory.Move(from, to);
                }
                else
                {
                    File.Move(from, to);
                }
            }

            notes.Add($"incoming/{game} → incoming/{game}/{platform}");
        }

        Migrated = notes;
    }

    /// <summary>The system of an old default build: the one its programs are for (by their headers), else its program's name.</summary>
    private static string SystemOfOldDefault(string appDirectory)
    {
        try
        {
            var record = JsonSerializer.Deserialize(File.ReadAllText(Path.Combine(appDirectory, "current.json")), DeveUpdaterJson.Default.CurrentBuildRecord);
            string build = Path.Combine(appDirectory, "builds", record!.BuildId);
            var index = BuildIndex.Parse(File.ReadAllBytes(Path.Combine(build, "index.bin")));
            if (Platforms.OfBuild(Path.Combine(build, "files")) is { } fromPrograms)
            {
                return fromPrograms; // also when the old server could not tell which program to start
            }

            if (index.Launch is { } launch)
            {
                return Platforms.OfProgram(BuildPaths.Combine(Path.Combine(build, "files"), launch))
                    ?? (launch.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? "win-x64" : "linux-x64");
            }
        }
        catch (Exception e) when (e is IOException or JsonException or InvalidDataException or UnauthorizedAccessException or NullReferenceException)
        {
        }

        return "win-x64";
    }

    /// <summary>
    /// What is in an app's incoming folder besides its system folders (names), leaving out what file browsers put
    /// there by themselves (.DS_Store, desktop.ini, Thumbs.db).
    /// </summary>
    private static List<string> StrayEntries(string appIncoming)
        => Directory.EnumerateFileSystemEntries(appIncoming).Select(Path.GetFileName).OfType<string>()
            .Where(n => !Platforms.IsValid(n) && !n.StartsWith('.') && !n.Equals("desktop.ini", StringComparison.OrdinalIgnoreCase) && !n.Equals("Thumbs.db", StringComparison.OrdinalIgnoreCase))
            .Order(StringComparer.OrdinalIgnoreCase)
            .ToList();

    private static bool IsMissingOrEmpty(string directory) => !Directory.Exists(directory) || !Directory.EnumerateFileSystemEntries(directory).Any();

    private static void DeleteIfEmpty(string directory)
    {
        try
        {
            if (Directory.Exists(directory) && !Directory.EnumerateFileSystemEntries(directory).Any())
            {
                Directory.Delete(directory);
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
        }
    }
}
