using System.Text.RegularExpressions;
using DeveUpdater.Core.Index;

namespace DeveUpdater.Core.Publishing;

/// <summary>What the server is doing with an app's incoming folder.</summary>
public enum AppActivity
{
    /// <summary>Nothing to do: the current build is what is in incoming/ (or incoming/ is empty).</summary>
    Idle,

    /// <summary>Files are arriving in incoming/; waiting until nothing has changed for a while.</summary>
    Receiving,

    /// <summary>Copying and hashing the new build (players still get the current one).</summary>
    Publishing,

    /// <summary>The last publish failed (see <see cref="AppState.ActivityText"/>); tried again when the folder changes.</summary>
    Failed,

    /// <summary>A new build is being uploaded (see <see cref="AppState.Upload"/>); incoming/ waits until it is done.</summary>
    Uploading,
}

/// <summary>
/// One build of an app as the server sees it (the build of one system): its folders, its current build and what is
/// happening to it. <see cref="GameView"/> puts an app's builds together.
/// </summary>
public sealed class AppState
{
    private long _publishDone;

    internal AppState(string name, string incoming, AppBuildStore store)
    {
        Name = name;
        (Game, var platform) = Platforms.SplitSlotKey(name);
        Platform = platform ?? throw new ArgumentException($"'{name}' does not name a system.", nameof(name));
        IncomingDirectory = incoming;
        Store = store;
    }

    /// <summary>"{app}@{system}" (see <see cref="Platforms.SlotKey"/>).</summary>
    public string Name { get; }

    /// <summary>The app (game) this is a build of.</summary>
    public string Game { get; }

    /// <summary>The system this is the build of: "win-x64", "win-arm64", "linux-x64" or "linux-arm64".</summary>
    public string Platform { get; }

    /// <summary>incoming/{app}/{system}: where you copy new builds.</summary>
    public string IncomingDirectory { get; }

    public AppBuildStore Store { get; }

    public string DisplayName { get; internal set; } = string.Empty;

    /// <summary>Hidden from players (settings.json "hidden": true; see <see cref="AppSettings.Hidden"/>).</summary>
    public bool Hidden { get; internal set; }

    public AppActivity Activity { get; internal set; }

    /// <summary>The activity in words, for the dashboard and the downloaders.</summary>
    public string? ActivityText { get; internal set; }

    /// <summary>A problem with the app's setup (unreadable settings, no program to start), or null.</summary>
    public string? Problem { get; internal set; }

    /// <summary>Bytes copied and hashed so far while <see cref="AppActivity.Publishing"/>.</summary>
    public long PublishDone => Interlocked.Read(ref _publishDone);

    /// <summary>Total bytes of the build being published.</summary>
    public long PublishTotal { get; internal set; }

    /// <summary>The snapshot that was last seen in incoming/{app}.</summary>
    internal SourceSnapshot? Seen { get; set; }

    internal DateTimeOffset LastChange { get; set; }

    internal string? FailedHash { get; set; }

    internal DateTime SettingsWriteTime { get; set; }

    /// <summary>The upload in progress, or null.</summary>
    public Uploading.UploadSession? Upload { get; internal set; }

    internal void AddPublishProgress(long bytes) => Interlocked.Add(ref _publishDone, bytes);

    internal void ResetPublishProgress(long total)
    {
        Interlocked.Exchange(ref _publishDone, 0);
        PublishTotal = total;
    }
}

/// <summary>
/// An app (game) with its builds, one per system (see <see cref="Platforms"/>). A snapshot: get a new one for changes.
/// </summary>
public sealed class GameView
{
    internal GameView(string name, IReadOnlyList<AppState> slots, string? problem = null)
    {
        Name = name;
        Slots = slots;
        Problem = problem;
    }

    public string Name { get; }

    /// <summary>The app's builds as the server knows them (also without a published build), by system.</summary>
    public IReadOnlyList<AppState> Slots { get; }

    /// <summary>The first build (the settings, icon and ignore list in apps/{app}/ are the same for all of them).</summary>
    public AppState Main => Slots.FirstOrDefault(s => s.Store.Current != null) ?? Slots[0];

