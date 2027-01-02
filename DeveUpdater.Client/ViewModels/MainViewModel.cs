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
    private UpdateStage? _step;
    private RateMeter _rate = new(), _buildRate = new();

    public MainViewModel(ClientContext context, Func<UpdateEngineOptions, UpdateEngine>? newEngine = null)
    {
        _context = context;
        _newEngine = newEngine ?? (o => new UpdateEngine(o));
        InstallDirectory = context.InstallDirectory;
        if (context.SelfUpdateFailed is { } why)
        {
            Notice = $"This downloader could not replace itself with its new version ({why.TrimEnd('.')}). It carries on as it is; if this keeps happening, download the downloader again from the game's download page.";
        }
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
    [NotifyPropertyChangedFor(nameof(ButtonText), nameof(ButtonTip), nameof(IsWorking), nameof(CanChangeFolder), nameof(ShowCheckAll), nameof(HasBuildBar))]
    [NotifyCanExecuteChangedFor(nameof(MainActionCommand), nameof(ChangeFolderCommand), nameof(CheckAllFilesCommand), nameof(SwitchDownloaderCommand), nameof(KeepDownloaderCommand))]
    private ScreenState _state;

    /// <summary>One line on what is going on: "Update available: 412 MB to download".</summary>
    [ObservableProperty]
    private string _status = "Connecting to the server…";

    /// <summary>The server could not be reached at the last check; the installed version can still be played.</summary>
    [ObservableProperty]
    private bool _offline;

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

    /// <summary>
    /// While downloading: how far building the new files from the player's own files is (it runs at the same time), in
    /// percent; the second bar.
    /// </summary>
    [ObservableProperty]
    private double _buildProgress;

    /// <summary>The numbers under the second bar ("From your files: 4.9 GB of 8.8 GB · 403 MB/s"); null when there is no second bar.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasBuildBar))]
    private string? _buildDetail;

    public bool HasBuildBar => BuildDetail != null && IsWorking;

    /// <summary>How fast the current step goes, in bytes per second (the download while downloading); 0 when not known.</summary>
    [ObservableProperty]
    private double _speed;

    /// <summary>How fast the new files are built from the player's own files, in bytes per second, while downloading.</summary>
    [ObservableProperty]
    private double _buildSpeed;

    /// <summary>How the last update went (set just before <see cref="State"/> says it is over), for Dampf's log.</summary>
    public UpdateRun? LastRun { get; private set; }

    /// <summary>Every progress report of an update, as it comes (after the properties above are set from it).</summary>
    public event Action<UpdateProgress>? Reported;

    [ObservableProperty]
    private string? _error;

    /// <summary>Something to know about this downloader itself: why it could not update itself (see <see cref="ClientContext.SelfUpdateFailed"/>).</summary>
    [ObservableProperty]
    private string? _notice;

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

    /// <summary>Switches to it (see <see cref="SelfUpdate.SwitchAsync"/>), reporting the download; true when this process should exit. Tests replace it.</summary>
    public Func<ServerClient, SelfUpdate.NativeDownloader, IProgress<UpdateProgress>, CancellationToken, Task<bool>>? SwitchTo { get; init; }

    private SelfUpdate.NativeDownloader? _native;
    private bool _askedNative;

    /// <summary>Whether a new version of this downloader is being downloaded (its progress is shown only then).</summary>
    private bool _updatingSelf;

    /// <summary>Whether <see cref="SwitchDownloaderCommand"/> is running (the big button then stops it).</summary>
    private bool _switching;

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
    [NotifyCanExecuteChangedFor(nameof(SwitchDownloaderCommand), nameof(KeepDownloaderCommand))]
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
        ScreenState.Working when _switching => "Stops getting the other version of this downloader; this one carries on.",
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
        PrefetchIndex = true,
        Ticket = _context.Ticket?.Invoke(),
    });

    /// <summary>
    /// The engine of the last check, kept for the update that usually follows: its connection to the server is open,
    /// and it is already fetching the build's file list when an update is needed. Taken by <see cref="UpdateAsync"/>.
    /// </summary>
    private (UpdateEngine Engine, string Directory, string Platform)? _checked;

    private void KeepChecked(UpdateEngine engine)
    {
        _checked?.Engine.Dispose();
        _checked = (engine, InstallDirectory, _platform ?? ThisPc);
    }

    /// <summary>The engine of the last check when it is for the same folder and system; otherwise a new one.</summary>
    private UpdateEngine TakeEngine(byte[] key)
    {
        var kept = _checked;
        _checked = null;
        if (kept is { } k && k.Directory == InstallDirectory && k.Platform == (_platform ?? ThisPc))
        {
            return k.Engine;
        }

        kept?.Engine.Dispose();
        return NewEngine(key);
    }

    /// <summary>
    /// When the window opens: update the downloader itself if needed, then compare with the server; wait while a new
    /// build is being uploaded; update right away when an update is available (unless the player is being asked
    /// whether to switch to the downloader made for their processor: that waits for the answer). Never throws: what
    /// goes wrong is shown.
    /// </summary>
    public async Task StartAsync()
    {
        try
        {
            if (!await CheckAsync(selfUpdate: true))
            {
                return;
            }

            if (State == ScreenState.WaitingForBuild)
            {
                await WaitForBuildAsync();
            }
            else if (State == ScreenState.UpdateAvailable && !HasNativeQuestion)
            {
                await UpdateAsync(checkAll: false);
            }
        }
        catch (Exception e)
        {
            Fail(e);
        }
    }

    /// <summary>
    /// While a new build is being uploaded: asks the server again every <see cref="WaitInterval"/> until it is ready,
    /// then downloads it, as the window said it would (whether the window opened this way or the folder was changed
    /// meanwhile).
    /// </summary>
    private async Task WaitForBuildAsync()
    {
        if (State != ScreenState.WaitingForBuild)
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

        if (State is ScreenState.NotInstalled or ScreenState.UpdateAvailable && !HasNativeQuestion)
        {
            await UpdateAsync(checkAll: false);
        }
    }

    private bool CanAnswerNative => HasNativeQuestion && !IsWorking;

    /// <summary>
    /// Replaces this downloader with the one made for this PC's processor, and starts that one. Meanwhile the window is
    /// busy (the big button stops it); when it does not work out, this one carries on where it was.
    /// </summary>
    [RelayCommand(CanExecute = nameof(CanAnswerNative))]
    private async Task SwitchDownloaderAsync()
    {
        if (_native is not { } native)
        {
            return;
        }

        string label = Platforms.Label(native.Rid);
        var (state, status, detail) = (State, Status, Detail);
        _switching = true;
        State = ScreenState.Working;
        Status = $"Getting the {label} version of this downloader…";
        Error = null;
        Detail = null;
        StepText = null;
        IsIndeterminate = true;
        bool stopped = false;
        using var cancel = _cancel = new CancellationTokenSource();
        try
        {
            using var engine = NewEngine(await _context.PublicKeyAsync(cancel.Token));
            _updatingSelf = true;
            var progress = new Progress<UpdateProgress>(p => ShowSelfUpdate(p, $"Getting the {label} version of this downloader…"));
            if (await (SwitchTo ?? ((server, n, p, token) => SelfUpdate.SwitchAsync(_context, server, n, p, token)))(engine.Server, native, progress, cancel.Token))
            {
                Status = $"Starting the {label} version of this downloader…";
                View?.Close();
                return;
            }

            Error = $"The {label} version could not be downloaded; this one carries on.";
        }
        catch (OperationCanceledException) when (cancel.IsCancellationRequested)
        {
            stopped = true; // the player stopped it: the question stays, so they can still choose
        }
        catch (Exception e)
        {
            Error = $"The {label} version could not be downloaded ({Message(e)}); this one carries on.";
        }
        finally
        {
            _updatingSelf = false;
            _switching = false;
            _cancel = null;
        }

        (State, Status, Detail) = (state, status, detail);
        if (stopped)
        {
            return;
        }

        NativeQuestion = null;
        _native = null;
        if (State == ScreenState.UpdateAvailable)
        {
            await UpdateAsync(checkAll: false);
        }
    }

    private bool CanKeep => HasNativeQuestion && !_switching;

    /// <summary>Keeps this downloader and remembers it (no more asking); a pending update starts now.</summary>
    [RelayCommand(CanExecute = nameof(CanKeep))]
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

    /// <summary>Shows the download of a new version of this downloader (<see cref="SelfUpdate"/>) on the bar.</summary>
    private void ShowSelfUpdate(UpdateProgress p, string text)
    {
        if (!_updatingSelf)
        {
            return; // a late report, after it finished
        }

        Status = text;
        IsIndeterminate = p.Total <= 0;
        Progress = p.Fraction * 100;
        Detail = p.Total > 0 ? $"{Format.Bytes(p.Done)} of {Format.Bytes(p.Total)}" : null;
    }

    /// <summary>Asks the server and shows the result; returns false when it failed.</summary>
    /// <param name="quiet">Do not show "Connecting…" first (asking again while waiting).</param>
    public async Task<bool> CheckAsync(bool selfUpdate = false, bool quiet = false)
    {
        Offline = false;
        if (!quiet)
        {
            State = ScreenState.Checking;
            Status = "Connecting to the server…";
            Error = null;
            Detail = null;
            StepText = null;
            IsIndeterminate = true;
        }

        UpdateEngine? engine = null;
        bool keep = false;
        try
        {
            _platform = null; // this PC's build first: once there is one, it replaces another system's
            _offer = null;
            byte[] key = await _context.PublicKeyAsync(CancellationToken.None);
            engine = NewEngine(key);

            // The game's build is asked for at the same time as the downloader's own questions (a newer downloader? one
            // for this PC's processor?), not after them.
            // Not on the window's thread: it first finishes an install that was interrupted half-way, and moving a big
            // game's files into place takes a while (the window stood still).
            var checker = engine;
            var checking = Task.Run(() => checker.CheckAsync());
            _ = checking.ContinueWith(t => t.Exception, CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default); // awaited below, unless this closes first

            // Not after its new version could not take its place: that would only download and restart again.
            selfUpdate &= _context.SelfUpdateFailed == null;
            bool askNative = selfUpdate && !_askedNative && !_context.KeepsThisDownloader;
            var findingNative = askNative ? (FindNative ?? ((server, token) => SelfUpdate.FindNativeAsync(_context, server, token)))(engine.Server, CancellationToken.None) : Task.FromResult<SelfUpdate.NativeDownloader?>(null);
            if (selfUpdate && await UpdateSelfAsync(engine.Server))
            {
                Status = "Starting the new version of this downloader…";
                View?.Close();
                return false;
            }

            if (askNative && await findingNative is { } native)
            {
                _native = native;
                _askedNative = true;
                NativeQuestion = $"This PC has an ARM processor, and there is a {Platforms.Label(native.Rid)} version of this downloader: it checks and installs {DisplayName} faster. You get the same game either way.";
            }

            var check = await checking;

            // No build for this PC: the other one the player chose before, or offer one that runs here with help.
            if (check.Status == InstallStatus.NoBuild && check.App.Systems is { Count: > 0 } systems && Platforms.Alternative(ThisPc, systems) is { } other)
            {
                if (_context.OtherBuild == other.Platform)
                {
                    _platform = other.Platform;
                    engine.Dispose();
                    var another = engine = NewEngine(key);
                    check = await Task.Run(() => another.CheckAsync());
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

            KeepChecked(engine);
            keep = true;
            return true;
        }
        catch (Exception e)
        {
            Fail(e);

            // Only when the server could not be reached: an answer such as "unknown app" or a server error is shown as it is.
            if (IsOffline(e) && await Task.Run(CanPlayOffline))
            {
                Status = "Could not reach the server. You can still play the version you have.";
                Offline = true;
                State = ScreenState.UpToDate;
            }

            return false;
        }
        finally
        {
            if (!keep)
            {
                engine?.Dispose();
            }
        }
    }

    /// <summary>
    /// Updates this downloader itself when the server has a newer one (see <see cref="SelfUpdate.TryUpdateAsync"/>),
    /// showing "Updating the downloader…" and a bar while the new one downloads; true when this process should exit.
    /// </summary>
    private async Task<bool> UpdateSelfAsync(ServerClient server)
    {
        _updatingSelf = true;
        try
        {
            return await SelfUpdate.TryUpdateAsync(_context, server, new Progress<UpdateProgress>(p => ShowSelfUpdate(p, "Updating the downloader…")), CancellationToken.None);
        }
        finally
        {
            _updatingSelf = false;
            if (State == ScreenState.Checking)
            {
                Status = "Connecting to the server…"; // this one carries on (no newer one, or its download stopped)
                IsIndeterminate = true;
                Detail = null;
            }
        }
    }

    /// <summary>
    /// Whether <paramref name="e"/> means the server could not be reached (no network, no answer in time), rather than
    /// that it answered with an error.
    /// </summary>
    private static bool IsOffline(Exception e) => e switch
    {
        HttpRequestException http => http.StatusCode == null,
        OperationCanceledException or TimeoutException or System.Net.Sockets.SocketException => true,
        UpdateException { InnerException: { } inner } => inner is IOException || IsOffline(inner), // ServerClient wraps network problems
        _ => false,
    };

    /// <summary>
    /// Whether the installed game can be played without the server: something is installed, and an install that was
    /// interrupted while its files were moved into place could be finished first (else Play would start a half-installed game).
    /// </summary>
    private bool CanPlayOffline()
    {
        try
        {
            using var engine = NewEngine(_context.PublicKey ?? []);
            engine.FinishInterruptedInstall();
            return engine.State.Fingerprint != null;
        }
        catch (Exception)
        {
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
                await PlayAsync();
                break;
            case ScreenState.NotInstalled or ScreenState.UpdateAvailable or ScreenState.NeedsRepair:
                await UpdateAsync(checkAll: false);
                break;
            case ScreenState.OtherBuildOffered when _offer is { } offer:
                _context.RememberOtherBuild(offer.Platform);
                if (await CheckAsync())
                {
                    if (State is ScreenState.NotInstalled or ScreenState.UpdateAvailable)
                    {
                        await UpdateAsync(checkAll: false);
                    }
                    else
                    {
                        await WaitForBuildAsync();
                    }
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
        if (await CheckAsync())
        {
            await WaitForBuildAsync(); // a new build being uploaded right now: wait for it there too
        }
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
            using var engine = TakeEngine(await _context.PublicKeyAsync(cancel.Token));
            Directory.CreateDirectory(InstallDirectory);
            var progress = new Progress<UpdateProgress>(OnProgress);
            var plan = await Task.Run(() => engine.UpdateAsync(checkAll, progress, cancel.Token), cancel.Token);
            LastRun = new UpdateRun(plan.DownloadBytes, plan.LocalBytes, checkAll, Stopped: false, Problem: null);
            Progress = 100;
            IsIndeterminate = false;
            Speed = BuildSpeed = 0;
            StepText = null;
            Detail = plan.NothingToDo ? "Nothing needed to change." : $"Downloaded {Format.Bytes(plan.DownloadBytes)}; {Format.Bytes(plan.LocalBytes)} came from files you already had.";
            Installed = true; // (until now only a check said so: a game just installed was not "installed" until the next)
            State = ScreenState.UpToDate;
            Status = "Up to date. Ready to play.";
            _context.RememberInstallDirectory(InstallDirectory);
        }
        catch (OperationCanceledException) when (cancel.IsCancellationRequested)
        {
            LastRun = new UpdateRun(0, 0, checkAll, Stopped: true, Problem: "Stopped. What was downloaded so far is kept and used next time.");
            State = ScreenState.Failed;
            Status = "Stopped. What was downloaded so far is kept and used next time.";
            StepText = null;
            Detail = null;
            Speed = BuildSpeed = 0;
        }
        catch (Exception e)
        {
            LastRun = new UpdateRun(0, 0, checkAll, Stopped: false, Problem: Message(e));
            Fail(e); // also what nobody expected (a parallel loop's AggregateException when a disk cannot be read)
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
            _rate = new RateMeter();
            _buildRate = new RateMeter();
        }

        bool both = p.Stage == UpdateStage.Downloading && p.BuildTotal > 0;
        StepText = p.Stage switch
        {
            UpdateStage.Checking => "Step 1 of 4: Asking the server",
            UpdateStage.Scanning => "Step 2 of 4: Looking at the files you have",
            UpdateStage.Downloading when both => "Step 3 of 4: Downloading, and building from the files you have",
            UpdateStage.Downloading => "Step 3 of 4: Downloading",
            UpdateStage.Building => "Step 3 of 4: Building the new files from the ones you have",
            _ => "Step 4 of 4: Installing",
        };
        Status = p.Text;
        IsIndeterminate = p.Total <= 0;
        Progress = p.Fraction * 100;
        string? detail = p.Total <= 0 ? null : p.Stage == UpdateStage.Installing ? $"{p.Done:N0} of {p.Total:N0} files" : _rate.Describe(p.Done, p.Total);
        Detail = both && detail != null ? "Downloading: " + detail : detail;
        BuildProgress = p.BuildFraction * 100;
        BuildDetail = both ? "From your files: " + _buildRate.Describe(p.BuildDone, p.BuildTotal) : null;
        Speed = p.Stage == UpdateStage.Installing ? 0 : _rate.Speed;
        BuildSpeed = both ? _buildRate.Speed : 0;
        Reported?.Invoke(p);
    }

    /// <summary>
    /// "120 MB of 412 MB · 25 MB/s · about 12 s left" for one bar: the speed over the step so far, once it has run half a
    /// second ("done" once it is complete).
    /// </summary>
    private sealed class RateMeter
    {
        private readonly Stopwatch _clock = Stopwatch.StartNew();
        private (TimeSpan Time, long Done)? _from;

        /// <summary>The speed worked out by the last <see cref="Describe"/>, in bytes per second (0 before it is known, and once done).</summary>
        public double Speed { get; private set; }

        public string Describe(long done, long total)
        {
            var now = _clock.Elapsed;
            _from ??= (now, done);
            string text = $"{Format.Bytes(done)} of {Format.Bytes(total)}";
            if (done >= total)
            {
                Speed = 0;
                return text + " · done";
            }

            double seconds = (now - _from.Value.Time).TotalSeconds;
            if (seconds > 0.5 && done > _from.Value.Done)
            {
                double speed = Speed = (done - _from.Value.Done) / seconds;
                text += $" · {Format.Bytes((long)speed)}/s · about {Format.Duration(TimeSpan.FromSeconds((total - done) / speed))} left";
            }

            return text;
        }
    }

    /// <summary>Whether the game is being started: a second press does not start it twice, and Dampf leaves its files alone.</summary>
    internal bool IsStarting { get; private set; }

    private async Task PlayAsync()
    {
        if (IsStarting)
        {
            return;
        }

        IsStarting = true;
        try
        {
            // Not on the window's thread: Windows starts a program only after its virus scanner has looked at it, which
            // takes seconds for a big game that was just downloaded.
            using var engine = NewEngine(_context.PublicKey ?? []);
            var started = await Task.Run(() =>
            {
                engine.FinishInterruptedInstall(); // an install that was interrupted half-way is finished before the game starts
                return engine.Launch();
            });
            if (started is not { } game)
            {
                Error = "Nobody has said yet which program starts this game. Whoever uploads it can: deveupdater upload … --launch <the game's program> (the uploader's page explains it).";
                return;
            }

            // Dampf stays open while the game runs: it collects the game's process when the game ends (on Linux it
            // would otherwise linger as a zombie until Dampf closes).
            _ = game.WaitForExitAsync().ContinueWith(_ => game.Dispose(), TaskScheduler.Default);

            View?.Close();
        }
        catch (UpdateException e)
        {
            Error = e.Message;
        }
        catch (Exception e)
        {
            Error = $"The game could not be started: {Message(e)}";
        }
        finally
        {
            IsStarting = false;
        }
    }

    /// <summary>Shows an error nobody expected (the app's last resort) instead of the downloader closing without a word.</summary>
    public void ShowError(Exception e) => Fail(e);

    private void Fail(Exception e)
    {
        State = ScreenState.Failed;
        Status = "Something went wrong.";
        Error = Message(e);
        StepText = null;
        Detail = null;
        IsIndeterminate = false;
        Speed = BuildSpeed = 0;
    }

    /// <summary>
    /// The words for <paramref name="e"/>. A parallel loop wraps the real problem (a disk that cannot be read) in an
    /// AggregateException, whose own message says nothing useful; a request that timed out only says "canceled".
    /// </summary>
    internal static string Message(Exception e) => e switch
    {
        AggregateException { InnerExceptions.Count: > 0 } all => Message(all.InnerExceptions[0]),
        OperationCanceledException => "The server did not answer in time.",
        _ => e.Message,
    };
}

/// <summary>How an update went: what it downloaded and took from the player's own files, whether it checked every file, or why it did not finish.</summary>
public sealed record UpdateRun(long Downloaded, long FromOwnFiles, bool CheckedAll, bool Stopped, string? Problem);
