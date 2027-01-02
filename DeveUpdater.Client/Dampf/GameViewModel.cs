using System.ComponentModel;
using System.Diagnostics;
using Avalonia.Media.Imaging;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using DeveUpdater.Client.ViewModels;
using DeveUpdater.Core;
using DeveUpdater.Core.Client;

namespace DeveUpdater.Client.Dampf;

/// <summary>How a game's line in the list looks.</summary>
public enum GameMood
{
    Quiet,
    Ready,
    News,
    Busy,
    Trouble,

    /// <summary>Installed or updated while the player was not looking (until they look at it).</summary>
    Fresh,
}

/// <summary>
/// One game in Dampf: the game's own downloader logic (<see cref="MainViewModel"/>, the same as its single downloader:
/// check, install, update, repair, play, the Windows build on Linux), plus Dampf's queue (one game updates at a time),
/// its line in the list, and its pictures.
/// </summary>
public sealed partial class GameViewModel : ObservableObject, IViewServices
{
    private readonly DampfViewModel _owner;
    private CancellationTokenSource? _waiting;
    private ScreenState _lastState;

    public GameViewModel(DampfViewModel owner, ClientContext context, AppInfo? info, Func<ClientContext, MainViewModel> newMain)
    {
        _owner = owner;
        Context = context;
        Info = info;
        Main = newMain(context);
        Main.View = this;
        _lastState = Main.State;
        Main.PropertyChanged += OnMainChanged;
        Main.Reported += Report;
    }

    public ClientContext Context { get; }

    /// <summary>The game's downloader logic.</summary>
    public MainViewModel Main { get; }

    public string Name => Context.App;

    public string DisplayName => Info?.DisplayName ?? Context.DisplayName;

    /// <summary>What the server's list says about the game's build for this PC.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(DisplayName), nameof(Facts), nameof(SizeText), nameof(Status), nameof(SystemText), nameof(ServerText))]
    private AppInfo? _info;

    [ObservableProperty]
    private Bitmap? _icon;

    /// <summary>Hidden from players: only shown in hidden mode (K, F and C).</summary>
    [ObservableProperty]
    private bool _hidden;

    [ObservableProperty]
    private Bitmap? _haze;

    /// <summary>Waiting for another game's update to finish first.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Status), nameof(StripText), nameof(Mood), nameof(ButtonText), nameof(IsBusy), nameof(CanUninstall), nameof(UninstallTip))]
    private bool _isWaiting;

    /// <summary>Whether the update that is running (or waiting) is one Dampf started by itself.</summary>
    public bool Automatic { get; private set; }

    /// <summary>Whether it is working or waiting its turn (the big button then stops it).</summary>
    public bool IsBusy => IsWaiting || Main.State == ScreenState.Working;

    public bool IsWorking => Main.State == ScreenState.Working;

    /// <summary>The line under the game's name in the list.</summary>
    /// <summary>The game is running (a program from its folder): it is not updated meanwhile (its files are in use).</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Status), nameof(StripText), nameof(Mood), nameof(ButtonText), nameof(ButtonTip), nameof(CanPress), nameof(CanCheckAll), nameof(CanUninstall), nameof(UninstallTip))]
    private bool _isRunning;

    /// <summary>Whether "Check all files" can be used: not while it updates or runs.</summary>
    public bool CanCheckAll => Main.ShowCheckAll && !IsRunning;

    public string Status => IsWaiting ? "Waiting in line"
        : IsRunning && Main.State != ScreenState.Working ? "Running"
        : Main.State switch
        {
            ScreenState.Checking => "Asking the server…",
            ScreenState.NotInstalled => Info is { TotalSize: > 0 } i ? $"Not installed, {Format.Bytes(i.TotalSize)}" : "Not installed",
            ScreenState.UpdateAvailable => "Update ready",
            ScreenState.NeedsRepair => "Needs a repair",
            ScreenState.UpToDate => Main.Offline ? "Playable, server not reachable" : Main.Error != null ? "Does not start" : _owner.Unseen(this) && LastSuccess is { } last ? Did(last) : "Ready to play",
            ScreenState.Working => Working,
            ScreenState.NoBuild => "No build yet",
            ScreenState.WaitingForBuild => "New build coming",
            ScreenState.OtherBuildOffered => "Windows build only",
            _ => "Something went wrong",
        };

    /// <summary>"Lowbeam: Updating, 61%", for the status bar.</summary>
    public string StripText => $"{DisplayName}: {Status}";

