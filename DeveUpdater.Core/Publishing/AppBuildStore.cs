using System.Text.Json;
using DeveUpdater.Core.Index;

namespace DeveUpdater.Core.Publishing;

/// <summary>
/// Optional settings of an app: <c>apps/{app}/settings.json</c>. Everything has a default; the file is only needed to
/// override a guess.
/// </summary>
public sealed record AppSettings
{
    /// <summary>The name players see (default: the folder name).</summary>
    public string? DisplayName { get; init; }

    /// <summary>The program to start, relative to the build (default: the only .exe at the top of the build).</summary>
    public string? Launch { get; init; }

    /// <summary>Command-line arguments for the program.</summary>
    public string? Arguments { get; init; }

    /// <summary>
    /// Hidden from players: Dampf shows the game only in its hidden mode (K, F and C together). For the whole game (not
    /// per system). Whoever uploads can hide a game; only the admin shows it again.
    /// </summary>
    public bool? Hidden { get; init; }

    /// <summary>
    /// Other settings for the builds of one system (see <see cref="Core.Platforms"/>):
    /// <c>"platforms": { "linux-x64": { "launch": "Game.x86_64" } }</c>. What is not set there comes from above.
    /// </summary>
    public Dictionary<string, AppSettings>? Platforms { get; init; }

    /// <summary>The program and arguments for the build of <paramref name="platform"/> (null: the default build).</summary>
    public (string? Launch, string? Arguments) For(string? platform)
        => platform != null && Platforms?.GetValueOrDefault(platform) is { } own ? (own.Launch ?? Launch, own.Arguments ?? Arguments) : (Launch, Arguments);

    /// <summary>Reads <paramref name="path"/>; defaults when it does not exist. Unreadable JSON is reported in <paramref name="problem"/>.</summary>
    public static AppSettings Load(string path, out string? problem)
    {
        problem = null;
        if (!File.Exists(path))
        {
            return new AppSettings();
        }

        try
        {
            return JsonSerializer.Deserialize(File.ReadAllText(path), DeveUpdaterJson.Default.AppSettings) ?? new AppSettings();
        }
        catch (Exception e) when (e is JsonException or IOException)
        {
            problem = $"settings.json could not be read ({e.Message}); the defaults are used.";
            return new AppSettings();
        }
    }
}

/// <summary>What the server remembers about the current build of an app: <c>apps/{app}/current.json</c>.</summary>
public sealed record CurrentBuildRecord
{
    public required string Fingerprint { get; init; }

    /// <summary>The folder below apps/{app}/builds/ that holds the build.</summary>
    public required string BuildId { get; init; }

    public DateTimeOffset PublishedAt { get; init; }

    /// <summary>The <see cref="SourceSnapshot.Hash"/> of incoming/{app} that this build was made from.</summary>
    public string? SourceHash { get; init; }

    /// <summary>The ignore list <see cref="SourceHash"/> was taken with (so a changed list is not mistaken for a changed folder).</summary>
    public string? IgnoreText { get; init; }
}

/// <summary>A published build, as served to downloaders.</summary>
public sealed class PublishedBuild
{
    public PublishedBuild(CurrentBuildRecord record, string buildDirectory, byte[] indexBytes, byte[] signature)
    {
        Record = record;
        BuildDirectory = buildDirectory;
        IndexBytes = indexBytes;
        Signature = signature;
        Index = BuildIndex.Parse(indexBytes);
    }

    public CurrentBuildRecord Record { get; }

    public string Fingerprint => Record.Fingerprint;

    /// <summary>apps/{app}/builds/{id}: holds files/, index.bin and index.sig.</summary>
    public string BuildDirectory { get; }

    /// <summary>The build's files (served with Range support).</summary>
    public string FilesDirectory => Path.Combine(BuildDirectory, "files");

    public byte[] IndexBytes { get; }

    public byte[] Signature { get; }

    public BuildIndex Index { get; }
}

/// <summary>What happened when a build was published.</summary>
public enum PublishOutcome
{
    /// <summary>The new build is live.</summary>
    Published,

    /// <summary>The files are the same as the current build's: nothing changes for players.</summary>
    Unchanged,

    /// <summary>The folder changed while it was being read (the copy was not finished); nothing changed.</summary>
    SourceChanged,

    /// <summary>The folder was empty; nothing changed.</summary>
    Empty,

    /// <summary>An upload of this build is running: incoming/ waits until it is done (then it is what is live).</summary>
    Busy,
}