    public string DisplayName => Main.DisplayName;

    /// <summary>Hidden from players: only Dampf with the password for hidden games, and the admin, see it.</summary>
    public bool Hidden => Slots.Any(s => s.Hidden); // (they all read the same settings.json; any says so: hidden)

    /// <summary>Something wrong with the app's incoming folder (files outside the system folders), or null.</summary>
    public string? Problem { get; }

    /// <summary>The systems the app has a published build for.</summary>
    public IReadOnlyList<string> Systems => Published.Select(s => s.Platform).ToList();

    /// <summary>The builds that are published, by system.</summary>
    public IReadOnlyList<AppState> Published => Slots.Where(s => s.Store.Current != null).ToList();

    /// <summary>The build a PC of <paramref name="platform"/> gets (see <see cref="Platforms.TryChoose"/>), or null when none runs on it.</summary>
    public AppState? Choose(string? platform)
    {
        var published = Published;
        return Platforms.TryChoose(platform, published.Select(s => s.Platform).ToList(), out var chosen) ? published.First(s => s.Platform == chosen) : null;
    }

    /// <summary>The build with this fingerprint among the app's current builds.</summary>
    public (AppState Slot, PublishedBuild Build)? FindBuild(string fingerprint)
        => Slots.Select(s => (Slot: s, Build: s.Store.Current)).FirstOrDefault(x => x.Build?.Fingerprint == fingerprint) is { Build: { } build } found ? (found.Slot, build) : null;

    /// <summary>The files of the published builds (except <paramref name="except"/>'s), by content.</summary>
    public SharedFiles BuildFiles(AppState? except = null)
        => new(Published.Where(s => s != except).Select(s => s.Store.Current).OfType<PublishedBuild>());

    /// <summary>
    /// The build that a new build of <paramref name="platform"/> is compared with when it is uploaded: its own current
    /// one, else another system's (the same operating system, then Windows x64, then any), so that what the systems
    /// share (most of a game's data) is not sent again.
    /// </summary>
    public PublishedBuild? BaseFor(string platform)
    {
        var published = Published;
        string os = platform.Split('-')[0];
        return (published.FirstOrDefault(s => s.Platform == platform)
            ?? published.FirstOrDefault(s => s.Platform.StartsWith(os + "-", StringComparison.Ordinal))
            ?? published.FirstOrDefault(s => s.Platform == "win-x64")
            ?? published.FirstOrDefault())?.Store.Current;
    }
}

/// <summary>
/// All apps of the server and the "is the copy finished?" logic: every few seconds <see cref="Tick"/> lists each
/// incoming folder; a folder whose files have not changed for <see cref="Settle"/> and that differs from the current
/// build is due for publishing.
/// </summary>
/// <remarks>
/// <code>
/// data/
///   incoming/{app}/{system}/   you copy a complete build here, e.g. incoming/mygame/win-x64/ (create incoming/mygame/
///                              and the server makes a folder for each system in it)
///   apps/{app}/                the app's settings.json, icon.ico and .dupignore (the same for all its builds)
///   apps/{app}/{system}/       the server's copy of that system's current build (see <see cref="AppBuildStore"/>)
/// </code>
/// <para>An app (or one system's build) whose folders are all gone is forgotten: delete apps/{app} (and
/// incoming/{app}) to remove an app, apps/{app}/{system} (and empty incoming/{app}/{system}) to remove one build.</para>
/// <para>"Changed" means a file was added, removed, or got another size or last write time. A copy over the network
/// keeps changing at least one file (it grows), so a folder that has been quiet for the whole settle time is complete.
/// If a copy stalls for longer than that and continues later, the publish notices that the folder changed while it
/// was read and waits again, and a copy that continues after a publish simply leads to another publish.</para>
/// </remarks>
public sealed partial class AppCatalog
{
    private readonly object _lock = new();
    private readonly Dictionary<string, AppState> _apps = new(StringComparer.Ordinal);
    private Dictionary<string, string> _problems = new(StringComparer.Ordinal);
    private IReadOnlyList<string> _generalProblems = [];
    private readonly BuildSigner _signer;