    public GameMood Mood => IsWaiting ? GameMood.News
        : Main.State switch
        {
            ScreenState.UpToDate => Main.Error != null && !Main.Offline ? GameMood.Trouble : _owner.Unseen(this) ? GameMood.Fresh : GameMood.Ready,
            ScreenState.UpdateAvailable or ScreenState.NeedsRepair or ScreenState.WaitingForBuild => GameMood.News,
            ScreenState.Working or ScreenState.Checking => GameMood.Busy,
            ScreenState.Failed => GameMood.Trouble,
            _ => GameMood.Quiet,
        };

    /// <summary>The big button: Install, Update, Repair, Play, Stop, Try again…</summary>
    public string ButtonText => IsWaiting ? "Leave the line"
        : IsRunning && Main.State != ScreenState.Working ? "Running"
        : Main.State switch
        {
            ScreenState.Working => "Stop",
            ScreenState.Failed or ScreenState.NoBuild => "Try again",
            _ => Main.ButtonText,
        };

    public string ButtonTip => IsWaiting ? "Another game is updating first; this one starts right after it. Click to take it out of the line."
        : IsRunning && Main.State != ScreenState.Working ? $"{DisplayName} is running. It is not updated while it runs (its files are in use): close it, and an update waiting for it starts (by itself, when Dampf updates games by itself)."
        : CanPlay ? $"{Main.ButtonTip} A double-click on it in the list does the same."
        : Main.ButtonTip;

    /// <summary>Whether the big button says Play.</summary>
    public bool CanPlay => !IsWaiting && !IsRunning && (Main.State == ScreenState.UpToDate || (Main.State == ScreenState.WaitingForBuild && Main.Installed));

    public bool CanPress => Main.State != ScreenState.Checking && !(Main.State == ScreenState.WaitingForBuild && !Main.Installed) && !(IsRunning && Main.State != ScreenState.Working);

    /// <summary>The system of the build ("Windows x64"), or the systems there are builds for when there is none for this PC ("Only for Windows x64").</summary>
    public string? SystemText => Info switch
    {
        { Fingerprint: null, Systems.Count: > 0 } i => "Only for " + string.Join(", ", i.Systems.Select(Platforms.Label)),
        { Fingerprint: not null, Platform: { } p } => Platforms.Label(p),
        _ => null,
    };

    /// <summary>What the server has: the build ("Build of 26 Dec 2026 03:50 · 11.3 GB · 71 files"), or for which systems.</summary>
    public string ServerText => Main.BuildText
        ?? (Info?.Systems is { Count: > 0 } systems ? "Builds for " + string.Join(", ", systems.Select(Platforms.Label)) + ", not for this PC's system." : "Nothing yet.");

    public string? SizeText => Info is { TotalSize: > 0 } i ? Format.Bytes(i.TotalSize) : null;

    /// <summary>When the build was published ("Updated today at 01:28").</summary>
    public string? Facts => Info?.PublishedAt is { } at ? "Published " + When(at.ToLocalTime()) : null;

    public bool ShowGauges => Main.State == ScreenState.Working;

    /// <summary>The update as the building of the status bar's line (the ground crew, the track gang, the train, the signal).</summary>
    public Trip Trip { get; } = new();

    /// <summary>How far the ground crew is, 0 to 1 (-1: not started); never back during one update.</summary>
    public double GroundAt => Trip.Ground;

    /// <summary>How far the track gang is, 0 to 1 (-1: not started).</summary>
    public double TrackAt => Trip.Track;

    /// <summary>How far along the finished line the little train is, 0 to 1.</summary>
    public double TrainAt => Trip.Train;

    /// <summary>Whether the signal is clear: the line is finished.</summary>
    public bool SignalClear => Trip.Clear;

    /// <summary>When the update going on now (or the last one) started, and whether the game was installed then.</summary>
    internal DateTimeOffset StartedAt { get; private set; }

    internal bool WasInstalled { get; private set; }

