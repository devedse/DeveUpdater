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

    /// <summary>What Dampf did: every install and update.</summary>
    Log,

    Settings,
}

/// <summary>What the window does for Dampf (keeps the view model testable).</summary>
public interface IDampfView
{
    Task<string?> PickFolderAsync(string title, string start);

    /// <summary>A game was started: get out of the way (to the tray, or minimised).</summary>
    void StepAside();

    /// <summary>Whether the player can see Dampf (shown, not minimised, not in the tray).</summary>
    bool InUse { get; }

    /// <summary>Close Dampf for good (a new version of it is starting).</summary>
    void Quit();

    /// <summary>The settings for the tray changed.</summary>
    void TrayChanged(bool on);
}

/// <summary>
/// Dampf: every game on the server in one window. Sign in once with the server's Dampf password (the ticket is kept),
/// then the list of games: each installs into its own folder in the games folder (Games next to Dampf, or what
/// dampf-settings.json says), and
/// updates and starts like with its own downloader. One game updates at a time. Dampf itself updates when it starts
/// (or says that it can).
/// </summary>
public sealed partial class DampfViewModel : ObservableObject
{
    private readonly ClientContext _context;
    private readonly string _settingsPath;
    private readonly string _dataDirectory;
    private readonly string _baseDirectory;
    private string? _library;
    private readonly HttpMessageHandler? _handler;
    private readonly Func<ClientContext, MainViewModel> _newMain;
    private DampfSettings _settings;
    private bool _loading, _again;
    private DispatcherTimer? _refresh;
    private IReadOnlyList<AppInfo>? _infos;
    private CancellationTokenSource? _listening;

    /// <summary>How long to wait before asking for news again after it did not work (the server was away).</summary>
    public TimeSpan NewsRetry { get; init; } = TimeSpan.FromSeconds(15);
    private SelfUpdate.Update? _update;

    /// <param name="settingsPath">
    /// Where Dampf's settings are (tests use their own; Dampf's other data and the games folder then go beside it).
    /// Null: dampf-settings.json next to Dampf (see <see cref="DampfSettings.Locate"/>), with the settings of an
    /// earlier Dampf moved in.
    /// </param>
    /// <param name="newMain">Makes a game's downloader logic (tests give it their server).</param>
    public DampfViewModel(ClientContext context, string? settingsPath = null, HttpMessageHandler? handler = null, Func<ClientContext, MainViewModel>? newMain = null)
    {
        _context = context;
        if (settingsPath == null)
        {
            string? program = SelfUpdate.Program is { } p ? Path.GetDirectoryName(p) : null;
            (_settingsPath, _dataDirectory) = DampfSettings.Locate(program);
            DampfSettings.MoveIn(DampfSettings.OldPath, _settingsPath, _dataDirectory);
            _baseDirectory = program ?? _dataDirectory;
        }
        else
        {
            _settingsPath = settingsPath;
            _dataDirectory = _baseDirectory = Path.GetDirectoryName(Path.GetFullPath(settingsPath))!;
        }

        _handler = handler;
        _log = new DampfLog(Path.Combine(_dataDirectory, "log.json"));
        _newMain = newMain ?? (c => new MainViewModel(c) { Handler = handler });
        _settings = Scrub(DampfSettings.TryLoad(_settingsPath, out var problem) ?? new DampfSettings());
        if (problem != null)
        {
            SettingsProblem = $"{DampfSettings.FileName} could not be read ({problem}). Dampf leaves it as it is; fix it and start Dampf again.";
            SignInProblem = SettingsProblem;
        }
        else if (File.Exists(_settingsPath) && DampfSettings.Relative(_settings.GamesFolder, _baseDirectory) is var relative && relative != _settings.GamesFolder)
        {
            Change(s => s); // a games folder below Dampf's is written relative to it (saving does that)
        }

        _page = DampfPage.SignIn; // every start begins at the station: the train leaves (after the password, the first time)
        ApplySound();
        Games.CollectionChanged += (_, _) =>
        {
            OnPropertyChanged(nameof(NoGames));
            OnPropertyChanged(nameof(IdleText));
        };
        RefreshLog();
    }

    public IDampfView? View { get; set; }

    /// <summary>This PC's system; tests pretend to be another PC.</summary>
    public string ThisPc { get; init; } = Platforms.Current;

    /// <summary>How long to wait between looking for new builds (of the games and of Dampf) while Dampf runs: a minute.</summary>
    public TimeSpan RefreshInterval { get; init; } = TimeSpan.FromMinutes(1);

    /// <summary>Only one game updates at a time: the others wait in line for this.</summary>
    internal SemaphoreSlim Line { get; } = new(1, 1);

    public ObservableCollection<GameViewModel> Games { get; } = [];

