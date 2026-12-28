using System.Diagnostics;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using DeveUpdater.Core;
using DeveUpdater.Core.Client;

namespace DeveUpdater.Client.ViewModels;

/// <summary>Where the downloader is.</summary>
public enum ScreenState
{
    /// <summary>Asking the server.</summary>
    Checking,

    /// <summary>Nothing installed in the folder yet: "Install".</summary>
    NotInstalled,

    /// <summary>A newer build is on the server: "Update".</summary>
    UpdateAvailable,

    /// <summary>Installed files were changed or removed: "Repair".</summary>
    NeedsRepair,

    /// <summary>Everything is current: "Play".</summary>
    UpToDate,

    /// <summary>Looking at files, downloading, building or installing.</summary>
    Working,

    /// <summary>The server has no build yet.</summary>
    NoBuild,

    /// <summary>Something went wrong (see <see cref="MainViewModel.Error"/>).</summary>
    Failed,

    /// <summary>A new build is being uploaded to the server: wait for it instead of downloading the old one.</summary>
    WaitingForBuild,

    /// <summary>
    /// The game has no build for this PC's system, but one that runs here with help (the Windows build on Linux, with
    /// Proton or Wine): "Install the Windows build".
    /// </summary>
    OtherBuildOffered,
}

/// <summary>Opens dialogs and closes the app; the window provides it (keeps the view model testable).</summary>
public interface IViewServices
{
    /// <summary>Asks the player for a folder; null when cancelled.</summary>
    Task<string?> PickFolderAsync(string title, string start);

    void Close();
}

/// <summary>
/// The downloader's one window: the game's name and icon, what is going on, one big button (Install / Update / Repair /
/// Play / Cancel / Try again), the install folder, and "Check all files".
/// </summary>
public sealed partial class MainViewModel : ObservableObject
{
    private readonly ClientContext _context;
    private readonly Func<UpdateEngineOptions, UpdateEngine> _newEngine;
    private CancellationTokenSource? _cancel;
    private Stopwatch? _stepClock;
    private UpdateStage? _step;
    private (TimeSpan Time, long Done)? _speedFrom;

    public MainViewModel(ClientContext context, Func<UpdateEngineOptions, UpdateEngine>? newEngine = null)
    {
        _context = context;
        _newEngine = newEngine ?? (o => new UpdateEngine(o));
        InstallDirectory = context.InstallDirectory;
    }

    public IViewServices? View { get; set; }

    /// <summary>This PC's system (see <see cref="Platforms.Current"/>); tests pretend to be another PC.</summary>
    public string ThisPc { get; init; } = Platforms.Current;

    public string DisplayName => _context.DisplayName;

    public string WindowTitle => $"{_context.DisplayName} downloader";

    public string VersionText => $"Downloader {ClientContext.Version} · {_context.Server.Host}";