/// <summary>
/// The server's files for one build of an app (its default build, or the build of one system): the current build
/// (copied from incoming/{app} and hashed), its index and signature, and the app's optional settings.
/// </summary>
/// <remarks>
/// <code>
/// apps/{app}/
///   settings.json, icon.ico        optional, written by you
///   current.json                   which build is live (written last, atomically)
///   builds/{date-time-fingerprint}/
///     files/…                      the build, exactly as it was in incoming/{app}
///     index.bin, index.sig         the file list with block hashes, and its signature
///   platforms/{system}/            the build of one system (see Platforms), if any: current.json, builds/, uploads/
/// </code>
/// <para>Publishing copies incoming/{app} into a new folder while hashing it, so your folder is only read and players
/// keep downloading the current build meanwhile. Only when the copy is complete and the folder did not change during it
/// does current.json switch to the new build; then the old build is deleted.</para>
/// <para>Files that are the same as a file of the app's other builds (another system's) become hard links to it before
/// the build goes live: data the builds share is stored once (see <see cref="SharedFiles"/>).</para>
/// </remarks>
public sealed class AppBuildStore
{
    private readonly object _lock = new();
    private PublishedBuild? _current;

    /// <param name="appDirectory">apps/{app}, or apps/{app}/platforms/{system} for the build of one system.</param>
    /// <param name="settingsDirectory">Where the app's settings, icon and ignore list are (default: <paramref name="appDirectory"/>).</param>
    /// <param name="platform">The system this is the build of; null for the default build.</param>
    public AppBuildStore(string name, string appDirectory, string? settingsDirectory = null, string? platform = null)
    {
        Name = name;
        Directory = appDirectory;
        SettingsDirectory = settingsDirectory ?? appDirectory;
        Platform = platform;
        Load();
    }

    public string Name { get; }

    /// <summary>apps/{app}, or apps/{app}/platforms/{system}.</summary>
    public string Directory { get; }

    /// <summary>apps/{app}: the settings, icon and ignore list, the same for every system's build.</summary>
    public string SettingsDirectory { get; }

    /// <summary>The system this is the build of; null for the default build.</summary>
    public string? Platform { get; }

    public string SettingsPath => Path.Combine(SettingsDirectory, "settings.json");

    public string IconPath => Path.Combine(SettingsDirectory, "icon.ico");

    /// <summary>apps/{app}/.dupignore: the files that are not part of the build (see <see cref="IgnoreList"/>).</summary>
    public string IgnorePath => Path.Combine(SettingsDirectory, ".dupignore");

    /// <summary>The program and arguments from settings.json for this build.</summary>
    public (string? Launch, string? Arguments) LaunchSettings => AppSettings.Load(SettingsPath, out _).For(Platform);

    /// <summary>The app's ignore list (empty without a .dupignore).</summary>
    public IgnoreList Ignore => IgnoreList.Load(IgnorePath);

    /// <summary>Saves the ignore list (an empty text removes the file).</summary>
    public void SaveIgnore(string text)
    {
        System.IO.Directory.CreateDirectory(SettingsDirectory);
        if (string.IsNullOrWhiteSpace(text))
        {
            File.Delete(IgnorePath);
            return;
        }

        WriteAtomically(IgnorePath, System.Text.Encoding.UTF8.GetBytes(text.ReplaceLineEndings("\n")));
    }

    private string BuildsDirectory => Path.Combine(Directory, "builds");

    private string CurrentPath => Path.Combine(Directory, "current.json");

    /// <summary>The live build, or null when none has been published.</summary>
    public PublishedBuild? Current
    {
        get
        {
            lock (_lock)
            {
                return _current;
            }
        }
    }

    /// <summary>Reads current.json and the build it names; a missing or damaged build counts as none.</summary>
    private void Load()
    {
        try
        {
            var record = File.Exists(CurrentPath) ? JsonSerializer.Deserialize(File.ReadAllText(CurrentPath), DeveUpdaterJson.Default.CurrentBuildRecord) : null;
            if (record != null)
            {
                string dir = Path.Combine(BuildsDirectory, record.BuildId);
                _current = new PublishedBuild(record, dir, File.ReadAllBytes(Path.Combine(dir, "index.bin")), File.ReadAllBytes(Path.Combine(dir, "index.sig")));
            }
        }
        catch (Exception e) when (e is IOException or JsonException or InvalidDataException or UnauthorizedAccessException)
        {
            _current = null;
        }

        // Left over from a publish that was interrupted, or an old build that could not be deleted then.
        if (System.IO.Directory.Exists(BuildsDirectory))
        {
            foreach (var dir in System.IO.Directory.EnumerateDirectories(BuildsDirectory))
            {
                if (_current == null || Path.GetFullPath(dir) != Path.GetFullPath(_current.BuildDirectory))
                {
                    DeleteQuietly(dir);
                }
            }
        }
    }

