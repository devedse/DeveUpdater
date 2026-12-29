using System.Collections.ObjectModel;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using DeveUpdater.Client.Dampf.Sound;
using DeveUpdater.Client.ViewModels;
using DeveUpdater.Core;
using DeveUpdater.Core.Client;

namespace DeveUpdater.Client.Dampf;

/// <summary>Which page Dampf shows.</summary>
public enum DampfPage
{
    /// <summary>The station: the password, once.</summary>
    SignIn,

    Library,

    Settings,
}

/// <summary>What the window does for Dampf (keeps the view model testable).</summary>
public interface IDampfView
{
    Task<string?> PickFolderAsync(string title, string start);

    /// <summary>A game was started: get out of the way (to the tray, or minimised).</summary>
    void StepAside();

    /// <summary>Close Dampf for good (a new version of it is starting).</summary>
    void Quit();

    /// <summary>The settings for the tray changed.</summary>
    void TrayChanged(bool on);
}

/// <summary>
/// Dampf: every game on the server in one window. Sign in once with the server's Dampf password (the ticket is kept),
/// then the list of games: each installs into its own folder in the library (by default a folder next to Dampf), and
/// updates and starts like with its own downloader. One game updates at a time. Dampf itself updates when it starts
/// (or says that it can).
/// </summary>
public sealed partial class DampfViewModel : ObservableObject
{
    private readonly ClientContext _context;
    private readonly string _settingsPath;
    private readonly HttpMessageHandler? _handler;
    private readonly Func<ClientContext, MainViewModel> _newMain;
    private DampfSettings _settings;
    private bool _loading;
    private DispatcherTimer? _refresh;
    private SelfUpdate.Update? _update;

    /// <param name="settingsPath">Where Dampf's settings are (tests use their own).</param>
    /// <param name="newMain">Makes a game's downloader logic (tests give it their server).</param>
    public DampfViewModel(ClientContext context, string? settingsPath = null, HttpMessageHandler? handler = null, Func<ClientContext, MainViewModel>? newMain = null)
    {
        _context = context;
        _settingsPath = settingsPath ?? DampfSettings.DefaultPath;
        _handler = handler;
        _newMain = newMain ?? (c => new MainViewModel(c) { Handler = handler });
        _settings = DampfSettings.Load(_settingsPath);
        if (_settings.Server != context.Server.AbsoluteUri)
        {
            _settings = _settings with { Ticket = null, Games = null, Selected = null };
        }

        _page = _settings.Ticket == null ? DampfPage.SignIn : DampfPage.Library;
        ApplySound();
        Games.CollectionChanged += (_, _) =>
        {
            OnPropertyChanged(nameof(NoGames));
            OnPropertyChanged(nameof(IdleText));
        };
    }

    public IDampfView? View { get; set; }

    /// <summary>This PC's system; tests pretend to be another PC.</summary>
    public string ThisPc { get; init; } = Platforms.Current;

    /// <summary>How long to wait between looking for new builds while Dampf is open.</summary>
    public TimeSpan RefreshInterval { get; init; } = TimeSpan.FromMinutes(15);

    /// <summary>Only one game updates at a time: the others wait in line for this.</summary>
    internal SemaphoreSlim Line { get; } = new(1, 1);

    public ObservableCollection<GameViewModel> Games { get; } = [];

    /// <summary>Whether the library is shown without any games ("No games yet").</summary>
    public bool NoGames => IsLibrary && Games.Count == 0 && !_loading;

    public string ServerText => _context.Server.Host;

