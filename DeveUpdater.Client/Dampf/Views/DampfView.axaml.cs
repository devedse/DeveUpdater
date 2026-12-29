using System.ComponentModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using DeveUpdater.Client.Dampf.Controls;
using DeveUpdater.Client.Dampf.Sound;

namespace DeveUpdater.Client.Dampf.Views;

/// <summary>
/// Dampf's window content: the header with its pipe, the games, the selected game or the settings, the status bar with
/// the little train, the station before signing in, and the smoke over all of it. Every button clacks like a valve;
/// a game that arrives (installed or updated) blows every pipe.
/// </summary>
public sealed partial class DampfView : UserControl
{
    private DampfViewModel? _model;
    private GameViewModel? _busy;

    public DampfView()
    {
        InitializeComponent();
        AddHandler(Button.ClickEvent, (_, _) => SoundBoard.Play(Sfx.Click), RoutingStrategies.Bubble, handledEventsToo: true);

        // A switch flips with a clack and a puff.
        AddHandler(ToggleButton.IsCheckedChangedEvent, (sender, e) =>
        {
            if (e.Source is ToggleSwitch toggle && toggle.IsEffectivelyVisible)
            {
                SoundBoard.Play(Sfx.Click, 1, toggle.IsChecked == true ? 1.15 : 0.85);
                SmokeLayer.Emit(toggle, new Point(toggle.Bounds.Width - 20, 4), PuffKind.Steam, 0.6, new Vector(0, -60));
            }
        }, RoutingStrategies.Bubble, handledEventsToo: true);

        // The logo toots, and the little locomotive lets off steam from its whistle.
        LogoArea.PointerPressed += (_, _) =>
        {
            SoundBoard.Play(Sfx.Toot, 0.7, 0.9 + (Random.Shared.NextDouble() * 0.3));
            Logo.Whistle(1.5);
            Juice.Wobble(Logo, 7, 0.5);
        };
    }

    /// <summary>The smoke over everything.</summary>
    public SmokeLayer SmokeLayer => Smoke;

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        if (_model != null)
        {
            _model.Arrived -= OnArrived;
            _model.Launched -= OnLaunched;
            _model.PropertyChanged -= OnModelChanged;
        }

        _model = DataContext as DampfViewModel;
        if (_model != null)
        {
            _model.Arrived += OnArrived;
            _model.Launched += OnLaunched;
            _model.PropertyChanged += OnModelChanged;
            Smoke.IsOn = _model.Smoke;
        }
    }

    private void OnModelChanged(object? sender, PropertyChangedEventArgs e)
    {
        switch (e.PropertyName)
        {
            case nameof(DampfViewModel.Smoke):
                Smoke.IsOn = _model!.Smoke;
                break;
            case nameof(DampfViewModel.Page):
                TopPipe.Blow(1.2);
                break;
            case nameof(DampfViewModel.Busy):
                Watch(_model!.Busy);
                break;
        }
    }

    /// <summary>Follows the game that is updating: the pipes work harder the faster it goes.</summary>
    private void Watch(GameViewModel? busy)
    {
        if (_busy != null)
        {
            _busy.PropertyChanged -= OnBusyChanged;
        }

        _busy = busy;
        if (_busy != null)
        {
            _busy.PropertyChanged += OnBusyChanged;
        }

        SetPressure();
    }

    private void OnBusyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(GameViewModel.SpeedNeedle))
        {
            SetPressure();
        }
    }

    private void SetPressure()
    {
        double pressure = _busy == null ? 0 : 0.45 + (0.55 * Math.Clamp(_busy.SpeedNeedle, 0, 1));
        TopPipe.Pressure = SidePipe.Pressure = BottomPipe.Pressure = pressure;
    }

    /// <summary>A game was started: its icon jumps and every pipe lets off steam.</summary>
    private void OnLaunched(GameViewModel game)
    {
        TopPipe.Blow(1.8);
        foreach (var view in this.GetVisualDescendants().OfType<GameView>().Where(v => v.DataContext == game))
        {
            view.Celebrate();
        }
    }

    /// <summary>A game arrived: every pipe blows, the window shudders, the game's icon bounces in a golden ring, and after the bell, a toot.</summary>
    private void OnArrived(GameViewModel game)
    {
        TopPipe.Blow(2.5);
        SidePipe.Blow(2.5);
        BottomPipe.Blow(2.5);
        if (Bounds.Width > 0)
        {
            Smoke.Add(new Point(Bounds.Width * 0.55, Bounds.Height * 0.45), PuffKind.Steam, 6, new Vector(0, -120));
        }

        Juice.Shake(Deck, 5, 0.4);
        foreach (var view in this.GetVisualDescendants().OfType<GameView>().Where(v => v.DataContext == game))
        {
            view.Celebrate();
        }

        Juice.Animate(Logo, "toot", 0.01, _ => { }, delay: 0.45, done: () =>
        {
            SoundBoard.Play(Sfx.Toot, 0.6);
            Logo.Whistle(1.2);
        });
    }
}