    /// <summary>
    /// Copies and hashes <paramref name="source"/> and makes it the current build, unless the folder changed while it
    /// was read or it is identical to the current build.
    /// </summary>
    /// <param name="before">The snapshot of the folder that was judged complete.</param>
    /// <param name="others">The files of the app's other builds: what the new build has in common with them is stored once.</param>
    public PublishOutcome Publish(string source, SourceSnapshot before, BuildSigner signer, int blockSize, Action<long>? progress = null, CancellationToken token = default, SharedFiles? others = null)
    {
        if (before.IsEmpty)
        {
            return PublishOutcome.Empty;
        }

        System.IO.Directory.CreateDirectory(BuildsDirectory);
        string temp = NewPreparationFolder();
        try
        {
            IReadOnlyList<IndexedFile> files;
            var ignore = Ignore;
            try
            {
                files = BuildIndexer.HashFolder(source, Path.Combine(temp, "files"), blockSize, 0, progress, token, ignore.IsIgnored);
            }
            catch (SourceChangedException)
            {
                return PublishOutcome.SourceChanged;
            }

            if (SourceSnapshot.Take(source, ignore.IsIgnored).Hash != before.Hash)
            {
                return PublishOutcome.SourceChanged;
            }

            return PublishPrepared(temp, files, blockSize, signer, before.Hash, ignore.Text, others);
        }
        finally
        {
            DeleteQuietly(temp);
        }
    }

    /// <summary>
    /// Makes a build that is already complete in <paramref name="prepared"/> (its files in prepared/files) the current
    /// one: adds the program to start (settings.json, or the guess), signs the index, moves the folder into builds/,
    /// switches current.json and deletes the previous build. A build identical to the current one changes nothing.
    /// </summary>
    /// <param name="sourceHash">The incoming/ snapshot this build stands for (so the watcher does not publish that folder again).</param>
    /// <param name="ignoreText">The ignore list <paramref name="sourceHash"/> was taken with.</param>
    /// <param name="others">The files of the app's other builds: files that are the same as one of theirs become links to it (stored once).</param>
    public PublishOutcome PublishPrepared(string prepared, IReadOnlyList<IndexedFile> files, int blockSize, BuildSigner signer, string? sourceHash, string? ignoreText = null, SharedFiles? others = null)
    {
        var (launch, arguments) = LaunchSettings;
        var index = new BuildIndex(blockSize, files, LaunchDetector.Choose(files, launch, out _), arguments ?? string.Empty);
        string fingerprint = index.Fingerprint;
        var current = Current;
        if (current?.Fingerprint == fingerprint)
        {
            var same = current.Record with { SourceHash = sourceHash, IgnoreText = ignoreText };
            WriteRecord(same);
            lock (_lock)
            {
                _current = new PublishedBuild(same, current.BuildDirectory, current.IndexBytes, current.Signature);
            }

            DeleteQuietly(prepared);
            return PublishOutcome.Unchanged;
        }

        others?.LinkInto(Path.Combine(prepared, "files"), files);
        byte[] bytes = index.ToBytes();
        byte[] signature = signer.Sign(bytes);
        File.WriteAllBytes(Path.Combine(prepared, "index.bin"), bytes);
        File.WriteAllBytes(Path.Combine(prepared, "index.sig"), signature);

        // A new folder name every time, so a build that is being served is never replaced in place.
        string id = $"{DateTime.UtcNow:yyyyMMdd-HHmmss}-{fingerprint[..8]}-{Guid.NewGuid().ToString("N")[..4]}";
        string final = Path.Combine(BuildsDirectory, id);
        System.IO.Directory.CreateDirectory(BuildsDirectory);
        System.IO.Directory.Move(prepared, final);
        var record = new CurrentBuildRecord { Fingerprint = fingerprint, BuildId = id, PublishedAt = DateTimeOffset.UtcNow, SourceHash = sourceHash, IgnoreText = ignoreText };
        WriteRecord(record);
        lock (_lock)
        {
            _current = new PublishedBuild(record, final, bytes, signature);
        }

        if (current != null && current.BuildDirectory != final)
        {
            DeleteQuietly(current.BuildDirectory);
        }

        return PublishOutcome.Published;
    }

