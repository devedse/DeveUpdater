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

/// <summary>One app as the server sees it: its folders, its current build and what is happening to it.</summary>
public sealed class AppState
{
    private long _publishDone;

    internal AppState(string name, string incoming, AppBuildStore store)
    {
        Name = name;
        IncomingDirectory = incoming;
        Store = store;
    }

    public string Name { get; }

    /// <summary>incoming/{app}: where you copy new builds.</summary>
    public string IncomingDirectory { get; }

    public AppBuildStore Store { get; }

    public string DisplayName { get; internal set; } = string.Empty;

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
/// All apps of the server and the "is the copy finished?" logic: every few seconds <see cref="Tick"/> lists each
/// incoming folder; a folder whose files have not changed for <see cref="Settle"/> and that differs from the current
/// build is due for publishing.
/// </summary>
/// <remarks>
/// <code>
/// data/
///   incoming/{app}/     you copy the complete build here (create the folder once per app)
///   apps/{app}/         the server's copy of the current build (see <see cref="AppBuildStore"/>)
/// </code>
/// <para>"Changed" means a file was added, removed, or got another size or last write time. A copy over the network
/// keeps changing at least one file (it grows), so a folder that has been quiet for the whole settle time is complete.
/// If a copy stalls for longer than that and continues later, the publish notices that the folder changed while it
/// was read and waits again, and a copy that continues after a publish simply leads to another publish.</para>
/// </remarks>
public sealed partial class AppCatalog
{
    private readonly object _lock = new();
    private readonly Dictionary<string, AppState> _apps = new(StringComparer.Ordinal);
    private readonly BuildSigner _signer;

    public AppCatalog(string dataDirectory, TimeSpan settle, int blockSize, BuildSigner signer)
    {
        DataDirectory = Path.GetFullPath(dataDirectory);
        Settle = settle;
        BlockSize = blockSize;
        _signer = signer;
        Directory.CreateDirectory(IncomingDirectory);
        Directory.CreateDirectory(AppsDirectory);
    }

    public string DataDirectory { get; }

    public string IncomingDirectory => Path.Combine(DataDirectory, "incoming");

    public string AppsDirectory => Path.Combine(DataDirectory, "apps");

    /// <summary>How long a folder must stay unchanged before it is published.</summary>
    public TimeSpan Settle { get; }

    public int BlockSize { get; }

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
                app.ActivityText = app.Store.Current == null ? $"Waiting for a build: copy it into incoming/{app.Name}." : null;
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
    /// The app called <paramref name="name"/>, created (an apps/{name} folder) when it does not exist yet: an upload can
    /// create a new app without an incoming folder.
    /// </summary>
    /// <exception cref="ArgumentException">The name is not a valid app name.</exception>
    public AppState GetOrAdd(string name)
    {
        if (!IsValidName(name))
        {
            throw new ArgumentException($"'{name}' is not a valid app name: use letters, digits, '.', '-' and '_' (at most 64).", nameof(name));
        }

        Directory.CreateDirectory(Path.Combine(AppsDirectory, name));
        Discover();
        return Find(name)!;
    }

    /// <summary>Publishes the app's incoming folder as it was last seen (see <see cref="AppBuildStore.Publish"/>).</summary>
    public PublishOutcome Publish(AppState app, CancellationToken token = default)
    {
        var snapshot = app.Seen ?? SourceSnapshot.Take(app.IncomingDirectory, app.Store.Ignore.IsIgnored);
        app.Activity = AppActivity.Publishing;
        app.ActivityText = $"Preparing the new build: copying and hashing {snapshot.Entries.Count:N0} files ({Format.Bytes(snapshot.TotalSize)}). Players get the current build meanwhile.";
        app.ResetPublishProgress(snapshot.TotalSize);
        try
        {
            var outcome = app.Store.Publish(app.IncomingDirectory, snapshot, _signer, BlockSize, app.AddPublishProgress, token);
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
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            app.Activity = AppActivity.Failed;
            app.ActivityText = $"Publishing failed: {e.Message} It is tried again when the files in incoming/{app.Name} change.";
            app.FailedHash = snapshot.Hash;
            return PublishOutcome.SourceChanged;
        }
    }

    /// <summary>The apps: every valid folder in incoming/, plus apps that have a build but no incoming folder any more.</summary>
    private List<AppState> Discover()
    {
        var names = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var root in new[] { IncomingDirectory, AppsDirectory })
        {
            foreach (var dir in Directory.Exists(root) ? Directory.EnumerateDirectories(root) : [])
            {
                string name = Path.GetFileName(dir);
                if (IsValidName(name))
                {
                    names.Add(name);
                }
            }
        }

        lock (_lock)
        {
            foreach (var name in names.Where(n => !_apps.ContainsKey(n)))
            {
                var app = new AppState(name, Path.Combine(IncomingDirectory, name), new AppBuildStore(name, Path.Combine(AppsDirectory, name)));
                _apps[name] = app;
                RefreshSettings(app, force: true);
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
        app.DisplayName = string.IsNullOrWhiteSpace(settings.DisplayName) ? app.Name : settings.DisplayName.Trim();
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
            LaunchDetector.Choose(current.Index.Files, settings.Launch, out var launchProblem);
            problem = problem == null ? launchProblem : launchProblem == null ? problem : problem + " " + launchProblem;
        }

        app.Problem = problem;
        return leftOut;
    }

    [GeneratedRegex("^[A-Za-z0-9][A-Za-z0-9._-]*$")]
    private static partial Regex NamePattern();
}
