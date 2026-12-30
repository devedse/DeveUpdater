using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Avalonia.Styling;
using DeveUpdater.Client.Dampf.Sound;

namespace DeveUpdater.Client.Dampf.Views;

/// <summary>
/// Dampf's window. With the tray on, closing it hides Dampf in the system tray (it keeps updating games); "Quit" in the
/// tray's menu ends it. Started by the system at login (<see cref="StartWithSystem.Switch"/>) it starts in the tray, or
/// minimised.
/// </summary>
public sealed class DampfWindow : Window, IDampfView
{
    private readonly DampfViewModel _model;
    private TrayIcon? _tray;
    private bool _quitting;

    public DampfWindow(DampfViewModel model, bool minimized)
    {
        _model = model;
        Title = "Dampf";
        Width = 1220;
        Height = 790;
        MinWidth = 940;
        MinHeight = 620;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        Background = new SolidColorBrush(Color.Parse("#14181f"));
        RequestedThemeVariant = ThemeVariant.Dark;
        Icon = DampfIcon() is { } icon ? new WindowIcon(icon) : null;
        View = new DampfView { DataContext = model };
        Content = View;
        model.View = this;
        TrayChanged(model.Tray);
        if (minimized && !model.Tray)
        {
            WindowState = WindowState.Minimized;
        }

        // Only the first time it opens (it opens again every time it is shown from the tray): started with the system and
        // the tray on, straight into the tray; and Dampf starts (the train, the games, its own update) once.
        bool opened = false;
        Opened += async (_, _) =>
        {
            if (opened)
            {
                return;
            }

            opened = true;
            if (minimized && model.Tray)
            {
                Hide();
            }

            await model.StartAsync();
        };
        Activated += (_, _) => model.Looked(); // what happened to the game shown counts as seen (after a moment)
        model.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(DampfViewModel.IdleText) && _tray != null)
            {
                _tray.ToolTipText = TrayText; // in the tray: which game was updated last
            }
        };
        Closing += (_, e) =>
        {
            if (!_quitting && _model.Tray && _tray != null)
            {
                e.Cancel = true; // to the tray
                Hide();
            }
        };
        Closed += (_, _) =>
        {
            _model.Stop();
            _tray?.Dispose();
            SoundBoard.Shutdown();
        };
    }

    public DampfView View { get; }

    /// <summary>Dampf's own icon (also when started as a development build).</summary>
    private static Stream? DampfIcon() => typeof(DampfWindow).Assembly.GetManifestResourceStream("DeveUpdater.Dampf.ico");

    public async Task<string?> PickFolderAsync(string title, string start)
    {
        var options = new FolderPickerOpenOptions { Title = title, AllowMultiple = false };
        string? existing = start;
        while (existing != null && !Directory.Exists(existing))
        {
            existing = Path.GetDirectoryName(existing);
        }

        if (existing != null)
        {
            options.SuggestedStartLocation = await StorageProvider.TryGetFolderFromPathAsync(existing);
        }

        var folders = await StorageProvider.OpenFolderPickerAsync(options);
        return folders.Count > 0 ? folders[0].TryGetLocalPath() : null;
    }

    public bool InUse => IsVisible && WindowState != WindowState.Minimized;

    public void StepAside()
    {
        if (_model.Tray && _tray != null)
        {
            Hide();
        }
        else
        {
            WindowState = WindowState.Minimized;
        }
    }

    public void Quit()
    {
        _quitting = true;
        if (Application.Current?.ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            desktop.Shutdown();
        }
        else
        {
            Close();
        }
    }

    /// <summary>Puts the icon in the tray (or takes it away), and makes closing the window hide it there.</summary>
    /// <summary>The tray icon's tip: "Dampf: Lowbeam was updated at 16:37".</summary>
    private string TrayText => _model.IdleText is { Length: > 0 } idle ? $"Dampf: {idle}" : "Dampf";

    public void TrayChanged(bool on)
    {
        var desktop = Application.Current?.ApplicationLifetime as IClassicDesktopStyleApplicationLifetime;
        if (on && _tray == null)
        {
            try
            {
                using var stream = DampfIcon();
                var menu = new NativeMenu();
                var open = new NativeMenuItem("Open Dampf");
                open.Click += (_, _) => ShowAgain();
                var quit = new NativeMenuItem("Quit");
                quit.Click += (_, _) => Quit();
                menu.Items.Add(open);
                menu.Items.Add(new NativeMenuItemSeparator());
                menu.Items.Add(quit);
                _tray = new TrayIcon { ToolTipText = TrayText, Menu = menu, Icon = stream != null ? new WindowIcon(stream) : null, IsVisible = true };
                _tray.Clicked += (_, _) => ShowAgain();
                if (Application.Current is { } app)
                {
                    TrayIcon.SetIcons(app, [_tray]);
                }
            }
            catch (Exception e) when (e is InvalidOperationException or PlatformNotSupportedException or NotSupportedException)
            {
                _tray = null; // no tray on this desktop: closing then simply closes
            }
        }
        else if (!on && _tray != null)
        {
            _tray.IsVisible = false;
            _tray.Dispose();
            _tray = null;
            if (Application.Current is { } app)
            {
                TrayIcon.SetIcons(app, []);
            }
        }

        if (desktop != null)
        {
            desktop.ShutdownMode = _tray != null ? ShutdownMode.OnExplicitShutdown : ShutdownMode.OnMainWindowClose;
        }
    }

    /// <summary>Shows the window again: out of the tray, back from minimised, to the front (also when Dampf is started a second time).</summary>
    public void ShowAgain()
    {
        Show();
        if (WindowState == WindowState.Minimized)
        {
            WindowState = WindowState.Normal;
        }

        Activate();
    }
}