    /// <summary>Whether the library is shown without any games ("No games yet").</summary>
    public bool NoGames => IsLibrary && Games.Count == 0 && !_loading;

    public string ServerText => _context.Server.Host;

    public string VersionText => $"Dampf {ClientContext.Version}";

    /// <summary>"1.0.33", next to Dampf's name in the header.</summary>
    public string VersionNumber => ClientContext.Version;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsSignIn), nameof(IsLibrary), nameof(IsSettings), nameof(IsLog), nameof(NoGames))]
    private DampfPage _page;

    public bool IsLog => Page == DampfPage.Log;

    partial void OnPageChanged(DampfPage value)
    {
        if (value == DampfPage.Log)
        {
            RefreshLog(); // with the games' icons as they are now
        }
    }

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

    /// <summary>A line on the status bar when nothing is updating: first which game was installed or updated while the player was not looking.</summary>
    public string IdleText
    {
        get
        {
            var fresh = Games.Where(Unseen).Select(g => (Game: g, Entry: _log.LastSuccess(g.Name)!)).OrderByDescending(f => f.Entry.At).ToList();
            if (fresh.Count > 0)
            {
                var (game, entry) = fresh[0];
                string did = entry.Kind switch { LogKind.Installed => "installed", LogKind.Repaired => "repaired", _ => "updated" };
                return $"{game.DisplayName} was {did} at {entry.At.ToLocalTime():HH:mm}" + (fresh.Count > 1 ? $" (and {fresh.Count - 1} more: see the Log)" : string.Empty);
            }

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

    /// <summary>The train leaves the station (the view shows the library when it is gone): after the password, and at every start.</summary>
    public event Action? TrainLeaves;

    /// <summary>Whether Dampf still needs the password (the ticket booth is open).</summary>
    public bool NeedsPassword => _settings.Ticket == null;

    /// <summary>Started minimised or in the tray (with the system): no train, straight to the games.</summary>
    public bool SkipStation { get; init; }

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
            Change(s => s with { Server = _context.Server.AbsoluteUri, Ticket = ticket });
            SoundBoard.Play(Sfx.TootToot);
            TrainLeaves?.Invoke();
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

        bool hidden = ShowsHidden;
        Change(s => s with { Ticket = null, HiddenTicket = null, ShowHidden = false });
        Games.Clear();
        Selected = null;
        Page = DampfPage.SignIn;
        if (hidden)
        {
            OnPropertyChanged(nameof(ShowsHidden));
        }
    }

    [RelayCommand]
    private void ShowPage(DampfPage page)
    {
        if (page != Page && !IsSignIn)
        {
            Page = page; // the button's clack is enough
        }
    }

    // ---- Starting and the list of games ----

    /// <summary>
    /// When the window opens: Dampf's own update (installed right away when the player wants that, else offered),
    /// and the games when signed in.
    /// </summary>
    public async Task StartAsync()
    {
        var updating = CheckForDampfUpdateAsync(atStart: true);
        if (!NeedsPassword)
        {
            if (SkipStation)
            {
                Page = DampfPage.Library;
            }
            else
            {
                // Signed in already: two toots and the train leaves by itself (a click skips it).
                _ = LeaveSoonAsync();
            }

            await LoadGamesAsync();
        }

        await updating;
        _refresh ??= new DispatcherTimer(RefreshInterval, DispatcherPriority.Background, async (_, _) => await RefreshAsync());
        _refresh.Start();
        if (_listening == null)
        {
            _listening = new CancellationTokenSource();
            _ = ListenAsync(_listening.Token);
        }
    }

    /// <summary>
    /// Listens for news from the server: one request that it answers as soon as something changes (a new build, an
    /// upload getting further, a new game, a new name or icon). Then the list is asked for again at once, and the games
    /// whose news it is are checked: everything shows up right away, not only at the next minute. An older server has
    /// no news: then it is every minute.
    /// </summary>
    private async Task ListenAsync(CancellationToken token)
    {
        long? since = null;
        while (!token.IsCancellationRequested)
        {
            try
            {
                if (IsSignIn || RequestTicket is not { } ticket)
                {
                    since = null;
                    await Task.Delay(TimeSpan.FromSeconds(2), token);
                    continue;
                }

                using var server = NewServer();
                long? known = since;
                var news = await Task.Run(() => server.WaitForNewsAsync(ticket, known, token), token); // the wait never holds the window's thread
                if (news == null)
                {
                    return; // an older server
                }

                if (since != null && news != since)
                {
                    await LoadGamesAsync(quiet: true, onlyChanged: true);
                }

                since = news;
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                return;
            }
            catch (Exception)
            {
                // The server is away (or the password changed: the minute's refresh says so). Asked again in a while;
                // whatever changed meanwhile is news then.
                try
                {
                    await Task.Delay(NewsRetry, token);
                }
                catch (OperationCanceledException)
                {
                    return;
                }
            }
        }
    }

    /// <summary>Half a second to see the station, then two toots and off.</summary>
    private async Task LeaveSoonAsync()
    {
        await Task.Delay(500);
        if (IsSignIn && !NeedsPassword)
        {
            SoundBoard.Play(Sfx.TootToot);
            TrainLeaves?.Invoke();
        }
    }

    /// <summary>Asks the server for the games again, and every game that is not busy for its build.</summary>
    public async Task RefreshAsync()
    {
        if (!IsSignIn && !_loading)
        {
            await LoadGamesAsync(quiet: true);
        }

        await CheckForDampfUpdateAsync(atStart: false);
    }

    /// <summary>Gets the list of games from the server (or the one from last time) and checks every game.</summary>
    /// <param name="onlyChanged">Check only the games whose details on the server changed (news), not every game.</param>
    public async Task LoadGamesAsync(bool quiet = false, bool onlyChanged = false)
    {
        if (RequestTicket is not { } ticket)
        {
            return;
        }

        if (_loading)
        {
            _again = true; // news while loading: once more afterwards, so it is not missed
            return;
        }

        _loading = true;
        bool withoutHidden = false;
        try
        {
            IReadOnlyList<AppInfo>? list = null;
            try
            {
                using var server = NewServer();
                list = await server.GetGamesAsync(ticket, ThisPc, CancellationToken.None);
                ListProblem = null;
            }
            catch (WrongPasswordException) when (ticket == _settings.HiddenTicket)
            {
                // The password for hidden games changed (or is gone): back to the games everyone sees, and the list
                // again with Dampf's own ticket. K, F and C ask for the new password.
                ForgetHiddenGames();
                withoutHidden = true;
                return;
            }
            catch (WrongPasswordException e)
            {
                Change(s => s with { Ticket = null });
                Games.Clear();
                SignInProblem = e.Message + " Ask for the new one.";
                Page = DampfPage.SignIn;
                return;
            }
            catch (Exception e)
            {
                ListProblem = "The server could not be reached, so these are the games from last time. " + MainViewModel.Message(e);
            }

            var known = list?.Select(a => new KnownGame { Name = a.Name, DisplayName = a.DisplayName, Hidden = a.Hidden }).ToList() ?? _settings.Games?.ToList() ?? [];
            if (list != null)
            {
                Change(s => s with { Games = known });
                _infos = list;
            }

            var before = Games.ToDictionary(g => g.Name, g => g.Info);
            Merge(Shown(known), list);
            Selected ??= Games.FirstOrDefault(g => g.Name == _settings.Selected) ?? Games.FirstOrDefault();

            // Ask about every game (or, with news, every game whose details changed), a few at a time (not while it updates).
            bool Changed(GameViewModel g) => !before.TryGetValue(g.Name, out var old) || old is null || g.Info is not { } now
                || (old.Fingerprint, old.Status, old.NewBuildComing, old.NewBuildProgress, old.TotalSize, old.Platform) != (now.Fingerprint, now.Status, now.NewBuildComing, now.NewBuildProgress, now.TotalSize, now.Platform);
            using var few = new SemaphoreSlim(4);
            await Task.WhenAll(Games.Where(g => !g.IsBusy && (!onlyChanged || Changed(g))).ToList().Select(async g =>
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
            await LookForRunningAsync();
            if (_settings.UpdateGames)
            {
                foreach (var game in Games.Where(g => g.Main.State == ScreenState.UpdateAvailable && g.Main.Installed && !g.IsBusy && !g.IsRunning).ToList())
                {
                    _ = game.UpdateAsync(checkAll: false, automatic: true);
                }
            }
        }
        finally
        {
            _loading = false;
            OnPropertyChanged(nameof(NoGames));
            if (withoutHidden)
            {
                _again = false;
                _ = LoadGamesAsync(quiet);
            }
            else if (_again)
            {
                _again = false;
                _ = LoadGamesAsync(quiet: true, onlyChanged: true);
            }
        }
    }

    /// <summary>
    /// Adds the games that are new, updates the ones Dampf has, and removes the ones that are gone (unless busy).
    /// Returns the games it added.
    /// </summary>
    private List<GameViewModel> Merge(IReadOnlyList<KnownGame> known, IReadOnlyList<AppInfo>? infos)
    {
        foreach (var gone in Games.Where(g => known.All(k => k.Name != g.Name) && !g.IsBusy).ToList())
        {
            Games.Remove(gone);
        }

        var added = new List<GameViewModel>();
        for (int i = 0; i < known.Count; i++)
        {
            var info = infos?.FirstOrDefault(a => a.Name == known[i].Name);
            var game = Games.FirstOrDefault(g => g.Name == known[i].Name);
            if (game == null)
            {
                game = new GameViewModel(this, GameContext(known[i]), info, _newMain) { Hidden = known[i].Hidden };
                Games.Insert(Math.Min(i, Games.Count), game);
                added.Add(game);
                _ = LoadArtAsync(game);
                _ = LoadSoundAsync(game);
            }
            else if (info != null)
            {
                game.Hidden = known[i].Hidden;
                bool newIcon = info.Icon != null && info.Icon != game.Info?.Icon;
                bool newSound = info.Sound != game.Info?.Sound;
                game.Info = info;
                if (newIcon)
                {
                    _ = LoadArtAsync(game); // a new icon on the server: fetched again (not every minute)
                }

                if (newSound)
                {
                    _ = LoadSoundAsync(game); // a new sound, or none any more
                }
            }
        }

        return added;
    }

    /// <summary>
    /// A game's place: always Games\{name} next to Dampf (by its name on the server, which does not change when its
    /// display name does), with its settings in Dampf's own folder. Installs made elsewhere (with a game's own
    /// downloader) are not looked at.
    /// </summary>
    private ClientContext GameContext(KnownGame game) => new()
    {
        App = game.Name,
        DisplayName = game.DisplayName,
        Server = _context.Server,
        PublicKey = _context.PublicKey,
        Library = Library,
        InstallDirectoryOverride = Path.Combine(Library, game.Name),
        RemembersInstallDirectory = false,
        ProgramDirectory = null,
        Arguments = [],
        SettingsPath = Path.Combine(_dataDirectory, "games", game.Name, "settings.json"),
        Ticket = () => RequestTicket, // the server shows a game only to Dampf
    };

    /// <summary>The game's own sound (from the server, or the copy from last time when it cannot be reached).</summary>
    private async Task LoadSoundAsync(GameViewModel game)
    {
        if (game.Info is { Sound: null })
        {
            game.Sound = null;
            string cached = Path.Combine(_dataDirectory, "sounds", game.Name + ".wav");
            if (File.Exists(cached))
            {
                File.Delete(cached); // it has none any more
            }

            return;
        }

        game.Sound = await GameArt.LoadSoundAsync(_context.Server, game.Name, Path.Combine(_dataDirectory, "sounds"), _handler, RequestTicket, CancellationToken.None);
    }

    private async Task LoadArtAsync(GameViewModel game)
    {
        var icon = await GameArt.LoadIconAsync(_context.Server, game.Name, Path.Combine(_dataDirectory, "icons"), _handler, RequestTicket, CancellationToken.None);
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
            Change(s => s with { Selected = value.Name });
        }

        if (value != null)
        {
            _ = SeeSoonAsync(value);
        }
    }

    // ---- Hidden games: K, F and C together ----

    /// <summary>
    /// Hidden mode: the games the server hides from players are shown too (and Dampf looks different). Switched with K,
    /// F and C pressed together; the first time it asks for the password for hidden games. Stays on (also after a
    /// restart) until switched back.
    /// </summary>
    public bool ShowsHidden => _settings.ShowHidden && _settings.HiddenTicket != null;

    /// <summary>
    /// The ticket sent with every request: the one for hidden games when Dampf has it (it shows every game; which of
    /// them Dampf shows is <see cref="ShowsHidden"/>), else Dampf's own.
    /// </summary>
    private string? RequestTicket => _settings.Ticket == null ? null : _settings.HiddenTicket ?? _settings.Ticket;

    /// <summary>The games to show of <paramref name="known"/>: without the hidden ones, unless in hidden mode.</summary>
    private List<KnownGame> Shown(IEnumerable<KnownGame> known) => known.Where(k => ShowsHidden || !k.Hidden).ToList();

    /// <summary>
    /// Hidden mode is about to go on (true) or off: the view keeps a picture of how it looks now, to turn it into the
    /// other look. Raised before anything changes.
    /// </summary>
    public event Action<bool>? HiddenSwitching;

    /// <summary>The password for hidden games was wrong: the card shakes.</summary>
    public event Action? HiddenRefused;

    /// <summary>Asking for the password for hidden games (K, F and C, the first time).</summary>
    [ObservableProperty]
    private bool _askingHiddenPassword;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(UnlockHiddenCommand))]
    private string _hiddenPassword = string.Empty;

    [ObservableProperty]
    private string? _hiddenProblem;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(UnlockHiddenCommand))]
    private bool _unlocking;

    private bool _hiddenPasswordChanged;

    /// <summary>
    /// K, F and C were pressed together: hidden mode on or off. On for the first time: the password for hidden games
    /// first. Not at the station (before signing in).
    /// </summary>
    public void SecretKeys()
    {
        if (IsSignIn || Unlocking)
        {
            return;
        }

        if (AskingHiddenPassword)
        {
            CancelHidden(); // the keys again: never mind
        }
        else if (ShowsHidden)
        {
            SwitchHidden(false);
        }
        else if (_settings.HiddenTicket != null)
        {
            SwitchHidden(true);
        }
        else
        {
            HiddenPassword = string.Empty;
            HiddenProblem = _hiddenPasswordChanged ? "The password for hidden games has changed: enter the new one." : null;
            AskingHiddenPassword = true;
            SoundBoard.Play(Sfx.Hiss, 0.8);
        }
    }

    private bool CanUnlock => !Unlocking && HiddenPassword.Length > 0;

    /// <summary>Signs in with the password for hidden games, gets the list with them, and switches hidden mode on.</summary>
    [RelayCommand(CanExecute = nameof(CanUnlock))]
    private async Task UnlockHiddenAsync()
    {
        Unlocking = true;
        HiddenProblem = null;
        try
        {
            using var server = NewServer();
            string ticket = await server.SignInAsync(HiddenPassword, CancellationToken.None, hiddenGames: true);
            HiddenPassword = string.Empty;
            _hiddenPasswordChanged = false;
            Change(s => s with { HiddenTicket = ticket });
            await LoadGamesAsync(quiet: true); // the hidden games are in the list now (shown in a moment)
            AskingHiddenPassword = false;
            SwitchHidden(true);
        }
        catch (WrongPasswordException)
        {
            HiddenProblem = "That is not the password for hidden games.";
            SoundBoard.Play(Sfx.Wrong);
            HiddenRefused?.Invoke();
        }
        catch (Exception e)
        {
            HiddenProblem = MainViewModel.Message(e);
            SoundBoard.Play(Sfx.Wrong, 0.6);
            HiddenRefused?.Invoke();
        }
        finally
        {
            Unlocking = false;
        }
    }

    [RelayCommand]
    private void CancelHidden()
    {
        AskingHiddenPassword = false;
        HiddenPassword = string.Empty;
        HiddenProblem = null;
    }

    /// <summary>Hidden mode on or off: the other look, and the hidden games in the list or out of it.</summary>
    private void SwitchHidden(bool show)
    {
        if (show == ShowsHidden)
        {
            return;
        }

        HiddenSwitching?.Invoke(show);
        if (!show)
        {
            // Out of sight means out of the list, also when it is updating (it carries on next time).
            foreach (var game in Games.Where(g => g.Hidden).ToList())
            {
                if (game.IsBusy)
                {
                    game.PressCommand.Execute(null); // stops it
                }

                Games.Remove(game);
            }
        }

        Change(s => s with { ShowHidden = show });
        OnPropertyChanged(nameof(ShowsHidden));
        SoundBoard.Play(show ? Sfx.HiddenOn : Sfx.HiddenOff);
        var added = Merge(Shown(_settings.Games ?? []), _infos);
        if (Selected == null || !Games.Contains(Selected))
        {
            Selected = Games.FirstOrDefault(g => g.Name == _settings.Selected) ?? Games.FirstOrDefault();
        }

        if (show && added.FirstOrDefault() is { } first && Selected is { Hidden: false })
        {
            Selected = first; // there they are
        }

        OnPropertyChanged(nameof(IdleText));
        OnPropertyChanged(nameof(NoGames));
        foreach (var game in added)
        {
            _ = game.CheckAsync(quiet: true);
        }
    }

    /// <summary>The ticket for hidden games is no longer right: back to the normal games, and forget it.</summary>
    private void ForgetHiddenGames()
    {
        SwitchHidden(false);
        Change(s => s with { HiddenTicket = null, ShowHidden = false });
        _hiddenPasswordChanged = true;
        OnPropertyChanged(nameof(ShowsHidden));
    }

    // ---- Games that are running (not updated meanwhile) ----

    /// <summary>Of the given games' folders, the ones a running program comes from (tests replace it).</summary>
    public Func<IReadOnlyCollection<string>, ISet<string>> FindRunning { get; init; } = RunningGames.Among;

    /// <summary>How often to look whether running games were closed.</summary>
    public TimeSpan RunningCheck { get; init; } = TimeSpan.FromSeconds(4);

    private bool _watchingRunning;

    /// <summary>Whether <paramref name="game"/> is running right now (asked just before it is updated).</summary>
    internal async Task<bool> IsRunningAsync(GameViewModel game)
    {
        if (!game.Main.Installed)
        {
            return false;
        }

        string folder = game.Main.InstallDirectory;
        game.IsRunning = (await Task.Run(() => FindRunning([folder]))).Contains(folder);
        return game.IsRunning;
    }

    /// <summary>
    /// Looks which installed games are running. While any is, it looks again every few seconds; a game that was closed
    /// and has an update waiting is updated then (when Dampf updates games by itself).
    /// </summary>
    internal async Task LookForRunningAsync()
    {
        var installed = Games.Where(g => g.Main.Installed).ToList();
        var running = await Task.Run(() => FindRunning(installed.Select(g => g.Main.InstallDirectory).ToList()));
        var closed = new List<GameViewModel>();
        foreach (var game in Games)
        {
            bool now = game.Main.Installed && running.Contains(game.Main.InstallDirectory);
            if (game.IsRunning && !now)
            {
                closed.Add(game);
            }

            game.IsRunning = now;
        }

        if (_settings.UpdateGames)
        {
            foreach (var game in closed.Where(g => g.Main.State == ScreenState.UpdateAvailable && !g.IsBusy))
            {
                _ = game.UpdateAsync(checkAll: false, automatic: true); // it waited for the game to be closed
            }
        }

        if (Games.Any(g => g.IsRunning) && !_watchingRunning)
        {
            _ = WatchRunningAsync();
        }
    }

    private async Task WatchRunningAsync()
    {
        _watchingRunning = true;
        try
        {
            while (Games.Any(g => g.IsRunning) && _listening is not { IsCancellationRequested: true })
            {
                await Task.Delay(RunningCheck);
                await LookForRunningAsync();
            }
        }
        finally
        {
            _watchingRunning = false;
        }
    }

    private async Task LookAgainSoonAsync()
    {
        await Task.Delay(TimeSpan.FromSeconds(2)); // the game's program has started by then
        await LookForRunningAsync();
    }

    // ---- The log: what happened, and what the player has seen ----

    private readonly DampfLog _log;

    /// <summary>How long a game must be in view (the window in front) before what happened to it counts as seen.</summary>
    public TimeSpan SeenAfter { get; init; } = TimeSpan.FromSeconds(4);

    /// <summary>The log, newest first, a group per day (for the Log page).</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(NoLog))]
    private IReadOnlyList<LogDay> _logDays = [];

    public bool NoLog => LogDays.Count == 0;

    internal bool Unseen(GameViewModel game) => _log.Unseen(game.Name);

    internal LogEntry? LastSuccess(GameViewModel game) => _log.LastSuccess(game.Name);

    /// <summary>The window came to the front: what happened to the game shown counts as seen (after a moment in view).</summary>
    public void Looked()
    {
        if (Selected is { } game)
        {
            _ = SeeSoonAsync(game);
        }
    }

    private async Task SeeSoonAsync(GameViewModel game)
    {
        if (!_log.Unseen(game.Name))
        {
            return;
        }

        await Task.Delay(SeenAfter);
        if (Selected == game && View is not { InUse: false })
        {
            _log.MarkSeen(game.Name, DateTimeOffset.Now);
            game.Noted();
            OnPropertyChanged(nameof(IdleText));
        }
    }

    /// <summary>Writes down how a game's update went (installed, updated, repaired, stopped or failed).</summary>
    private void Note(GameViewModel game, ScreenState now)
    {
        var run = game.Main.LastRun;
        var kind = now == ScreenState.UpToDate
            ? run?.CheckedAll == true ? LogKind.Repaired : game.WasInstalled ? LogKind.Updated : LogKind.Installed
            : run?.Stopped == true ? LogKind.Stopped : LogKind.Failed;
        _log.Add(new LogEntry
        {
            At = DateTimeOffset.Now,
            Game = game.Name,
            DisplayName = game.DisplayName,
            Kind = kind,
            ByItself = game.Automatic,
            Build = game.Info?.PublishedAt,
            Downloaded = run?.Downloaded ?? 0,
            FromOwnFiles = run?.FromOwnFiles ?? 0,
            Seconds = Math.Max(0, (DateTimeOffset.Now - game.StartedAt).TotalSeconds),
            Problem = kind is LogKind.Stopped or LogKind.Failed ? run?.Problem ?? game.Main.Error : null,
        });
        if (kind is not (LogKind.Stopped or LogKind.Failed) && !game.Automatic)
        {
            _log.MarkSeen(game.Name, DateTimeOffset.Now); // the player did it: nothing to point out
        }

        game.Noted();
        RefreshLog();
        OnPropertyChanged(nameof(IdleText));
    }

    private void RefreshLog()
    {
        var icons = Games.ToDictionary(g => g.Name, g => g.Icon);
        LogDays = _log.Entries.GroupBy(e => e.At.ToLocalTime().Date)
            .Select(day => new LogDay(DayTitle(day.Key), day.Select(e => LogLine.Of(e, icons.GetValueOrDefault(e.Game))).ToList()))
            .ToList();
    }

    private static string DayTitle(DateTime day)
    {
        var today = DateTime.Now.Date;
        return day == today ? "Today" : day == today.AddDays(-1) ? "Yesterday" : day.Year == today.Year ? $"{day:dddd d MMMM}" : $"{day:dddd d MMMM yyyy}";
    }

    // ---- The queue and what happens to games ----

    /// <summary>A game's update starts (it got its turn).</summary>
    internal void Started(GameViewModel game)
    {
        Busy = game; // quietly: the one sound of an update is the toot when it is done
        OnPropertyChanged(nameof(LineText));
    }

    internal void StateChanged(GameViewModel game, ScreenState before, ScreenState now)
    {
        if (before == ScreenState.Working && now != ScreenState.Working)
        {
            Note(game, now);
        }

        if (before == ScreenState.Working && now != ScreenState.Working && Busy == game)
        {
            Busy = Games.FirstOrDefault(g => g.IsWorking);
            if (now == ScreenState.UpToDate)
            {
                // Installed or updated (by the player or by itself): one toot, then the game's own sound if it has one.
                SoundBoard.Play(Sfx.Toot, 0.8);
                PlayAfterToot(game, 1);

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

    /// <summary>
    /// A game's icon was poked: the game's own sound, at once (not again while it still plays); a game without one
    /// toots (a little higher, and different each time).
    /// </summary>
    internal void Poked(GameViewModel game)
    {
        if (game.Sound is { } sound)
        {
            if (DateTimeOffset.Now >= game.SoundUntil)
            {
                game.SoundUntil = DateTimeOffset.Now + TimeSpan.FromSeconds(sound.Length / 44100.0);
                SoundBoard.PlayClip(sound, $"game-{game.Name}-{game.Info?.Sound ?? "sound"}");
            }

            return;
        }

        SoundBoard.Play(Sfx.Toot, 0.5, 1.1 + (Random.Shared.NextDouble() * 0.3));
    }

    /// <summary>
    /// The game's own sound, once the toot (played at <paramref name="pitch"/>, which makes it shorter) is over: when it
    /// is installed or updated. Not again while it still plays.
    /// </summary>
    private static void PlayAfterToot(GameViewModel game, double pitch)
    {
        if (game.Sound is not { } sound || !SoundBoard.Enabled || DateTimeOffset.Now < game.SoundUntil)
        {
            return;
        }

        var wait = (SoundBoard.Length(Sfx.Toot) / pitch) + TimeSpan.FromMilliseconds(150);
        game.SoundUntil = DateTimeOffset.Now + wait + TimeSpan.FromSeconds(sound.Length / 44100.0);
        string key = $"game-{game.Name}-{game.Info?.Sound ?? "sound"}";
        _ = PlayLaterAsync();

        async Task PlayLaterAsync()
        {
            await Task.Delay(wait);
            SoundBoard.PlayClip(sound, key);
        }
    }

    internal void GameStarted(GameViewModel game)
    {
        SoundBoard.Play(Sfx.Toot);
        Launched?.Invoke(game);
        game.IsRunning = true; // (and looked at again in a moment: from now on until it is closed)
        _ = LookAgainSoonAsync();

        // A moment for the toot and the steam, then out of the way.
        _ = StepAsideSoonAsync();
    }

    private async Task StepAsideSoonAsync()
    {
        await Task.Delay(800);
        View?.StepAside();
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

    /// <summary>
    /// Looks for a newer Dampf. With "update Dampf itself" on, it is installed: at the start, or later while the
    /// window is minimised or in the tray (it then comes back the same way); while the player looks at Dampf, or a game
    /// downloads, it only says so (the "Update Dampf" button), so Dampf does not restart under their nose.
    /// </summary>
    private async Task CheckForDampfUpdateAsync(bool atStart)
    {
        if (!_context.Branded || _context.SelfUpdateFailed != null || _checkingDampf || UpdatingDampf)
        {
            return;
        }

        _checkingDampf = true;
        try
        {
            await FindDampfUpdateAsync(atStart);
        }
        finally
        {
            _checkingDampf = false;
        }
    }

    private bool _checkingDampf, _dampfUpdateFailed;

    private async Task FindDampfUpdateAsync(bool atStart)
    {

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

        bool unseen = View is { InUse: false };
        if (_settings.UpdateDampf && !_dampfUpdateFailed && !Games.Any(g => g.IsWorking) && (atStart || unseen))
        {
            DampfUpdateText = "Updating Dampf…";
            await InstallDampfAsync(quietly: !atStart && unseen);
        }
        else if (!UpdatingDampf)
        {
            DampfUpdateText = _update.Info.Version == ClientContext.Version ? "A new Dampf is here" : $"Dampf {_update.Info.Version} is here";
        }
    }

    [RelayCommand]
    private Task UpdateDampfAsync() => InstallDampfAsync(quietly: false);

    /// <param name="quietly">Dampf is minimised or in the tray: the new one starts the same way (no train, no window).</param>
    private async Task InstallDampfAsync(bool quietly)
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
            var arguments = _context.Arguments.Where(a => a != StartWithSystem.Switch).ToList();
            if (quietly)
            {
                arguments.Add(StartWithSystem.Switch);
            }

            if (await SelfUpdate.InstallUpdateAsync(_context with { Arguments = arguments }, server, update, progress, CancellationToken.None))
            {
                if (!quietly)
                {
                    SoundBoard.Play(Sfx.Toot);
                }

                View?.Quit();
                return;
            }

            _dampfUpdateFailed = true; // not again by itself in this run; the button stays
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
                Change(s => s with { Tray = value });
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
            Change(s => s with { StartWithSystem = value });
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
                Change(s => s with { UpdateGames = value });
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
                Change(s => s with { UpdateDampf = value });
                OnPropertyChanged();
            }
        }
    }

    /// <summary>Sound effects on or off. Off: the whistle says a sad goodbye, one last time. On: a happy toot.</summary>
    public bool Sound
    {
        get => _settings.Sound;
        set
        {
            if (value == _settings.Sound)
            {
                return;
            }

            if (!value)
            {
                SoundBoard.Play(Sfx.SadToot); // still on for this one
            }

            Change(s => s with { Sound = value });
            ApplySound();
            OnPropertyChanged();
            OnPropertyChanged(nameof(SoundTip));
            if (value)
            {
                SoundBoard.Play(Sfx.TootToot, 0.7);
            }
        }
    }

    public string SoundTip => Sound ? "Sound is on. Click to turn it off (the whistle will miss you)." : "Sound is off. Click to turn it on.";

    [RelayCommand]
    private void ToggleSound() => Sound = !Sound;

    /// <summary>0 to 100.</summary>
    public double Volume
    {
        get => _settings.Volume * 100;
        set
        {
            double v = Math.Clamp(value / 100, 0, 1);
            if (Math.Abs(v - _settings.Volume) > 0.001)
            {
                Change(s => s with { Volume = v });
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
                Change(s => s with { Smoke = value });
                OnPropertyChanged();
            }
        }
    }

    /// <summary>Why a setting could not be changed.</summary>
    [ObservableProperty]
    private string? _settingsProblem;

    /// <summary>
    /// Where games go, each in its own folder: the settings file's gamesFolder ("Games" next to Dampf, or a full path);
    /// read when Dampf starts. Tests set their own.
    /// </summary>
    public string Library
    {
        get => _library ??= DampfSettings.ResolveFolder(_settings.GamesFolder, _baseDirectory);
        init => _library = value;
    }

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

    /// <summary>
    /// Changes the settings: reads the file first (so what someone changed in it meanwhile stays), changes only this,
    /// and saves. A file that cannot be read is left alone (the change then lasts until Dampf closes).
    /// </summary>
    private void Change(Func<DampfSettings, DampfSettings> change)
    {
        var before = _settings;
        var onDisk = DampfSettings.TryLoad(_settingsPath, out var problem);
        if (problem != null)
        {
            _settings = change(_settings);
            SettingsProblem = $"{DampfSettings.FileName} could not be read ({problem}), so Dampf leaves it as it is; this change lasts until Dampf closes.";
        }
        else
        {
            var changed = change(onDisk is { } read ? Scrub(read) : _settings);
            _settings = changed with { GamesFolder = DampfSettings.Relative(changed.GamesFolder, _baseDirectory) };
            _settings.Save(_settingsPath);
        }

        if (before.Ticket != _settings.Ticket)
        {
            OnPropertyChanged(nameof(NeedsPassword));
        }
    }

    /// <summary>A sign-in (and list of games) for another server does not count here.</summary>
    private DampfSettings Scrub(DampfSettings settings)
        => settings.Server == _context.Server.AbsoluteUri ? settings : settings with { Ticket = null, HiddenTicket = null, ShowHidden = false, Games = null, Selected = null };

    /// <summary>The settings file (next to Dampf).</summary>
    public string SettingsFile => _settingsPath;

    /// <summary>Opens the settings file in the system's editor for it.</summary>
    [RelayCommand]
    private void OpenSettingsFile()
    {
        try
        {
            if (!File.Exists(_settingsPath))
            {
                _settings.Save(_settingsPath);
            }

            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(_settingsPath) { UseShellExecute = true })?.Dispose();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            SettingsProblem = "The settings file could not be opened: " + e.Message;
        }
    }

    private ServerClient NewServer() => new(_context.Server, Core.Dampf.Name, ClientContext.Version, _handler);

    /// <summary>Shows an error nobody expected (the app's last resort) instead of Dampf closing without a word.</summary>
    public void ShowError(Exception e) => ListProblem = "Something went wrong: " + MainViewModel.Message(e);

    /// <summary>Stops looking for new builds (the window closes).</summary>
    public void Stop()
    {
        _refresh?.Stop();
        _listening?.Cancel();
    }
}
