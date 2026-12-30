using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using DeveUpdater.Client.Dampf.Controls;
using DeveUpdater.Client.Dampf.Sound;

namespace DeveUpdater.Client.Dampf.Views;

/// <summary>
/// The station. A right password: the whistle blows (steam from it), the drain cocks hiss, and the train chuffs off to
/// the right, faster and faster, through its own smoke; then the games appear. A wrong one: the booth shakes.
/// A click while the train leaves skips to the games.
/// </summary>
public sealed partial class StationView : UserControl
{
    private const double WhistleFor = 1.5, LeaveAfter = 6.2; // the two toots, then off; gone at the latest after this

    private DampfViewModel? _model;
    private double? _leaving;
    private double _x, _speed;
    private TimeSpan? _last;
    private bool _frameRequested;

    public StationView()
    {
        InitializeComponent();
        Train.RenderTransform = new TranslateTransform();
        Train.PuffSize = 2.2;

        // Every key punches the ticket: a clack and a little puff.
        PasswordBox.TextChanged += (_, _) =>
        {
            if (_model?.Password.Length > 0 && PasswordBox.IsFocused)
            {
                SoundBoard.Play(Sfx.Click, 0.55, 0.9 + (Random.Shared.NextDouble() * 0.5));
                SmokeLayer.Emit(PasswordBox, new Point(PasswordBox.Bounds.Width - 18, 6), PuffKind.Steam, 0.35, new Vector(20, -55));
            }
        };
        PasswordBox.KeyDown += (_, e) =>
        {
            if (e.Key == Key.Enter && _model?.SignInCommand.CanExecute(null) == true)
            {
                _model.SignInCommand.Execute(null);
                e.Handled = true;
            }
        };
        SizeChanged += (_, _) => AlignTrack();
        Train.SizeChanged += (_, _) => AlignTrack();
        PointerPressed += (_, _) =>
        {
            if (_leaving is > 0.6)
            {
                _leaving = LeaveAfter; // skip: the games now
            }
        };
    }

    /// <summary>When false, the departure only moves on <see cref="Step"/> (tests take pictures of exact moments).</summary>
    public bool Animate { get; set; } = true;

    /// <summary>Whether the train is leaving.</summary>
    public bool Leaving => _leaving != null;

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        if (_model != null)
        {
            _model.TrainLeaves -= Depart;
            _model.Refused -= Shake;
        }

        _model = DataContext as DampfViewModel;
        if (_model != null)
        {
            _model.TrainLeaves += Depart;
            _model.Refused += Shake;
        }
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == IsVisibleProperty && IsVisible)
        {
            Reset();
        }
    }

    /// <summary>The train back at the platform, the booth back (after signing out).</summary>
    private void Reset()
    {
        _leaving = null;
        _x = _speed = 0;
        Train.Speed = 0;
        Train.DrainCocksOpen = false;
        ((TranslateTransform)Train.RenderTransform!).X = 0;
        var booth = Juice.Parts(Booth);
        booth.Translate.X = booth.Translate.Y = booth.Rotate.Angle = 0;
        booth.Scale.ScaleX = booth.Scale.ScaleY = 1;
        Booth.Opacity = 1;
        Booth.IsHitTestVisible = true;
        PasswordBox.Focus();
    }

    private void AlignTrack()
    {
        if (Train.Bounds.Height > 0 && Bounds.Height > 0)
        {
            Scenery.TrackHeight = Bounds.Height - (Train.Bounds.Top + Train.RailTop);
        }
    }

    private void Depart()
    {
        _leaving = 0;
        Booth.IsHitTestVisible = false;
        Train.Whistle(3);
        Juice.Shake(this, 4, 0.35);

        // The ticket is taken: the booth flies off, spinning, and is gone.
        var booth = Juice.Parts(Booth);
        Juice.Animate(Booth, "away", 0.7, t =>
        {
            double e = t * t;
            booth.Translate.Y = -260 * e;
            booth.Translate.X = 120 * e;
            booth.Rotate.Angle = 25 * e;
            booth.Scale.ScaleX = booth.Scale.ScaleY = 1 - (0.35 * e);
            Booth.Opacity = 1 - e;
        });
        RequestFrame();
    }

    private void Shake()
    {
        Juice.Shake(Booth, 14, 0.55);
        Train.Whistle(0.5);
    }

    /// <summary>Moves the departure (and the shaking booth) on by <paramref name="seconds"/>.</summary>
    public void Step(double seconds)
    {
        if (_leaving is not { } t)
        {
            return;
        }

        double before = t;
        t += seconds;
        _leaving = t;
        if (t < WhistleFor)
        {
            if ((int)(before * 8) != (int)(t * 8))
            {
                Train.Whistle(t < 0.3 || t is > 0.55 and < 1.4 ? 2 : 0.4); // two toots: two clouds
            }

            return;
        }

        if (before < WhistleFor)
        {
            SoundBoard.Play(Sfx.Departure);
            Train.DrainCocksOpen = true;
            Juice.Shake(this, 2.5, 0.5);
        }

        // Off it goes: first the wheels slip and spin on the spot, then it grips, slowly at first, then faster and faster.
        double going = t - WhistleFor;
        const double slip = 0.45;
        double scale = Math.Max(0.2, Train.Bounds.Width / 480);
        if (going < slip)
        {
            _speed = 6;
            Train.Speed = 700;
        }
        else
        {
            double gripped = going - slip;
            _speed = Math.Min(900, 40 + (gripped * gripped * 75));
            Train.Speed = _speed / scale;
        }

        _x += _speed * seconds;
        ((TranslateTransform)Train.RenderTransform!).X = _x;
        if (going > 1.4)
        {
            Train.DrainCocksOpen = false;
        }

        if (t >= LeaveAfter || Train.Bounds.Left + _x > Bounds.Width + 60)
        {
            _leaving = null;
            Train.Speed = 0;
            Train.DrainCocksOpen = false;
            _model?.ShowLibrary();
        }
    }

    private void RequestFrame()
    {
        if (_frameRequested || !Animate || TopLevel.GetTopLevel(this) is not { } top)
        {
            return;
        }

        _frameRequested = true;
        top.RequestAnimationFrame(time =>
        {
            _frameRequested = false;
            double seconds = _last is { } last ? Math.Clamp((time - last).TotalSeconds, 0, 0.05) : 1 / 60.0;
            _last = time;
            Step(seconds);
            if (_leaving != null)
            {
                RequestFrame();
            }
            else
            {
                _last = null;
            }
        });
    }
}