    public AppCatalog(string dataDirectory, TimeSpan settle, int blockSize, BuildSigner signer)
    {
        DataDirectory = Path.GetFullPath(dataDirectory);
        Settle = settle;
        BlockSize = blockSize;
        _signer = signer;
        Directory.CreateDirectory(IncomingDirectory);
        Directory.CreateDirectory(AppsDirectory);
        try
        {
            MigrateOldLayout();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            Migrated = [$"Moving the data to the folder layout of 1.0.19 stopped: {e.Message}"];
        }
    }

    public string DataDirectory { get; }

    public string IncomingDirectory => Path.Combine(DataDirectory, "incoming");

    public string AppsDirectory => Path.Combine(DataDirectory, "apps");

    /// <summary>How long a folder must stay unchanged before it is published.</summary>
    public TimeSpan Settle { get; }

    public int BlockSize { get; }

    /// <summary>Every build of every app ("{app}@{system}").</summary>
    public IReadOnlyList<AppState> Apps
    {
        get
        {
            lock (_lock)
            {
                return _apps.Values.OrderBy(a => a.Name, StringComparer.OrdinalIgnoreCase).ToList();
            }
        }
    }

    /// <summary>The apps (games) with their builds, by name.</summary>
    public IReadOnlyList<GameView> Games
    {
        get
        {
            lock (_lock)
            {
                return _apps.Values.GroupBy(a => a.Game, StringComparer.Ordinal)
                    .Select(g => new GameView(g.Key, g.OrderBy(s => Platforms.Order(s.Platform)).ToList(), _problems.GetValueOrDefault(g.Key)))
                    .OrderBy(g => g.Name, StringComparer.OrdinalIgnoreCase)
                    .ToList();
            }
        }
    }

    /// <summary>
    /// Whether <paramref name="name"/> (a game, or "{game}@{system}") is a hidden game, whatever the case it is written
    /// in (so no way of writing it gets around that).
    /// </summary>
    public bool IsHidden(string name)
    {
        string game = Platforms.SplitSlotKey(name).Game;
        lock (_lock)
        {
            return _apps.Values.Any(a => a.Hidden && a.Game.Equals(game, StringComparison.OrdinalIgnoreCase));
        }
    }

    /// <summary>The app (game) <paramref name="name"/> with its builds, or null (also for the reserved name "dampf").</summary>
    public GameView? FindGame(string name)
    {
        if (IsReservedName(name))
        {
            return null;
        }

        lock (_lock)
        {
            var slots = _apps.Values.Where(a => a.Game == name).OrderBy(s => Platforms.Order(s.Platform)).ToList();
            return slots.Count == 0 ? null : new GameView(name, slots, _problems.GetValueOrDefault(name));
        }
    }

    public AppState? Find(string name)
    {
        lock (_lock)
        {
            return _apps.GetValueOrDefault(name);
        }
    }

    /// <summary>App names are folder names that also work in URLs: letters, digits, '.', '-' and '_'.</summary>
    public static bool IsValidName(string name) => name.Length is > 0 and <= 64 && NamePattern().IsMatch(name);