    /// <summary>Records which incoming/ snapshot (taken with which ignore list) the current build stands for.</summary>
    public void UpdateSource(string? sourceHash, string ignoreText)
    {
        if (Current is not { } current)
        {
            return;
        }

        var record = current.Record with { SourceHash = sourceHash, IgnoreText = ignoreText };
        WriteRecord(record);
        lock (_lock)
        {
            _current = new PublishedBuild(record, current.BuildDirectory, current.IndexBytes, current.Signature);
        }
    }

    /// <summary>The folder where a new build is prepared before it goes live (on the same disk as builds/, so it can be moved there).</summary>
    public string NewPreparationFolder() => Path.Combine(BuildsDirectory, ".new-" + Guid.NewGuid().ToString("N"));

    /// <summary>
    /// Applies changed launch settings and the ignore list to the current build without hashing it again: the files
    /// stay on disk; the index gets the new program and arguments and loses the files that are now ignored, and so it
    /// gets a new fingerprint. (A file that is no longer ignored only comes back with the next build.) Returns the
    /// number of files that were left out, or -1 when nothing changed.
    /// </summary>
    public int ApplySettings(BuildSigner signer)
    {
        var current = Current;
        if (current == null)
        {
            return -1;
        }

        var (configured, configuredArguments) = LaunchSettings;
        var ignore = Ignore;
        var files = current.Index.Files.Where(f => !ignore.IsIgnored(f.Path)).ToList();
        string? launch = LaunchDetector.Choose(files, configured, out _);
        string arguments = configuredArguments ?? string.Empty;
        if (launch == current.Index.Launch && arguments == current.Index.Arguments && files.Count == current.Index.Files.Count)
        {
            return -1;
        }

        var index = new BuildIndex(current.Index.BlockSize, files, launch, arguments);
        byte[] bytes = index.ToBytes();
        byte[] signature = signer.Sign(bytes);
        WriteAtomically(Path.Combine(current.BuildDirectory, "index.bin"), bytes);
        WriteAtomically(Path.Combine(current.BuildDirectory, "index.sig"), signature);
        var record = current.Record with { Fingerprint = index.Fingerprint };
        WriteRecord(record);
        lock (_lock)
        {
            _current = new PublishedBuild(record, current.BuildDirectory, bytes, signature);
        }

        return current.Index.Files.Count - files.Count;
    }

    private void WriteRecord(CurrentBuildRecord record)
        => WriteAtomically(CurrentPath, JsonSerializer.SerializeToUtf8Bytes(record, DeveUpdaterJson.Default.CurrentBuildRecord));

    internal static void WriteAtomically(string path, byte[] bytes)
    {
        string temp = path + ".tmp";
        File.WriteAllBytes(temp, bytes);
        File.Move(temp, path, overwrite: true);
    }

    internal static void DeleteQuietly(string path)
    {
        try
        {
            if (System.IO.Directory.Exists(path))
            {
                System.IO.Directory.Delete(path, recursive: true);
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // In use or no permission: tried again at the next publish (the folder name is unique).
        }
    }
}

/// <summary>Decides which program the downloader starts after updating.</summary>
public static class LaunchDetector
{
    /// <summary>How to choose the program yourself, for the messages.</summary>
    public const string HowToChoose = "Choose it with --launch <path in the build> when uploading (or \"launch\" in the game's settings.json on the server).";

    /// <summary>
    /// The configured program when it is part of the build; otherwise the only .exe at the top of the build (an Unreal
    /// build has exactly one: MyGame.exe; helpers such as UnityCrashHandler64.exe or Godot's MyGame.console.exe do not
    /// count when there is another); otherwise the only executable file at the top that is not a library (MyGame.sh,
    /// or Unity's MyGame.x86_64 next to UnityPlayer.so). A build that is all in one folder (a zip unpacked into
    /// MyGame/) is looked into. Null when it cannot tell, with the reason in <paramref name="problem"/>.
    /// </summary>
    public static string? Choose(IReadOnlyList<IndexedFile> files, string? configured, out string? problem)
        => Choose(files.Select(f => (f.Path, f.Executable)).ToList(), configured, out problem);

