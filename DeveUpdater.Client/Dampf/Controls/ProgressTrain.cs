using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.Immutable;

namespace DeveUpdater.Client.Dampf.Controls;

/// <summary>
/// The status bar's little train: it pulls the update along its track, from the left (nothing yet) to the right (done),
/// chuffing faster when the download is fast, and rolls back to the start when nothing is updating.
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

    private readonly Locomotive _train = new() { DrawsTrack = false, PuffSize = 0.45 };
    private double _x;
    private bool _frameRequested;
    private TimeSpan? _last;

    public ProgressTrain()
    {
        VisualChildren.Add(_train);
        LogicalChildren.Add(_train);
        IsHitTestVisible = false;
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
        _x = Target;
        InvalidateArrange();
    }

    public void Step(double seconds)
    {
        double target = Target, before = _x;
        double step = (target - _x) * Math.Min(1, seconds * 2.5);
        _x += Math.Abs(step) < 0.05 ? target - _x : step;
        double moved = seconds > 0 ? (_x - before) / seconds : 0;
        double scale = Math.Max(0.05, Bounds.Height / 230);

        // Wheels turn with the movement; while working they keep turning, faster when the download is fast.
        _train.Speed = Running ? (60 + (Math.Clamp(Pace, 0, 1) * 420)) + (moved / scale) : moved / scale;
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
        if (_frameRequested || TopLevel.GetTopLevel(this) is not { } top)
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
            if (Running || Math.Abs(Target - _x) > 0.05)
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