    /// <summary>
    /// The game's own sound, played after the toot when it is installed or updated, or when its icon is poked (mono,
    /// 44.1 kHz); null without one.
    /// </summary>
    public float[]? Sound
    {
        get;
        set
        {
            field = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(IconTip));
        }
    }

    /// <summary>Until when its sound plays (poking the icon again meanwhile only toots).</summary>
    internal DateTimeOffset SoundUntil { get; set; }

    /// <summary>The big icon's tip: what poking it does.</summary>
    public string IconTip => Sound != null ? $"{DisplayName}. Poke it: the game's own sound." : $"{DisplayName}. Poke it: a toot.";

    /// <summary>The big icon was poked: the game's own sound, or a toot without one (the view wobbles the icon).</summary>
    [RelayCommand]
    private void Poke() => _owner.Poked(this);

    /// <summary>The last time it was installed, updated or repaired (Dampf's log).</summary>
    public LogEntry? LastSuccess => _owner.LastSuccess(this);

    /// <summary>"Updated today at 16:37, by itself", for the "On this PC" plate; null when the log does not know.</summary>
    public string? LastUpdateText => Main.Installed && LastSuccess is { } last ? Did(last) + (last.ByItself ? ", by itself" : string.Empty) : null;

    /// <summary>"Updated today at 16:37" (or installed, repaired).</summary>
    private static string Did(LogEntry entry)
        => (entry.Kind switch { LogKind.Installed => "Installed ", LogKind.Repaired => "Repaired ", _ => "Updated " }) + When(entry.At.ToLocalTime());

    /// <summary>Something about it was written in the log (or seen): what the list and the game's page say about it.</summary>
    internal void Noted()
    {
        OnPropertyChanged(nameof(Status));
        OnPropertyChanged(nameof(StripText));
        OnPropertyChanged(nameof(Mood));
        OnPropertyChanged(nameof(LastSuccess));
        OnPropertyChanged(nameof(LastUpdateText));
    }

    /// <summary>The step of the update going on now (null: not updating, or before its first report).</summary>
    private UpdateStage? _stage;

    /// <summary>
    /// While updating: the step and how far it is ("Downloading, 46%"), so a percentage that starts again at the next
    /// step says why.
    /// </summary>
    private string Working => _stage switch
    {
        UpdateStage.Scanning => $"Looking at your files, {Main.Progress:0}%",
        UpdateStage.Downloading => $"Downloading, {Main.Progress:0}%",
        UpdateStage.Building => $"Building from your files, {Main.Progress:0}%",
        UpdateStage.Installing => $"Installing, {Main.Progress:0}%",
        _ => Main.IsIndeterminate ? "Updating" : $"Updating, {Main.Progress:0}%",
    };

    /// <summary>A progress report of the update: the trip goes on.</summary>
    internal void Report(UpdateProgress progress)
    {
        bool changed = _stage != progress.Stage;
        _stage = progress.Stage;
        Trip.Report(progress);
        OnTripChanged();
        if (changed)
        {
            OnPropertyChanged(nameof(Status));
            OnPropertyChanged(nameof(StripText));
        }
    }

    private void OnTripChanged()
    {
        OnPropertyChanged(nameof(GroundAt));
        OnPropertyChanged(nameof(TrackAt));
        OnPropertyChanged(nameof(TrainAt));
        OnPropertyChanged(nameof(SignalClear));
    }

    /// <summary>The download gauge's needle (0–1), on a scale that grows with the speed (10, 25, 50, 100, 250… MB/s).</summary>
    public double SpeedNeedle => Main.Speed / Scale(Main.Speed);

    public string SpeedText => Main.Speed > 0 ? $"{Format.Bytes((long)Main.Speed)}/s" : "–";

    public double BuildNeedle => Main.BuildSpeed / Scale(Main.BuildSpeed);

    public string BuildSpeedText => Main.BuildSpeed > 0 ? $"{Format.Bytes((long)Main.BuildSpeed)}/s" : "–";

    private static double Scale(double speed)
    {
        foreach (double mb in (double[])[10, 25, 50, 100, 250, 500, 1000, 2500, 5000])
        {
            if (speed <= mb * 1024 * 1024 * 0.9)
            {
                return mb * 1024 * 1024;
            }
        }

        return 10_000.0 * 1024 * 1024;
    }

    private static string When(DateTimeOffset at)
    {
        var today = DateTimeOffset.Now.Date;
        return at.Date == today ? $"today at {at:HH:mm}"
            : at.Date == today.AddDays(-1) ? $"yesterday at {at:HH:mm}"
            : at.Year == today.Year ? $"{at:d MMMM} at {at:HH:mm}" : $"{at:d MMMM yyyy}";
    }

    /// <summary>Asks the server about this game (quietly when it was asked before).</summary>
    public Task<bool> CheckAsync(bool quiet = false) => Main.CheckAsync(quiet: quiet);

    /// <summary>The big button.</summary>
    [RelayCommand(AllowConcurrentExecutions = true)]
    private async Task PressAsync()
    {
        if (IsWaiting)
        {
            _waiting?.Cancel();
            return;
        }

        switch (Main.State)
        {
            case ScreenState.NotInstalled or ScreenState.UpdateAvailable or ScreenState.NeedsRepair:
                await UpdateAsync(checkAll: false);
                break;
            case ScreenState.Failed or ScreenState.NoBuild:
                await Main.CheckAsync();
                break;
            case ScreenState.Checking:
                break;
            default:
                // Play, stop, wait for a build, take the Windows build: as in the game's own downloader.
                await Main.MainActionCommand.ExecuteAsync(null);
                break;
        }
    }

    /// <summary>
    /// A double-click in the list: starts the game, as Play does. Only that: it does not install a game, and it does not stop
    /// an update (the big button says what it does; a double-click does not).
    /// </summary>
    public Task PlayAsync() => CanPlay ? PressAsync() : Task.CompletedTask;

    /// <summary>Reads every file and repairs what is damaged (in the line like an update).</summary>
    [RelayCommand]
    private Task CheckAllFilesAsync() => UpdateAsync(checkAll: true);

    [RelayCommand]
    private void OpenFolder()
    {
        try
        {
            Directory.CreateDirectory(Main.InstallDirectory);
            Process.Start(new ProcessStartInfo(Main.InstallDirectory) { UseShellExecute = true })?.Dispose();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or Win32Exception or InvalidOperationException)
        {
            Main.Error = "The folder could not be opened: " + e.Message;
        }
    }

    /// <summary>Whether it can be uninstalled: installed, and not updating (or waiting to) nor running.</summary>
    public bool CanUninstall => Main.Installed && !IsBusy && !IsRunning;

    public string UninstallTip => !Main.Installed ? $"{DisplayName} is not installed on this PC."
        : IsBusy ? $"{DisplayName} is updating: stop it first, or wait until it is done."
        : IsRunning ? $"{DisplayName} is running: close it first."
        : $"Deletes {DisplayName} from this PC (its folder, with everything in it). It stays in your list: Install puts it back. Asks first.";

    /// <summary>
    /// Deletes the game's folder from this PC (after asking), with everything in it, saves the game keeps there too. The
    /// game stays in the list (not installed), and the log says so.
    /// </summary>
    [RelayCommand]
    private async Task UninstallAsync()
    {
        if (!CanUninstall)
        {
            return;
        }

        string folder = Main.InstallDirectory;
        if (!IsOwnFolder(folder, _owner.Library))
        {
            Main.Error = $"{folder} is not a game's own folder in {_owner.Library}, so Dampf does not delete it.";
            return;
        }

        long size = await Task.Run(() => SizeOf(folder));
        if (!await _owner.AskAsync(
                $"Uninstall {DisplayName}?",
                $"This deletes {folder} ({Format.Bytes(size)}) from this PC, with everything in it: also save games and settings {DisplayName} keeps in its own folder. It stays in your list, so Install puts it back.",
                "Uninstall",
                "Keep it"))
        {
            return;
        }

        if (!CanUninstall || await _owner.IsRunningAsync(this) || Main.IsStarting)
        {
            Main.Error = $"{DisplayName} is running or updating now, so it is not uninstalled.";
            return;
        }

        Main.Error = null;
        try
        {
            await Task.Run(() => DeleteFolder(folder));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            Main.Error = $"Not everything could be deleted ({e.Message}). Is a file in the folder still open?";
        }

        if (!Directory.Exists(folder))
        {
            _owner.Uninstalled(this, size);
        }

        await Main.CheckAsync();
    }

    /// <summary>Whether <paramref name="folder"/> is a folder directly in the games folder (never that folder itself, nor anything else).</summary>
    internal static bool IsOwnFolder(string folder, string library)
    {
        string full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder));
        string games = Path.TrimEndingDirectorySeparator(Path.GetFullPath(library));
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        return Path.GetFileName(full).Length > 0 && string.Equals(Path.GetDirectoryName(full), games, comparison);
    }

    private static long SizeOf(string folder)
        => Directory.Exists(folder)
            ? new DirectoryInfo(folder).EnumerateFiles("*", new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint, IgnoreInaccessible = true }).Sum(f => f.Length)
            : 0;

    /// <summary>Deletes the folder, read-only files too (links inside it are removed, not followed).</summary>
    private static void DeleteFolder(string folder)
    {
        if (!Directory.Exists(folder))
        {
            return;
        }

        foreach (var file in Directory.EnumerateFiles(folder, "*", new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint }))
        {
            if (File.GetAttributes(file).HasFlag(FileAttributes.ReadOnly))
            {
                File.SetAttributes(file, FileAttributes.Normal);
            }
        }

        Directory.Delete(folder, recursive: true);
    }

    /// <summary>Waits for its turn (one game updates at a time), then updates.</summary>
    /// <param name="automatic">Dampf updates it by itself (the player's setting): quietly, with a single toot at the end.</param>
    public async Task UpdateAsync(bool checkAll, bool automatic = false)
    {
        if (IsBusy || IsRunning || Main.IsStarting)
        {
            return; // a game that runs (or is being started) is not updated: its files are in use
        }

        Automatic = automatic;
        using var waiting = _waiting = new CancellationTokenSource();
        IsWaiting = true;
        bool got = false;
        try
        {
            await _owner.Line.WaitAsync(waiting.Token);
            got = true;
            IsWaiting = false;
            if (await _owner.IsRunningAsync(this) || Main.IsStarting)
            {
                return; // started meanwhile (from a shortcut): it waits until it is closed
            }

            _owner.Started(this);
            await Main.UpdateAsync(checkAll);
        }
        catch (OperationCanceledException) when (waiting.IsCancellationRequested)
        {
            // Taken out of the line.
        }
        finally
        {
            IsWaiting = false;
            _waiting = null;
            if (got)
            {
                _owner.Line.Release();
            }
        }
    }

    private void OnMainChanged(object? sender, PropertyChangedEventArgs e)
    {
        switch (e.PropertyName)
        {
            case nameof(MainViewModel.State):
                var before = _lastState;
                _lastState = Main.State;
                if (Main.State == ScreenState.Working && before != ScreenState.Working)
                {
                    StartedAt = DateTimeOffset.Now;
                    WasInstalled = Main.Installed;
                }

                if ((Main.State == ScreenState.Working) != (before == ScreenState.Working))
                {
                    _stage = null;
                    Trip.Reset(); // a trip per update (the status bar's train keeps its own until it has left)
                    OnTripChanged();
                }

                OnPropertyChanged(nameof(Status));
                OnPropertyChanged(nameof(StripText));
                OnPropertyChanged(nameof(Mood));
                OnPropertyChanged(nameof(ButtonText));
                OnPropertyChanged(nameof(ButtonTip));
                OnPropertyChanged(nameof(CanPress));
                OnPropertyChanged(nameof(IsBusy));
                OnPropertyChanged(nameof(IsWorking));
                OnPropertyChanged(nameof(ShowGauges));
                OnPropertyChanged(nameof(CanCheckAll));
                OnPropertyChanged(nameof(CanUninstall));
                OnPropertyChanged(nameof(UninstallTip));
                _owner.StateChanged(this, before, Main.State);
                break;
            case nameof(MainViewModel.Progress):
                OnPropertyChanged(nameof(Status));
                OnPropertyChanged(nameof(StripText));
                break;
            case nameof(MainViewModel.Error):
            case nameof(MainViewModel.Offline):
                OnPropertyChanged(nameof(Status));
                OnPropertyChanged(nameof(Mood));
                break;
            case nameof(MainViewModel.Installed):
                OnPropertyChanged(nameof(CanPress));
                OnPropertyChanged(nameof(CanUninstall));
                OnPropertyChanged(nameof(UninstallTip));
                OnPropertyChanged(nameof(LastUpdateText));
                break;
            case nameof(MainViewModel.BuildText):
                OnPropertyChanged(nameof(ServerText));
                break;
            case nameof(MainViewModel.ButtonText):
                OnPropertyChanged(nameof(ButtonText));
                OnPropertyChanged(nameof(ButtonTip));
                break;
            case nameof(MainViewModel.Speed):
                OnPropertyChanged(nameof(SpeedNeedle));
                OnPropertyChanged(nameof(SpeedText));
                break;
            case nameof(MainViewModel.BuildSpeed):
                OnPropertyChanged(nameof(BuildNeedle));
                OnPropertyChanged(nameof(BuildSpeedText));
                break;
        }
    }

    Task<string?> IViewServices.PickFolderAsync(string title, string start) => _owner.View?.PickFolderAsync(title, start) ?? Task.FromResult<string?>(null);

    /// <summary>The game's downloader closes itself after starting the game; Dampf toots and steps aside instead.</summary>
    void IViewServices.Close() => _owner.GameStarted(this);
}
