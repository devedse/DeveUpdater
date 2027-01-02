using System.ComponentModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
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
    private int _startUps;
    private TopLevel? _keys;
    private readonly HashSet<Key> _down = [];
    private bool _chordDone;

    public DampfView()
    {
        InitializeComponent();
        DampfLook.Apply(this, secret: false);
        AddHandler(Button.ClickEvent, (_, _) => SoundBoard.Play(Sfx.Click, 0.6), RoutingStrategies.Bubble, handledEventsToo: true);

        // A switch flips with a clack and a puff.
        AddHandler(ToggleButton.IsCheckedChangedEvent, (sender, e) =>
        {
            if (e.Source is ToggleSwitch toggle && toggle.IsEffectivelyVisible)
            {
                SoundBoard.Play(Sfx.Click, 0.6, toggle.IsChecked == true ? 1.15 : 0.85);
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

    /// <summary>Below this width, news about Dampf itself does not fit beside the rest of the header.</summary>
    private const double Small = 1180;

    protected override void OnSizeChanged(SizeChangedEventArgs e)
    {
        base.OnSizeChanged(e);
        Deck.Classes.Set("small", e.NewSize.Width < Small);
    }

    /// <summary>The smoke over everything.</summary>
    public SmokeLayer SmokeLayer => Smoke;

    /// <summary>How long the steam lasts once the games are there after the station (then the window stays clear).</summary>
    public static TimeSpan SteamAfterStart { get; set; } = TimeSpan.FromSeconds(4);

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        if (_model != null)
        {
            _model.Arrived -= OnArrived;
            _model.Launched -= OnLaunched;
            _model.PropertyChanged -= OnModelChanged;
            _model.HiddenSwitching -= OnHiddenSwitching;
        }

        _model = DataContext as DampfViewModel;
        if (_model != null)
        {
            _model.Arrived += OnArrived;
            _model.Launched += OnLaunched;
            _model.PropertyChanged += OnModelChanged;
            _model.HiddenSwitching += OnHiddenSwitching;
            Switch.Release();
            DampfLook.Apply(this, _model.ShowsHidden); // as it was left (hidden mode stays on until switched back)
            Smoke.IsOn = _model.Smoke;
            Smoke.Steaming = _model.IsSignIn; // started straight into the games (with the system): no steam at all
        }
    }

    /// <summary>
    /// Steam at start-up only: at the station and as the train leaves, and a few moments with the games; then the
    /// window stays clear.
    /// </summary>
    private async void SteamForStartUp()
    {
        if (_model!.IsSignIn)
        {
            _startUps++;
            Smoke.Steaming = true;
            return;
        }

        int startUp = _startUps;
        await Task.Delay(SteamAfterStart);
        if (startUp == _startUps && _model is { IsSignIn: false })
        {
            Smoke.Steaming = false;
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
                if (_model!.IsSignIn || Smoke.Steaming)
                {
                    SteamForStartUp(); // the station again (signed out) steams again
                }

                if (_model.IsSettings)
                {
                    Juice.Rise(SettingsPage, 14, 0.32);
                }
                else if (_model.IsLog)
                {
                    Juice.Rise(LogPage, 14, 0.32);
                }
                else if (_model.IsLibrary)
                {
                    Juice.Rise(GamesList, 10, 0.3);
                }

                break;
            case nameof(DampfViewModel.Sound):
                // Off: a sad droop and a last little sigh of steam. On: a happy jump.
                if (_model!.Sound)
                {
                    Juice.Bounce(SoundButton, 10, 0.5);
                    SmokeLayer.Emit(SoundButton, new Point(20, 2), PuffKind.Steam, 1.2, new Vector(0, -90));
                }
                else
                {
                    var droop = Juice.Parts(SoundButton);
                    Juice.Animate(SoundButton, "droop", 2.6, t =>
                    {
                        droop.Rotate.Angle = 25 * Juice.CubicOut(Math.Min(1, t * 1.6)) * (1 - Math.Max(0, (t - 0.8) / 0.2));
                        droop.Translate.Y = 5 * Math.Sin(Math.PI * Math.Min(1, t * 1.25));
                    });
                    SmokeLayer.Emit(SoundButton, new Point(20, 2), PuffKind.Steam, 0.4, new Vector(-8, -25));
                }

                break;
            case nameof(DampfViewModel.Busy):
                Watch(_model!.Busy);
                break;
            case nameof(DampfViewModel.ShowsHidden):
                ShowLook(_model!.ShowsHidden);
                break;
            case nameof(DampfViewModel.Question):
                if (_model!.Question != null)
                {
                    Juice.Pop(QuestionCard, 0.85, 0.4);
                    Juice.Rise(Asking, 0, 0.18);
                    QuestionNo.Focus(); // Enter keeps it (Escape too); the other answer takes a deliberate click
                }

                break;
        }
    }

    // ---- Hidden mode: K, F and C together ----

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);

        // The keys are watched on the window itself: they count wherever the focus is (or when nothing has it).
        _keys = TopLevel.GetTopLevel(this);
        if (_keys != null)
        {
            _keys.AddHandler(KeyDownEvent, OnKeyDown, RoutingStrategies.Tunnel, handledEventsToo: true);
            _keys.AddHandler(KeyUpEvent, OnKeyUp, RoutingStrategies.Tunnel, handledEventsToo: true);
            if (_keys is WindowBase window)
            {
                window.Deactivated += OnDeactivated;
            }
        }
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        if (_keys != null)
        {
            _keys.RemoveHandler(KeyDownEvent, OnKeyDown);
            _keys.RemoveHandler(KeyUpEvent, OnKeyUp);
            if (_keys is WindowBase window)
            {
                window.Deactivated -= OnDeactivated;
            }

            _keys = null;
        }
    }

    /// <summary>A double-click on a game in the list starts it (beside the games, or on the scroll bar, it does nothing).</summary>
    private void OnGamesDoubleTapped(object? sender, TappedEventArgs e)
    {
        if ((e.Source as Visual)?.FindAncestorOfType<ListBoxItem>(includeSelf: true)?.DataContext is GameViewModel game)
        {
            _ = game.PlayAsync();
        }
    }

    /// <summary>A click beside the question: the careful answer.</summary>
    private void OnShadePressed(object? sender, PointerPressedEventArgs e) => _model?.AnswerNoCommand.Execute(null);

    /// <summary>K, F and C held down together (in any order) switch hidden mode once; all three let go, and again.</summary>
    private void OnKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape && _model?.Question != null)
        {
            _model.AnswerNoCommand.Execute(null);
            e.Handled = true;
            return;
        }

        if (e.Key is not (Key.K or Key.F or Key.C))
        {
            return;
        }

        _down.Add(e.Key);
        if (_down.Count == 3 && !_chordDone)
        {
            _chordDone = true;
            _model?.SecretKeys();
        }
    }

    private void OnKeyUp(object? sender, KeyEventArgs e)
    {
        _down.Remove(e.Key);
        if (_down.Count == 0)
        {
            _chordDone = false;
        }
    }

    /// <summary>Another window got the keyboard: what was held down there does not count.</summary>
    private void OnDeactivated(object? sender, EventArgs e)
    {
        _down.Clear();
        _chordDone = false;
    }

    /// <summary>
    /// Hidden mode is about to go on or off: a picture of the window as it looks now, to take away with a wave. Of the
    /// whole view, its own background too: parts of the window are see-through down to it (the top of a game's page),
    /// and a picture without it would let the new look show through the old (two titles through each other).
    /// </summary>
    private void OnHiddenSwitching(bool toSecret) => Switch.Hold(this);

    /// <summary>
    /// The other look: at once, and when the old one was kept (<see cref="OnHiddenSwitching"/>), a wave of steam and light
    /// from the little locomotive takes it away; it whistles, and every pipe blows.
    /// </summary>
    private void ShowLook(bool secret)
    {
        DampfLook.Apply(this, secret);
        if (!Switch.IsPlaying)
        {
            return;
        }

        var chimney = Logo.TranslatePoint(new Point(Logo.Bounds.Width * 0.78, Logo.Bounds.Height * 0.3), Switch) ?? new Point(60, 28);
        Switch.Play(chimney, secret);
        Logo.Whistle(2.2);
        Juice.Wobble(Logo, 12, 0.8);
        TopPipe.Blow(2.2);
        SidePipe.Blow(2.2);
        BottomPipe.Blow(2.2);
        SmokeLayer.Emit(Logo, new Point(Logo.Bounds.Width * 0.78, 0), PuffKind.Steam, 3, new Vector(70, -60), always: true);
        if (secret)
        {
            Juice.Pop(HiddenBadge, 0.4, 0.7, delay: 0.5, tilt: -8);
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

    /// <summary>A game arrived (its one toot is the model's): the window shudders and the game's icon bounces in a golden ring.</summary>
    private void OnArrived(GameViewModel game)
    {
        StripTrain.Finish(); // the little train drives off to the right, even when installing was too quick to see it run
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

        Logo.Whistle(1.2);
    }
}
