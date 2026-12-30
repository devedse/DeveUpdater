using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.Immutable;

namespace DeveUpdater.Client.Dampf.Controls;

/// <summary>
/// The status bar's little train: it pulls the update along its track, from the left (nothing yet) to the right (done),
/// chuffing faster when the download is fast. When the update is over it does not go back: it steams off to the right,
/// out of sight, and a new train rolls in from the left and waits at the start for the next one.
/// </summary>
public sealed class ProgressTrain : Control
{
    /// <summary>How far the update is, 0 to 100.</summary>
    public static readonly StyledProperty<double> ValueProperty = AvaloniaProperty.Register<ProgressTrain, double>(nameof(Value));

    /// <summary>Whether something is updating (else the train goes back to the start and waits).</summary>
    public static readonly StyledProperty<bool> RunningProperty = AvaloniaProperty.Register<ProgressTrain, bool>(nameof(Running));

    /// <summary>0 to 1: how hard it works (the download gauge's needle).</summary>
    public static readonly StyledProperty<double> PaceProperty = AvaloniaProperty.Register<ProgressTrain, double>(nameof(Pace));

    private static readonly IBrush Rail = new ImmutableSolidColorBrush(Color.Parse("#7d8794"));
    private static readonly IBrush Sleeper = new ImmutableSolidColorBrush(Color.Parse("#3d3129"));

    /// <summary>Following the update (or waiting at the start); off to the right; the next one rolling in.</summary>
    private enum Phase
    {
        Follow,
        Leaving,
        Arriving,
    }

    private readonly Locomotive _train = new() { DrawsTrack = false, PuffSize = 0.45 };
    private double _x, _speed;
    private Phase _phase;
    private bool _frameRequested;
    private TimeSpan? _last;

    public ProgressTrain()
    {
        VisualChildren.Add(_train);
        LogicalChildren.Add(_train);
        IsHitTestVisible = false;
        ClipToBounds = true; // trains come and go at the ends of the track
    }

    public double Value
    {
        get => GetValue(ValueProperty);
        set => SetValue(ValueProperty, value);
    }

    public bool Running
    {
        get => GetValue(RunningProperty);
        set => SetValue(RunningProperty, value);
    }

    public double Pace
    {
        get => GetValue(PaceProperty);
        set => SetValue(PaceProperty, value);
    }

    /// <summary>The locomotive (for tests).</summary>
    public Locomotive Train => _train;

    private double TrainWidth => Bounds.Height * 480 / 230;

    private double Target => Running ? Math.Clamp(Value / 100, 0, 1) * Math.Max(0, Bounds.Width - TrainWidth) : 0;

    /// <summary>Puts the train where it is going at once (for pictures).</summary>
    public void Settle()
    {
        _phase = Phase.Follow;
        _x = Target;
        InvalidateArrange();
    }

    /// <summary>When false, it only moves on <see cref="Step"/> (tests take pictures of exact moments).</summary>
    public bool Animate { get; set; } = true;

    /// <summary>Whether a train is leaving or arriving.</summary>
    public bool Shunting => _phase != Phase.Follow;

    public void Step(double seconds)
    {
        double before = _x, scale = Math.Max(0.05, Bounds.Height / 230);
        switch (_phase)
        {
            case Phase.Leaving:
                // Off it goes, faster and faster, out of sight on the right.
                _speed += 320 * seconds;
                _x += _speed * seconds;
                if (_x > Bounds.Width + 8)
                {
                    _phase = Phase.Arriving;
                    _x = -TrainWidth - 8;
                    _speed = 0;
                }

                break;
            case Phase.Arriving:
                // The next train rolls in and stops at the start.
                _x += Math.Max(14, -_x * 2.2) * seconds;
                if (_x >= 0)
                {
                    _x = 0;
                    _phase = Phase.Follow;
                }

                break;
            default:
                double target = Target;
                double step = (target - _x) * Math.Min(1, seconds * 2.5);
                _x += Math.Abs(step) < 0.05 ? target - _x : step;
                break;
        }

        double moved = seconds > 0 ? (_x - before) / seconds : 0;
        if (_phase == Phase.Arriving && _x < -TrainWidth)
        {
            moved = 0; // the jump back to the left, out of sight
        }

        // Wheels turn with the movement; while working they keep turning, faster when the download is fast.
        _train.Speed = Running && _phase == Phase.Follow ? (60 + (Math.Clamp(Pace, 0, 1) * 420)) + (moved / scale) : moved / scale;
        _train.Smokes = Running || Math.Abs(moved) > 1;
        InvalidateArrange();
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        double h = double.IsInfinity(availableSize.Height) ? 40 : availableSize.Height;
        _train.Measure(new Size(h * 480 / 230, h));
        return new Size(double.IsInfinity(availableSize.Width) ? 400 : availableSize.Width, h);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        _train.Arrange(new Rect(_x, 0, finalSize.Height * 480 / 230, finalSize.Height));
        return finalSize;
    }

    public override void Render(DrawingContext context)
    {
        double rail = Bounds.Height * 212 / 230;
        for (double x = 3; x < Bounds.Width; x += 12)
        {
            context.DrawRectangle(Sleeper, null, new Rect(x, rail + 1.5, 7, 3));
        }

        context.DrawRectangle(Rail, null, new Rect(0, rail, Bounds.Width, 2));
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == RunningProperty && change.GetOldValue<bool>() && !change.GetNewValue<bool>() && _x > 1)
        {
            _phase = Phase.Leaving; // the update is over: this train goes, the next one comes
            _speed = 40;
            _train.Whistle(0.8);
        }

        if (change.Property == ValueProperty || change.Property == RunningProperty || change.Property == PaceProperty || change.Property == BoundsProperty)
        {
            RequestFrame();
        }
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        _train.Smokes = false;
        RequestFrame();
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
            double seconds = _last is { } last ? Math.Clamp((time - last).TotalSeconds, 0, 0.1) : 1 / 60.0;
            _last = time;
            Step(seconds);
            if (Running || Shunting || Math.Abs(Target - _x) > 0.05)
            {
                RequestFrame();
            }
            else
            {
                _last = null;
                _train.Speed = 0;
                _train.Smokes = false;
            }
        });
    }
}