    /// <inheritdoc cref="Choose(IReadOnlyList{IndexedFile}, string?, out string?)"/>
    /// <param name="files">The build's files: their paths (with /) and whether each is an executable file.</param>
    public static string? Choose(IReadOnlyList<(string Path, bool Executable)> files, string? configured, out string? problem)
    {
        problem = null;
        if (!string.IsNullOrWhiteSpace(configured))
        {
            string path = configured.Replace('\\', '/').TrimStart('/');
            if (files.Any(f => f.Path == path))
            {
                return path;
            }

            problem = $"The program to start ({configured}) is not part of the build.";
        }

        if (ChooseAtTop(files) is { } found)
        {
            return found;
        }

        // All in one folder (a zip unpacked into MyGame/): the program at the top of that folder.
        if (files.Count > 0 && files.All(f => f.Path.Contains('/')) && files.Select(f => f.Path[..f.Path.IndexOf('/')]).Distinct(StringComparer.Ordinal).ToList() is [var folder]
            && ChooseAtTop(files.Select(f => (f.Path[(folder.Length + 1)..], f.Executable)).ToList()) is { } inside)
        {
            return folder + "/" + inside;
        }

        var candidates = Programs(files);
        string found2 = candidates.Count == 0 ? string.Empty : $" Programs in the build: {string.Join(", ", candidates.Take(6))}{(candidates.Count > 6 ? ", …" : string.Empty)}.";
        var exes = files.Where(f => !f.Path.Contains('/') && IsExe(f.Path)).ToList();
        problem ??= exes.Count > 1
            ? $"There are several programs at the top of the build ({string.Join(", ", exes.Select(e => e.Path))}), so which one starts the game?"
            : "There is no program at the top of the build to start the game.";
        problem += found2 + " " + HowToChoose;
        return null;
    }

    /// <summary>The programs anywhere in the build, the likeliest first (not too deep, not a helper); for hints.</summary>
    public static IReadOnlyList<string> Programs(IReadOnlyList<(string Path, bool Executable)> files)
        => files.Where(f => (IsExe(f.Path) || f.Executable) && !IsLibrary(f.Path) && !IsHelper(f.Path))
            .OrderBy(f => f.Path.Count(c => c == '/')).ThenBy(f => f.Path, StringComparer.OrdinalIgnoreCase).Select(f => f.Path).ToList();

    private static string? ChooseAtTop(IReadOnlyList<(string Path, bool Executable)> files)
    {
        var top = files.Where(f => !f.Path.Contains('/')).ToList();
        var exes = top.Where(f => IsExe(f.Path)).ToList();
        if (exes.Count == 1)
        {
            return exes[0].Path;
        }

        if (exes.Count > 1 && exes.Where(f => !IsHelper(f.Path)).ToList() is [var game])
        {
            return game.Path; // Unity: the game, not UnityCrashHandler64.exe; Godot: not MyGame.console.exe
        }

        var programs = top.Where(f => f.Executable && !IsLibrary(f.Path)).ToList();
        if (exes.Count == 0 && (programs.Count == 1 || programs.Where(f => !IsHelper(f.Path)).Count() == 1))
        {
            return programs.Count == 1 ? programs[0].Path : programs.First(f => !IsHelper(f.Path)).Path;
        }

        return null;
    }

    private static bool IsExe(string path) => path.EndsWith(".exe", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// A program that comes with a game but is not the game: a crash reporter (UnityCrashHandler64.exe, crashpad_handler,
    /// CrashReportClient), an uninstaller, an installer of runtimes or prerequisites, or Godot's console version of the
    /// game (MyGame.console.exe).
    /// </summary>
    public static bool IsHelper(string path)
    {
        string name = Path.GetFileName(path);
        return name.Contains("crash", StringComparison.OrdinalIgnoreCase) || name.StartsWith("unins", StringComparison.OrdinalIgnoreCase)
            || name.Contains("redist", StringComparison.OrdinalIgnoreCase) || name.StartsWith("dxsetup", StringComparison.OrdinalIgnoreCase)
            || name.Contains("prereq", StringComparison.OrdinalIgnoreCase) || name.Contains("setup", StringComparison.OrdinalIgnoreCase)
            || name.EndsWith(".console.exe", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>A shared library (libGame.so, libfoo.so.1, .dylib, .dll): executable, but not something to start.</summary>
    private static bool IsLibrary(string path)
        => path.EndsWith(".so", StringComparison.OrdinalIgnoreCase) || path.Contains(".so.", StringComparison.OrdinalIgnoreCase)
            || path.EndsWith(".dylib", StringComparison.OrdinalIgnoreCase) || path.EndsWith(".dll", StringComparison.OrdinalIgnoreCase);
}