    /// <summary>Set by the HTTP handler in tests.</summary>
    public HttpMessageHandler? Handler { get; init; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ButtonText), nameof(ButtonTip), nameof(IsWorking), nameof(CanChangeFolder), nameof(ShowCheckAll))]
    [NotifyCanExecuteChangedFor(nameof(MainActionCommand), nameof(ChangeFolderCommand), nameof(CheckAllFilesCommand), nameof(SwitchDownloaderCommand))]
    private ScreenState _state;

    /// <summary>One line on what is going on: "Update available: 412 MB to download".</summary>
    [ObservableProperty]
    private string _status = "Connecting to the server…";

    /// <summary>Details under the bar: "120 MB of 412 MB · 25 MB/s · about 12 s left".</summary>
    [ObservableProperty]
    private string? _detail;

    /// <summary>"Step 2 of 4: Downloading".</summary>
    [ObservableProperty]
    private string? _stepText;

    [ObservableProperty]
    private double _progress;

    [ObservableProperty]
    private bool _isIndeterminate = true;

    [ObservableProperty]
    private string? _error;

    [ObservableProperty]
    private string _installDirectory;

    /// <summary>About the build on the server: "Build of 27 Nov 2026 18:20 · 8.1 GB".</summary>
    [ObservableProperty]
    private string? _buildText;

    /// <summary>Whether a build of the game is installed in the folder (it can be played).</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ButtonText), nameof(ButtonTip))]
    [NotifyCanExecuteChangedFor(nameof(MainActionCommand))]
    private bool _installed;

    /// <summary>How often to ask the server again while waiting for a new build.</summary>
    public TimeSpan WaitInterval { get; init; } = TimeSpan.FromSeconds(5);

    /// <summary>Finds the downloader made for this PC's processor (see <see cref="SelfUpdate.FindNativeAsync"/>); tests replace it.</summary>
    public Func<ServerClient, CancellationToken, Task<SelfUpdate.NativeDownloader?>>? FindNative { get; init; }

    /// <summary>Switches to it (see <see cref="SelfUpdate.SwitchAsync"/>); true when this process should exit. Tests replace it.</summary>
    public Func<ServerClient, SelfUpdate.NativeDownloader, CancellationToken, Task<bool>>? SwitchTo { get; init; }

    private SelfUpdate.NativeDownloader? _native;
    private bool _askedNative;

    /// <summary>The system whose build is installed when the game has none for this PC (see <see cref="ClientSettings.OtherBuild"/>); null: this PC's.</summary>
    private string? _platform;

    /// <summary>The build offered while <see cref="ScreenState.OtherBuildOffered"/>.</summary>
    private (string Platform, string With)? _offer;

    /// <summary>
    /// The question when there is a downloader made for this PC's processor (an x64 one runs on Windows on ARM):
    /// switch to it, or keep this one. Null when there is nothing to ask.
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasNativeQuestion))]
    private string? _nativeQuestion;

    public bool HasNativeQuestion => NativeQuestion != null;

    public bool IsWorking => State is ScreenState.Working or ScreenState.Checking or ScreenState.WaitingForBuild;

    public bool CanChangeFolder => !IsWorking;

    public bool ShowCheckAll => State is ScreenState.UpToDate or ScreenState.NeedsRepair or ScreenState.UpdateAvailable or ScreenState.Failed;

    public string ButtonText => State switch
    {
        ScreenState.NotInstalled => "Install",
        ScreenState.UpdateAvailable => "Update",
        ScreenState.NeedsRepair => "Repair",
        ScreenState.UpToDate => "Play",
        ScreenState.Working => "Cancel",
        ScreenState.Checking => "Checking…",
        ScreenState.WaitingForBuild => Installed ? "Play" : "Waiting…",
        ScreenState.OtherBuildOffered => $"Install the {Platforms.OsLabel(_offer?.Platform)} build",
        _ => "Try again",
    };

    public string ButtonTip => State switch
    {
        ScreenState.NotInstalled => $"Downloads {DisplayName} into the folder below.",
        ScreenState.UpdateAvailable => "Downloads only what changed since your version, then you can play.",
        ScreenState.NeedsRepair => "Some installed files were changed or removed; this puts them back (downloading only what is needed).",
        ScreenState.UpToDate => $"Starts {DisplayName} and closes this window.",
        ScreenState.Working => "Stops now. What was downloaded so far is kept and used next time.",
        ScreenState.Checking => "Asking the server for the newest build.",
        ScreenState.WaitingForBuild => Installed ? $"Starts the version of {DisplayName} you have now. The new build is downloaded when it is ready (next time you open this, or right away if you leave this window open)." : "The new build is being uploaded to the server; the download starts by itself when it is ready.",
        ScreenState.OtherBuildOffered => $"Installs the {Platforms.Label(_offer?.Platform)} build of {DisplayName}; start it with {_offer?.With}. As soon as there is a {Platforms.Label(ThisPc)} build, this downloader switches to that one by itself.",
        _ => "Asks the server again.",
    };

    private UpdateEngine NewEngine(byte[] key) => _newEngine(new UpdateEngineOptions
    {
        Server = _context.Server,
        App = _context.App,
        PublicKey = key,
        InstallDirectory = InstallDirectory,
        ClientVersion = ClientContext.Version,
        Handler = Handler,
        Platform = _platform ?? ThisPc,
    });

    /// <summary>
    /// When the window opens: update the downloader itself if needed, then compare with the server; wait while a new
    /// build is being uploaded; update right away when an update is available (unless the player is being asked
    /// whether to switch to the downloader made for their processor: that waits for the answer).
    /// </summary>
    public async Task StartAsync()
    {
        if (!await CheckAsync(selfUpdate: true))
        {
            return;
        }

        while (State == ScreenState.WaitingForBuild)
        {
            await Task.Delay(WaitInterval);
            if (!await CheckAsync(quiet: true))
            {
                return;
            }
        }

        if (State == ScreenState.UpdateAvailable && !HasNativeQuestion)
        {
            await UpdateAsync(checkAll: false);
        }
    }

    private bool CanSwitch => HasNativeQuestion && !IsWorking;

    /// <summary>Replaces this downloader with the one made for this PC's processor, and starts that one.</summary>
    [RelayCommand(CanExecute = nameof(CanSwitch))]
    private async Task SwitchDownloaderAsync()
    {
        if (_native is not { } native)
        {
            return;
        }

        string label = Platforms.Label(native.Rid);
        Status = $"Getting the {label} version of this downloader…";
        Error = null;
        try
        {
            using var engine = NewEngine(await _context.PublicKeyAsync(CancellationToken.None));
            if (await (SwitchTo ?? SelfUpdate.SwitchAsync)(engine.Server, native, CancellationToken.None))
            {
                Status = $"Starting the {label} version of this downloader…";
                View?.Close();
                return;
            }

            Error = $"The {label} version could not be downloaded; this one carries on.";
        }
        catch (Exception e) when (e is UpdateException or HttpRequestException or IOException or UnauthorizedAccessException)
        {
            Error = $"The {label} version could not be downloaded ({e.Message}); this one carries on.";
        }

        NativeQuestion = null;
        _native = null;
        if (State == ScreenState.UpdateAvailable)
        {
            await UpdateAsync(checkAll: false);
        }
    }

    /// <summary>Keeps this downloader and remembers it (no more asking); a pending update starts now.</summary>
    [RelayCommand]
    private async Task KeepDownloaderAsync()
    {
        _context.RememberKeepThisDownloader();
        NativeQuestion = null;
        _native = null;
        if (State == ScreenState.UpdateAvailable)
        {
            await UpdateAsync(checkAll: false);
        }
    }

    /// <summary>Asks the server and shows the result; returns false when it failed.</summary>
    /// <param name="quiet">Do not show "Connecting…" first (asking again while waiting).</param>
    public async Task<bool> CheckAsync(bool selfUpdate = false, bool quiet = false)
    {
        if (!quiet)
        {
            State = ScreenState.Checking;
            Status = "Connecting to the server…";
            Error = null;
            Detail = null;
            StepText = null;
            IsIndeterminate = true;
        }
        try
        {
            _platform = null; // this PC's build first: once there is one, it replaces another system's
            _offer = null;
            byte[] key = await _context.PublicKeyAsync(CancellationToken.None);
            using var engine = NewEngine(key);
            if (selfUpdate && await SelfUpdate.TryUpdateAsync(_context, engine.Server, CancellationToken.None))
            {
                Status = "Starting the new version of this downloader…";
                View?.Close();
                return false;
            }

            if (selfUpdate && !_askedNative && !_context.KeepsThisDownloader
                && await (FindNative ?? ((server, token) => SelfUpdate.FindNativeAsync(_context, server, token)))(engine.Server, CancellationToken.None) is { } native)
            {
                _native = native;
                _askedNative = true;
                NativeQuestion = $"This PC has an ARM processor, and there is a {Platforms.Label(native.Rid)} version of this downloader: it checks and installs {DisplayName} faster. You get the same game either way.";
                SwitchDownloaderCommand.NotifyCanExecuteChanged();
            }

            var check = await engine.CheckAsync();

            // No build for this PC: the other one the player chose before, or offer one that runs here with help.
            if (check.Status == InstallStatus.NoBuild && check.App.Systems is { Count: > 0 } systems && Platforms.Alternative(ThisPc, systems) is { } other)
            {
                if (_context.OtherBuild == other.Platform)
                {
                    _platform = other.Platform;
                    using var otherEngine = NewEngine(key);
                    check = await otherEngine.CheckAsync();
                }
                else
                {
                    _offer = other;
                    Installed = check.InstalledFingerprint != null;
                    BuildText = null;
                    Detail = null;
                    State = ScreenState.OtherBuildOffered;
                    Status = $"There is no {Platforms.Label(ThisPc)} build of {DisplayName} yet. There is a {Platforms.Label(other.Platform)} build, which can run on this PC with {other.With}.";
                    OnPropertyChanged(nameof(ButtonText));
                    OnPropertyChanged(nameof(ButtonTip));
                    return true;
                }
            }

            BuildText = check.App.Fingerprint == null ? null
                : (_platform != null ? $"{Platforms.Label(_platform)} build (start it with {Platforms.Alternative(ThisPc, [_platform])?.With}) · " : string.Empty)
                  + (check.App.PublishedAt is { } published ? $"Build of {published.ToLocalTime():d MMM yyyy HH:mm} · " : "Current build · ") + $"{Format.Bytes(check.App.TotalSize)} · {check.App.FileCount:N0} files";
            (State, Status) = check.Status switch
            {
                InstallStatus.NotInstalled => (ScreenState.NotInstalled, $"Not installed yet. The game is {Format.Bytes(check.App.TotalSize)}; files you already have in the folder are used."),
                InstallStatus.UpdateAvailable => (ScreenState.UpdateAvailable, "A new build is available."),
                InstallStatus.NeedsRepair => (ScreenState.NeedsRepair, "Some files of the game were changed or removed since it was installed."),
                InstallStatus.UpToDate => (ScreenState.UpToDate, "Up to date. Ready to play."),
                _ => (ScreenState.NoBuild, check.App.Activity ?? "The server has no build of this game yet."),
            };
            Installed = check.InstalledFingerprint != null;
            Detail = null;
            if (check.App.NewBuildComing)
            {
                State = ScreenState.WaitingForBuild;
                Status = "A new build is being uploaded to the server" + (check.App.NewBuildProgress is { } p ? $" ({p * 100:0}% there)" : string.Empty)
                    + ". It is downloaded as soon as it is ready" + (Installed ? "; you can play the version you have meanwhile." : ".");
                IsIndeterminate = check.App.NewBuildProgress == null;
                Progress = (check.App.NewBuildProgress ?? 0) * 100;
            }
            else if (check.App.Activity is { } activity && check.Status != InstallStatus.NoBuild)
            {
                Detail = "On the server: " + activity;
            }

            return true;
        }
        catch (Exception e) when (e is UpdateException or HttpRequestException or IOException or UnauthorizedAccessException or FormatException or TaskCanceledException)
        {
            Fail(e);
            if (File.Exists(Path.Combine(InstallDirectory, ".deveupdater", "installed.json")))
            {
                Status = "Could not reach the server. You can still play the version you have.";
                State = ScreenState.UpToDate;
            }

            return false;
        }
    }

    private bool CanRunMainAction => State != ScreenState.Checking && !(State == ScreenState.WaitingForBuild && !Installed);

    /// <summary>The big button. It stays clickable while it runs, because then it is the Cancel button.</summary>
    [RelayCommand(CanExecute = nameof(CanRunMainAction), AllowConcurrentExecutions = true)]
    private async Task MainActionAsync()
    {
        switch (State)
        {
            case ScreenState.Working:
                _cancel?.Cancel();
                break;
            case ScreenState.UpToDate or ScreenState.WaitingForBuild:
                Play();
                break;
            case ScreenState.NotInstalled or ScreenState.UpdateAvailable or ScreenState.NeedsRepair:
                await UpdateAsync(checkAll: false);
                break;
            case ScreenState.OtherBuildOffered when _offer is { } offer:
                _context.RememberOtherBuild(offer.Platform);
                if (await CheckAsync() && State is ScreenState.NotInstalled or ScreenState.UpdateAvailable)
                {
                    await UpdateAsync(checkAll: false);
                }

                break;
            default:
                await StartAsync();
                break;
        }
    }

    private bool CanCheckAll => ShowCheckAll;

    /// <summary>Reads every installed file instead of trusting the ones whose size and time did not change.</summary>
    [RelayCommand(CanExecute = nameof(CanCheckAll))]
    private Task CheckAllFilesAsync() => UpdateAsync(checkAll: true);

    [RelayCommand(CanExecute = nameof(CanChangeFolder))]
    private async Task ChangeFolderAsync()
    {
        if (View == null || await View.PickFolderAsync($"Where should {DisplayName} be installed?", InstallDirectory) is not { } folder)
        {
            return;
        }

        InstallDirectory = folder;
        _context.RememberInstallDirectory(folder);
        await CheckAsync();
    }

    /// <summary>Plans, downloads, builds and installs; starts over by itself when the server gets a newer build meanwhile.</summary>
    public async Task UpdateAsync(bool checkAll)
    {
        State = ScreenState.Working;
        Error = null;
        Status = checkAll ? "Checking every file of the game…" : "Preparing the update…";
        using var cancel = _cancel = new CancellationTokenSource();
        try
        {
            using var engine = NewEngine(await _context.PublicKeyAsync(cancel.Token));
            Directory.CreateDirectory(InstallDirectory);
            var progress = new Progress<UpdateProgress>(OnProgress);
            var plan = await engine.UpdateAsync(checkAll, progress, cancel.Token);
            Progress = 100;
            IsIndeterminate = false;
            StepText = null;
            Detail = plan.NothingToDo ? "Nothing needed to change." : $"Downloaded {Format.Bytes(plan.DownloadBytes)}; {Format.Bytes(plan.LocalBytes)} came from files you already had.";
            State = ScreenState.UpToDate;
            Status = "Up to date. Ready to play.";
            _context.RememberInstallDirectory(InstallDirectory);
        }
        catch (OperationCanceledException)
        {
            State = ScreenState.Failed;
            Status = "Stopped. What was downloaded so far is kept and used next time.";
            StepText = null;
            Detail = null;
        }
        catch (Exception e) when (e is UpdateException or IOException or UnauthorizedAccessException or HttpRequestException or FormatException)
        {
            Fail(e);
        }
        finally
        {
            _cancel = null;
        }
    }

    private void OnProgress(UpdateProgress p)
    {
        if (State != ScreenState.Working)
        {
            return; // a late report after cancelling
        }

        if (p.Stage != _step)
        {
            _step = p.Stage;
            _stepClock = Stopwatch.StartNew();
            _speedFrom = null;
        }

        StepText = p.Stage switch
        {
            UpdateStage.Checking => "Step 1 of 5: Asking the server",
            UpdateStage.Scanning => "Step 2 of 5: Looking at the files you have",
            UpdateStage.Downloading => "Step 3 of 5: Downloading",
            UpdateStage.Building => "Step 4 of 5: Building the new files",
            _ => "Step 5 of 5: Installing",
        };
        Status = p.Text;
        IsIndeterminate = p.Total <= 0;
        Progress = p.Fraction * 100;
        Detail = p.Total <= 0 ? null : p.Stage == UpdateStage.Installing ? $"{p.Done:N0} of {p.Total:N0} files" : Rate(p);
    }

    /// <summary>"120 MB of 412 MB · 25 MB/s · about 12 s left" (speed over the step so far, once it has run half a second).</summary>
    private string Rate(UpdateProgress p)
    {
        var now = _stepClock!.Elapsed;
        _speedFrom ??= (now, p.Done);
        string text = $"{Format.Bytes(p.Done)} of {Format.Bytes(p.Total)}";
        double seconds = (now - _speedFrom.Value.Time).TotalSeconds;
        if (seconds > 0.5 && p.Done > _speedFrom.Value.Done)
        {
            double speed = (p.Done - _speedFrom.Value.Done) / seconds;
            text += $" · {Format.Bytes((long)speed)}/s";
            if (p.Total > p.Done)
            {
                text += $" · about {Format.Duration(TimeSpan.FromSeconds((p.Total - p.Done) / speed))} left";
            }
        }

        return text;
    }

    private void Play()
    {
        try
        {
            using var engine = NewEngine(_context.PublicKey ?? []);
            if (engine.Launch() == null)
            {
                Error = "The server does not say which program starts the game. Ask the server owner to set \"launch\" in the app's settings.json.";
                return;
            }

            View?.Close();
        }
        catch (UpdateException e)
        {
            Error = e.Message;
        }
        catch (Exception e) when (e is System.ComponentModel.Win32Exception or IOException or InvalidDataException)
        {
            Error = $"The game could not be started: {e.Message}";
        }
    }

    private void Fail(Exception e)
    {
        State = ScreenState.Failed;
        Status = "Something went wrong.";
        Error = e.Message;
        StepText = null;
        Detail = null;
        IsIndeterminate = false;
    }
}