    public string VersionText => $"Dampf {ClientContext.Version}";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsSignIn), nameof(IsLibrary), nameof(IsSettings), nameof(NoGames))]
    private DampfPage _page;

    public bool IsSignIn => Page == DampfPage.SignIn;

    public bool IsLibrary => Page == DampfPage.Library;

    public bool IsSettings => Page == DampfPage.Settings;

    [ObservableProperty]
    private GameViewModel? _selected;

    /// <summary>The game updating right now (the train on the status bar pulls it).</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasBusy), nameof(LineText))]
    private GameViewModel? _busy;

    public bool HasBusy => Busy != null;

    /// <summary>"Next: Hold the Gap" (or how many wait).</summary>
    public string? LineText
    {
        get
        {
            var waiting = Games.Where(g => g.IsWaiting).ToList();
            return waiting.Count switch
            {
                0 => null,
                1 => "Next: " + waiting[0].DisplayName,
                _ => $"Next: {waiting[0].DisplayName} and {waiting.Count - 1} more",
            };
        }
    }

    /// <summary>A line on the status bar when nothing is updating.</summary>
    public string IdleText
    {
        get
        {
            int updates = Games.Count(g => g.Main.State is ScreenState.UpdateAvailable or ScreenState.NeedsRepair);
            return Games.Count == 0 ? string.Empty
                : updates > 0 ? (updates == 1 ? "1 game has an update waiting" : $"{updates} games have an update waiting")
                : Games.Any(g => g.Main.State == ScreenState.UpToDate) ? "All aboard: your games are up to date"
                : "Pick a game and press Install";
        }
    }

    /// <summary>Why the list could not be had from the server (then it shows the games from last time).</summary>
    [ObservableProperty]
    private string? _listProblem;

    // ---- Signing in ----

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(SignInCommand))]
    private string _password = string.Empty;

    [ObservableProperty]
    private string? _signInProblem;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(SignInCommand))]
    private bool _signingIn;

    /// <summary>The password was right: the train leaves (the view shows the library when it is gone).</summary>
    public event Action? SignedIn;

    /// <summary>The password was wrong: the booth shakes.</summary>
    public event Action? Refused;

    /// <summary>A game finished updating (time for a bell and a lot of steam).</summary>
    public event Action<GameViewModel>? Arrived;

    private bool CanSignIn => !SigningIn && Password.Length > 0;

    [RelayCommand(CanExecute = nameof(CanSignIn))]
    private async Task SignInAsync()
    {
        SigningIn = true;
        SignInProblem = null;
        try
        {
            using var server = NewServer();
            string ticket = await server.SignInAsync(Password, CancellationToken.None);
            Password = string.Empty;
            Save(_settings with { Server = _context.Server.AbsoluteUri, Ticket = ticket });
            SoundBoard.Play(Sfx.TootToot);
            SignedIn?.Invoke();
            _ = LoadGamesAsync();
        }
        catch (WrongPasswordException)
        {
            SignInProblem = "That is not the password. Have another look at your ticket.";
            SoundBoard.Play(Sfx.Wrong);
            Refused?.Invoke();
        }
        catch (Exception e)
        {
            SignInProblem = MainViewModel.Message(e);
            SoundBoard.Play(Sfx.Wrong, 0.6);
            Refused?.Invoke();
        }
        finally
        {
            SigningIn = false;
        }
    }

    /// <summary>The train has left the station: show the games.</summary>
    public void ShowLibrary()
    {
        Page = DampfPage.Library;
        SoundBoard.Play(Sfx.Whoosh, 0.6);
    }

    [RelayCommand]
    private void SignOut()
    {
        foreach (var game in Games.Where(g => g.IsBusy))
        {
            game.PressCommand.Execute(null); // stops it
        }

        Save(_settings with { Ticket = null });
        Games.Clear();
        Selected = null;
        Page = DampfPage.SignIn;
    }

    [RelayCommand]
    private void ShowPage(DampfPage page)
    {
        if (page != Page && !IsSignIn)
        {
            Page = page;
            SoundBoard.Play(Sfx.Whoosh, 0.5);
        }
    }

    // ---- Starting and the list of games ----

    /// <summary>
    /// When the window opens: Dampf's own update (installed right away when the player wants that, else offered),
    /// and the games when signed in.
    /// </summary>
    public async Task StartAsync()
    {
        var updating = CheckForDampfUpdateAsync();
        if (!IsSignIn)
        {
            await LoadGamesAsync();
        }

        await updating;
        _refresh ??= new DispatcherTimer(RefreshInterval, DispatcherPriority.Background, async (_, _) => await RefreshAsync());
        _refresh.Start();
    }

    /// <summary>Asks the server for the games again, and every game that is not busy for its build.</summary>
    public async Task RefreshAsync()
    {
        if (!IsSignIn && !_loading)
        {
            await LoadGamesAsync(quiet: true);
        }
    }

    /// <summary>Gets the list of games from the server (or the one from last time) and checks every game.</summary>
    public async Task LoadGamesAsync(bool quiet = false)
    {
        if (_loading || _settings.Ticket is not { } ticket)
        {
            return;
        }

        _loading = true;
        try
        {
            IReadOnlyList<AppInfo>? list = null;
            try
            {
                using var server = NewServer();
                list = await server.GetGamesAsync(ticket, ThisPc, CancellationToken.None);
                ListProblem = null;
            }
            catch (WrongPasswordException e)
            {
                Save(_settings with { Ticket = null });
                Games.Clear();
                SignInProblem = e.Message + " Ask for the new one.";
                Page = DampfPage.SignIn;
                return;
            }
            catch (Exception e)
            {
                ListProblem = "The server could not be reached, so these are the games from last time. " + MainViewModel.Message(e);
            }

            var known = list?.Select(a => new KnownGame { Name = a.Name, DisplayName = a.DisplayName }).ToList() ?? _settings.Games?.ToList() ?? [];
            if (list != null)
            {
                Save(_settings with { Games = known });
            }

            Merge(known, list);
            Selected ??= Games.FirstOrDefault(g => g.Name == _settings.Selected) ?? Games.FirstOrDefault();

            // Ask about every game, a few at a time (not while it is updating).
            using var few = new SemaphoreSlim(4);
            await Task.WhenAll(Games.Where(g => !g.IsBusy).ToList().Select(async g =>
            {
                await few.WaitAsync();
                try
                {
                    await g.CheckAsync(quiet: quiet && g.Main.State != ScreenState.Failed);
                }
                finally
                {
                    few.Release();
                }
            }));

            OnPropertyChanged(nameof(IdleText));
            if (_settings.UpdateGames)
            {
                foreach (var game in Games.Where(g => g.Main.State == ScreenState.UpdateAvailable && g.Main.Installed && !g.IsBusy).ToList())
                {
                    _ = game.UpdateAsync(checkAll: false);
                }
            }
        }
        finally
        {
            _loading = false;
            OnPropertyChanged(nameof(NoGames));
        }
    }

    /// <summary>Adds the games that are new, updates the ones Dampf has, and removes the ones that are gone (unless busy).</summary>
    private void Merge(IReadOnlyList<KnownGame> known, IReadOnlyList<AppInfo>? infos)
    {
        foreach (var gone in Games.Where(g => known.All(k => k.Name != g.Name) && !g.IsBusy).ToList())
        {
            Games.Remove(gone);
        }

        for (int i = 0; i < known.Count; i++)
        {
            var info = infos?.FirstOrDefault(a => a.Name == known[i].Name);
            var game = Games.FirstOrDefault(g => g.Name == known[i].Name);
            if (game == null)
            {
                game = new GameViewModel(this, GameContext(known[i]), info, _newMain);
                Games.Insert(Math.Min(i, Games.Count), game);
                _ = LoadArtAsync(game);
            }
            else if (info != null)
            {
                game.Info = info;
            }
        }
    }

    private ClientContext GameContext(KnownGame game) => new()
    {
        App = game.Name,
        DisplayName = game.DisplayName,
        Server = _context.Server,
        PublicKey = _context.PublicKey,
        Library = Library,
        ProgramDirectory = null,
        Arguments = [],
        SettingsPath = GameSettingsPath(game.Name),
    };

    /// <summary>Where a game's settings are: Dampf's own folder in tests, else where its downloader keeps them (so both find the same install).</summary>
    private string GameSettingsPath(string game)
        => _settingsPath == DampfSettings.DefaultPath
            ? new ClientContext { App = game, DisplayName = game, Server = _context.Server }.SettingsPath
            : Path.Combine(Path.GetDirectoryName(_settingsPath)!, "games", game, "settings.json");

    private async Task LoadArtAsync(GameViewModel game)
    {
        var icon = await GameArt.LoadIconAsync(_context.Server, game.Name, Path.Combine(Path.GetDirectoryName(_settingsPath)!, "icons"), _handler, CancellationToken.None);
        if (icon != null)
        {
            game.Icon = icon;
            game.Haze = GameArt.Haze(icon);
        }
    }

    partial void OnSelectedChanged(GameViewModel? value)
    {
        if (value != null && value.Name != _settings.Selected)
        {
            Save(_settings with { Selected = value.Name });
        }
    }

    // ---- The queue and what happens to games ----

    /// <summary>A game's update starts (it got its turn).</summary>
    internal void Started(GameViewModel game)
    {
        Busy = game;
        OnPropertyChanged(nameof(LineText));
        SoundBoard.Play(Sfx.Toot, 0.55);
    }

    internal void StateChanged(GameViewModel game, ScreenState before, ScreenState now)
    {
        if (before == ScreenState.Working && now != ScreenState.Working && Busy == game)
        {
            Busy = Games.FirstOrDefault(g => g.IsWorking);
            if (now == ScreenState.UpToDate)
            {
                SoundBoard.Play(Sfx.Ding);
                Arrived?.Invoke(game);
            }
        }
        else if (now == ScreenState.Working && Busy == null)
        {
            Busy = game; // updating without the line (taking the Windows build, waiting for a new one)
        }

        OnPropertyChanged(nameof(LineText));
        OnPropertyChanged(nameof(IdleText));
    }

    internal void GameStarted(GameViewModel game)
    {
        SoundBoard.Play(Sfx.Toot);
        Launched?.Invoke(game);

        // A moment for the toot and the steam, then out of the way.
        DispatcherTimer.RunOnce(() => View?.StepAside(), TimeSpan.FromSeconds(0.8));
    }

    /// <summary>A game was started (time for a bounce and steam before Dampf steps aside).</summary>
    public event Action<GameViewModel>? Launched;

    // ---- Dampf's own update ----

    /// <summary>"Dampf 1.0.23 is here" when there is a newer Dampf (and it is not updating itself).</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasDampfUpdate))]
    private string? _dampfUpdateText;

    public bool HasDampfUpdate => DampfUpdateText != null;

    [ObservableProperty]
    private bool _updatingDampf;

    [ObservableProperty]
    private double _dampfUpdateProgress;

    private async Task CheckForDampfUpdateAsync()
    {
        if (!_context.Branded || _context.SelfUpdateFailed != null)
        {
            return;
        }

        try
        {
            using var server = NewServer();
            _update = await SelfUpdate.FindUpdateAsync(_context, server, CancellationToken.None);
        }
        catch (Exception e) when (e is UpdateException or HttpRequestException or OperationCanceledException or IOException)
        {
            _update = null;
        }

        if (_update == null)
        {
            return;
        }

        if (_settings.UpdateDampf)
        {
            await UpdateDampfAsync();
        }
        else
        {
            DampfUpdateText = _update.Info.Version == ClientContext.Version ? "A new Dampf is here" : $"Dampf {_update.Info.Version} is here";
        }
    }

    [RelayCommand]
    private async Task UpdateDampfAsync()
    {
        if (_update is not { } update || UpdatingDampf || Games.Any(g => g.IsWorking))
        {
            return;
        }

        UpdatingDampf = true;
        try
        {
            using var server = NewServer();
            var progress = new Progress<UpdateProgress>(p => DampfUpdateProgress = p.Fraction * 100);
            if (await SelfUpdate.InstallUpdateAsync(_context, server, update, progress, CancellationToken.None))
            {
                SoundBoard.Play(Sfx.Toot);
                View?.Quit();
                return;
            }

            DampfUpdateText = $"Dampf {update.Info.Version} could not be downloaded. Try again later";
        }
        finally
        {
            UpdatingDampf = false;
        }
    }

    // ---- Settings ----

    public bool Tray
    {
        get => _settings.Tray;
        set
        {
            if (value != _settings.Tray)
            {
                Save(_settings with { Tray = value });
                OnPropertyChanged();
                View?.TrayChanged(value);
            }
        }
    }

    public string StartWithSystemLabel => StartWithSystem.Label;

    public bool CanStartWithSystem => StartWithSystem.Supported;

    public bool StartsWithSystem
    {
        get => _settings.StartWithSystem;
        set
        {
            if (value == _settings.StartWithSystem)
            {
                return;
            }

            if (StartWithSystem.Set(value, SelfUpdate.Program) is { } problem)
            {
                SettingsProblem = "That did not work: " + problem;
                OnPropertyChanged();
                return;
            }

            SettingsProblem = null;
            Save(_settings with { StartWithSystem = value });
            OnPropertyChanged();
        }
    }

    public bool UpdateGames
    {
        get => _settings.UpdateGames;
        set
        {
            if (value != _settings.UpdateGames)
            {
                Save(_settings with { UpdateGames = value });
                OnPropertyChanged();
                if (value)
                {
                    _ = RefreshAsync();
                }
            }
        }
    }

    public bool UpdateDampf
    {
        get => _settings.UpdateDampf;
        set
        {
            if (value != _settings.UpdateDampf)
            {
                Save(_settings with { UpdateDampf = value });
                OnPropertyChanged();
            }
        }
    }

    public bool Sound
    {
        get => _settings.Sound;
        set
        {
            if (value != _settings.Sound)
            {
                Save(_settings with { Sound = value });
                ApplySound();
                OnPropertyChanged();
                if (value)
                {
                    SoundBoard.Play(Sfx.Toot, 0.6);
                }
            }
        }
    }

    /// <summary>0 to 100.</summary>
    public double Volume
    {
        get => _settings.Volume * 100;
        set
        {
            double v = Math.Clamp(value / 100, 0, 1);
            if (Math.Abs(v - _settings.Volume) > 0.001)
            {
                Save(_settings with { Volume = v });
                ApplySound();
                OnPropertyChanged();
            }
        }
    }

    public bool Smoke
    {
        get => _settings.Smoke;
        set
        {
            if (value != _settings.Smoke)
            {
                Save(_settings with { Smoke = value });
                OnPropertyChanged();
            }
        }
    }

    /// <summary>Why a setting could not be changed.</summary>
    [ObservableProperty]
    private string? _settingsProblem;

    /// <summary>
    /// The default library: a "Games" folder next to Dampf ("Dampf Games" when Dampf is in Downloads, on the Desktop,
    /// in Documents or in the home folder itself, so games do not end up between other files). A development build
    /// uses %LOCALAPPDATA%\Dampf\Games.
    /// </summary>
    public static string DefaultLibrary
    {
        get
        {
            if (SelfUpdate.Program is { } program && Path.GetDirectoryName(program) is { } here)
            {
                string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
                string[] shared = [home, Path.Combine(home, "Downloads"), Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments)];
                var comparison = OperatingSystem.IsLinux() ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;
                bool isShared = shared.Any(s => s.Length > 0 && string.Equals(Path.TrimEndingDirectorySeparator(Path.GetFullPath(s)), Path.TrimEndingDirectorySeparator(Path.GetFullPath(here)), comparison));
                return Path.Combine(here, isShared ? "Dampf Games" : "Games");
            }

            return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData, Environment.SpecialFolderOption.Create), "Dampf", "Games");
        }
    }

    /// <summary>The folder new games go into.</summary>
    public string Library => _settings.Library ?? DefaultLibrary;

    /// <summary>"182 GB free" on the library's drive.</summary>
    public string FreeSpaceText
    {
        get
        {
            try
            {
                string root = Path.GetPathRoot(Path.GetFullPath(Library)) ?? Library;
                var drive = new DriveInfo(root);
                return $"{Format.Bytes(drive.AvailableFreeSpace)} free";
            }
            catch (Exception e) when (e is IOException or ArgumentException or UnauthorizedAccessException)
            {
                return string.Empty;
            }
        }
    }

    [RelayCommand]
    private async Task ChangeLibraryAsync()
    {
        if (View == null || await View.PickFolderAsync("Where should Dampf put new games?", Library) is not { } folder)
        {
            return;
        }

        Save(_settings with { Library = folder });
        OnPropertyChanged(nameof(Library));
        OnPropertyChanged(nameof(FreeSpaceText));

        // Games that are not installed yet move along; installed ones stay where they are.
        foreach (var game in Games.Where(g => g.Main.State is ScreenState.NotInstalled or ScreenState.OtherBuildOffered or ScreenState.NoBuild && !g.IsBusy && !g.Main.Installed).ToList())
        {
            int at = Games.IndexOf(game);
            var moved = new GameViewModel(this, GameContext(new KnownGame { Name = game.Name, DisplayName = game.DisplayName }), game.Info, c =>
            {
                var main = _newMain(c);
                main.InstallDirectory = c.DefaultInstallDirectory;
                return main;
            });
            moved.Icon = game.Icon;
            moved.Haze = game.Haze;
            Games[at] = moved;
            if (Selected == game)
            {
                Selected = moved;
            }

            _ = moved.CheckAsync();
        }
    }

    [RelayCommand]
    private void OpenLibrary()
    {
        try
        {
            Directory.CreateDirectory(Library);
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(Library) { UseShellExecute = true })?.Dispose();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            SettingsProblem = "The folder could not be opened: " + e.Message;
        }
    }

    private void ApplySound()
    {
        SoundBoard.Enabled = _settings.Sound;
        SoundBoard.Volume = _settings.Volume;
    }

    private void Save(DampfSettings settings)
    {
        _settings = settings;
        settings.Save(_settingsPath);
    }

    private ServerClient NewServer() => new(_context.Server, Core.Dampf.Name, ClientContext.Version, _handler);

    /// <summary>Shows an error nobody expected (the app's last resort) instead of Dampf closing without a word.</summary>
    public void ShowError(Exception e) => ListProblem = "Something went wrong: " + MainViewModel.Message(e);

    /// <summary>Stops looking for new builds (the window closes).</summary>
    public void Stop() => _refresh?.Stop();
}