    /// <summary>
    /// Whether <paramref name="name"/> is taken by the server itself, so no game can have it: "dampf" is the name Dampf
    /// (the app with every game) is built and updated under (see <see cref="Dampf"/>).
    /// </summary>
    public static bool IsReservedName(string name) => string.Equals(name, Dampf.Name, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Problems that belong to no game: folders the server cannot use as a game (a game named after Dampf), for the
    /// dashboard. A game's own problems are on the game (<see cref="GameView.Problem"/>).
    /// </summary>
    public IReadOnlyList<string> Problems
    {
        get
        {
            lock (_lock)
            {
                return _generalProblems;
            }
        }
    }

    /// <summary>"{app}@{system}": the build of one system (see <see cref="Platforms.SlotKey"/>).</summary>
    public static bool IsValidSlotKey(string key)
    {
        var (game, platform) = Platforms.SplitSlotKey(key);
        return IsValidName(game) && !IsReservedName(game) && Platforms.IsValid(platform);
    }

    /// <summary>Why <paramref name="key"/> is not a valid build name, for error messages.</summary>
    public static string InvalidSlotKeyMessage(string key)
        => Platforms.SplitSlotKey(key) is var (game, platform) && !IsValidName(game)
            ? $"'{game}' is not a valid app name: use letters, digits, '.', '-' and '_' (at most 64)."
            : IsReservedName(game)
                ? $"'{game}' is the name of the Dampf app on this server, so no game can have it: give the game another name (for example {game}-game)."
            : platform == null
                ? $"Say which system this build of {game} is for: win-x64, win-arm64, linux-x64 or linux-arm64 (--platform; deveupdater 1.0.19 and newer work it out from the game's program)."
                : $"'{platform}' is not a system: use win-x64, win-arm64, linux-x64 or linux-arm64.";

    /// <summary>
    /// Looks at every incoming folder once, updates each app's activity, and returns the apps that are due for
    /// publishing (in name order). Apps that are publishing are left alone.
    /// </summary>
    public IReadOnlyList<AppState> Tick(DateTimeOffset now)
    {
        var due = new List<AppState>();
        foreach (var app in Discover())
        {
            if (app.Activity is AppActivity.Publishing or AppActivity.Uploading)
            {
                continue;
            }

            RefreshSettings(app);
            var snapshot = SourceSnapshot.Take(app.IncomingDirectory, app.Store.Ignore.IsIgnored);
            if (snapshot.Hash != app.Seen?.Hash)
            {
                app.Seen = snapshot;
                app.LastChange = now;
            }

            if (snapshot.IsEmpty || app.Store.Current?.Record.SourceHash == snapshot.Hash)
            {
                app.Activity = AppActivity.Idle;
                app.ActivityText = null;
            }
            else if (app.FailedHash == snapshot.Hash)
            {
                // Failed with exactly these files: wait for a change instead of failing again every few seconds.
            }
            else if (now - app.LastChange >= Settle)
            {
                due.Add(app);
            }
            else
            {
                var left = Settle - (now - app.LastChange);
                app.Activity = AppActivity.Receiving;
                app.ActivityText = $"Receiving a new build ({snapshot.Entries.Count:N0} files, {Format.Bytes(snapshot.TotalSize)} so far). It is published when nothing has changed for {Format.Duration(Settle)} (in {Format.Duration(left)} at the earliest).";
            }
        }

        return due;
    }

    /// <summary>
    /// The build called <paramref name="name"/> (an app, or "{app}@{system}"), created (its folder in apps/) when it
    /// does not exist yet: an upload can create a new app, or a new system's build, without an incoming folder.
    /// </summary>
    /// <exception cref="ArgumentException">The name is not a valid app name.</exception>
    public AppState GetOrAdd(string name)
    {
        if (!IsValidSlotKey(name))
        {
            throw new ArgumentException(InvalidSlotKeyMessage(name), nameof(name));
        }

        Directory.CreateDirectory(StoreDirectory(name));
        Discover();
        return Find(name)!;
    }

    /// <summary>"incoming/game/win-x64", for messages.</summary>
    private static string RelativeIncoming(AppState app) => $"incoming/{app.Game}/{app.Platform}";

    /// <summary>apps/{app}/{system}.</summary>
    private string StoreDirectory(string key)
    {
        var (game, platform) = Platforms.SplitSlotKey(key);
        return Path.Combine(AppsDirectory, game, platform!);
    }

    /// <summary>Publishes the app's incoming folder as it was last seen (see <see cref="AppBuildStore.Publish"/>).</summary>
    public PublishOutcome Publish(AppState app, CancellationToken token = default)
    {
        var snapshot = app.Seen ?? SourceSnapshot.Take(app.IncomingDirectory, app.Store.Ignore.IsIgnored);
        lock (app)
        {
            // Queued before an upload of the same build started (UploadReceiver.Start takes the same lock).
            if (app.Upload != null || app.Activity is AppActivity.Uploading or AppActivity.Publishing)
            {
                return PublishOutcome.Busy;
            }

            app.Activity = AppActivity.Publishing;
        }

        app.ActivityText = $"Preparing the new build: copying and hashing {snapshot.Entries.Count:N0} files ({Format.Bytes(snapshot.TotalSize)}). Players get the current build meanwhile.";
        app.ResetPublishProgress(snapshot.TotalSize);
        try
        {
            var outcome = app.Store.Publish(app.IncomingDirectory, snapshot, _signer, BlockSize, app.AddPublishProgress, token, FindGame(app.Game)?.BuildFiles(except: app));
            RefreshSettings(app, force: true);
            switch (outcome)
            {
                case PublishOutcome.SourceChanged:
                    app.Activity = AppActivity.Receiving;
                    app.ActivityText = "The files changed while they were being read, so the copy is not finished yet. Waiting until nothing changes.";
                    app.Seen = null;
                    break;
                default:
                    app.Activity = AppActivity.Idle;
                    app.ActivityText = null;
                    break;
            }

            return outcome;
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            app.Activity = AppActivity.Failed;
            app.ActivityText = $"Publishing failed: {e.Message} It is tried again when the files in {RelativeIncoming(app)} change.";
            app.FailedHash = snapshot.Hash;
            return PublishOutcome.SourceChanged;
        }
    }

    /// <summary>
    /// The builds: every system folder of every app in incoming/ (incoming/{app}/{system}; a new app folder gets one per
    /// system), plus the builds in apps/{app}/{system} without one. Builds whose folders are all gone are forgotten
    /// (unless busy). Files in an app's incoming folder outside the system folders are reported as its problem.
    /// </summary>
    private List<AppState> Discover()
    {
        var names = new SortedSet<string>(StringComparer.Ordinal);
        var problems = new Dictionary<string, string>(StringComparer.Ordinal);
        var general = new List<string>();
        var oldStyle = new List<(string Game, string Folder)>();
        foreach (var dir in Directory.Exists(IncomingDirectory) ? Directory.EnumerateDirectories(IncomingDirectory) : [])
        {
            string game = Path.GetFileName(dir);
            if (!IsValidName(game))
            {
                if (Platforms.SplitSlotKey(game) is (var named, not null) && IsValidName(named))
                {
                    oldStyle.Add((named, game));
                }

                continue;
            }

            if (IsReservedName(game))
            {
                general.Add($"incoming/{game} is not published: \"{game}\" is the name of the Dampf app (every game in one program). Give the game another folder name, for example incoming/{game}-game.");
                continue;
            }

            foreach (string platform in Platforms.Known)
            {
                string folder = Path.Combine(dir, platform);
                try
                {
                    Directory.CreateDirectory(folder);
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                {
                    // Read-only: the folders that are there still work.
                }

                if (Directory.Exists(folder))
                {
                    names.Add(Platforms.SlotKey(game, platform));
                }
            }

            if (StrayEntries(dir) is { Count: > 0 } stray)
            {
                problems[game] = $"incoming/{game} has {string.Join(", ", stray.Take(3))}{(stray.Count > 3 ? $" and {stray.Count - 3} more" : string.Empty)} outside its system folders: they are not published."
                    + $" Move the build into incoming/{game}/win-x64/ (or the folder of the system it is for).";
            }
        }

        foreach (var dir in Directory.Exists(AppsDirectory) ? Directory.EnumerateDirectories(AppsDirectory) : [])
        {
            string game = Path.GetFileName(dir);
            if (IsReservedName(game))
            {
                general.Add($"apps/{game} is not served: \"{game}\" is the name of the Dampf app. Move the game to another name.");
            }
            else if (IsValidName(game))
            {
                foreach (var platform in Directory.EnumerateDirectories(dir).Select(Path.GetFileName).Where(Platforms.IsValid))
                {
                    names.Add(Platforms.SlotKey(game, platform!));
                }
            }
        }

        foreach (var (game, folder) in oldStyle)
        {
            if (names.Any(n => Platforms.SplitSlotKey(n).Game == game) && !problems.ContainsKey(game))
            {
                var (_, platform) = Platforms.SplitSlotKey(folder);
                problems[game] = $"incoming/{folder} is not used any more: move its files into incoming/{game}/{(Platforms.IsValid(platform) ? platform : "win-x64")}/.";
            }
        }

        lock (_lock)
        {
            _problems = problems;
            _generalProblems = general;

            // apps/{app}/{system} was deleted (the incoming folder stays, the server makes it): the build is gone.
            foreach (var deleted in _apps.Values.Where(a => a.Store.Current != null && !Directory.Exists(a.Store.Directory) && a.Activity is not (AppActivity.Publishing or AppActivity.Uploading)).ToList())
            {
                _apps.Remove(deleted.Name);
            }

            foreach (var name in names.Where(n => !_apps.ContainsKey(n)))
            {
                var (game, platform) = Platforms.SplitSlotKey(name);
                var store = new AppBuildStore(name, StoreDirectory(name), Path.Combine(AppsDirectory, game), platform!);
                var app = new AppState(name, Path.Combine(IncomingDirectory, game, platform!), store);
                _apps[name] = app;
                RefreshSettings(app, force: true);
            }

            foreach (var gone in _apps.Values.Where(a => !names.Contains(a.Name) && a.Activity is not (AppActivity.Publishing or AppActivity.Uploading)).ToList())
            {
                _apps.Remove(gone.Name);
            }

            return _apps.Values.ToList();
        }
    }

    /// <summary>Re-reads settings.json when it changed, and applies a new program or arguments to the current build.</summary>
    /// <summary>
    /// Applies the app's settings and ignore list to its current build now (after they were edited in the
    /// dashboard). Returns the number of files of the current build that are now left out, or -1 when nothing changed.
    /// </summary>
    public int ApplySettingsNow(AppState app) => RefreshSettings(app, force: true);

    private int RefreshSettings(AppState app, bool force = false)
    {
        static DateTime TimeOf(string path) => File.Exists(path) ? File.GetLastWriteTimeUtc(path) : DateTime.MinValue;
        var time = new DateTime(Math.Max(TimeOf(app.Store.SettingsPath).Ticks, TimeOf(app.Store.IgnorePath).Ticks), DateTimeKind.Utc);
        if (!force && time == app.SettingsWriteTime)
        {
            return -1;
        }

        app.SettingsWriteTime = time;
        var settings = AppSettings.Load(app.Store.SettingsPath, out var problem);
        app.DisplayName = string.IsNullOrWhiteSpace(settings.DisplayName) ? app.Game : settings.DisplayName.Trim();
        app.Hidden = settings.Hidden == true;
        int leftOut = -1;
        if (app.Activity is not (AppActivity.Publishing or AppActivity.Uploading))
        {
            // A changed ignore list changes what incoming/ looks like, not what is in it. When incoming/ is still
            // what the current build stands for (under the old list), that stays so under the new one: otherwise an
            // older copy there would be published over, say, an uploaded build.
            var ignore = app.Store.Ignore;
            if (app.Store.Current is { Record: var record } && (record.IgnoreText ?? string.Empty) != ignore.Text)
            {
                var before = IgnoreList.Parse(record.IgnoreText);
                bool stillTheSame = record.SourceHash != null && SourceSnapshot.Take(app.IncomingDirectory, before.IsIgnored).Hash == record.SourceHash;
                app.Store.UpdateSource(stillTheSame ? SourceSnapshot.Take(app.IncomingDirectory, ignore.IsIgnored).Hash : record.SourceHash, ignore.Text);
            }

            leftOut = app.Store.ApplySettings(_signer);
        }

        if (app.Store.Current is { } current)
        {
            LaunchDetector.Choose(current.Index.Files, settings.For(app.Platform).Launch, out var launchProblem);
            problem = problem == null ? launchProblem : launchProblem == null ? problem : problem + " " + launchProblem;
        }

        app.Problem = problem;
        return leftOut;
    }

    [GeneratedRegex("^[A-Za-z0-9][A-Za-z0-9._-]*$")]
    private static partial Regex NamePattern();
}
