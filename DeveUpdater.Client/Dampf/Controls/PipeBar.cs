using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.Immutable;

namespace DeveUpdater.Client.Dampf.Controls;

/// <summary>
/// A progress bar drawn as a glass gauge tube on a pipe: a dark trough with brass couplings at its ends, filling with
/// <see cref="Fill"/> (steam blue for downloading, fire orange for building), with a glint that runs along it while busy.
/// </summary>
public sealed class PipeBar : Control
{
    public static readonly StyledProperty<double> ValueProperty = AvaloniaProperty.Register<PipeBar, double>(nameof(Value));

    public static readonly StyledProperty<Color> FillProperty = AvaloniaProperty.Register<PipeBar, Color>(nameof(Fill), Color.Parse("#8fd0ea"));

    public static readonly StyledProperty<bool> IsIndeterminateProperty = AvaloniaProperty.Register<PipeBar, bool>(nameof(IsIndeterminate));

    private static readonly IBrush TroughNormal = new ImmutableSolidColorBrush(Color.Parse("#0d1117"));
    private static readonly IPen RimNormal = new ImmutablePen(new ImmutableSolidColorBrush(Color.Parse("#3a4554")), 1);
    private static readonly IBrush CouplingNormal = new ImmutableLinearGradientBrush(
        [new ImmutableGradientStop(0, Color.Parse("#f6d58b")), new ImmutableGradientStop(0.5, Color.Parse("#c08c34")), new ImmutableGradientStop(1, Color.Parse("#7a5418"))],
        startPoint: new RelativePoint(0, 0, RelativeUnit.Relative), endPoint: new RelativePoint(0, 1, RelativeUnit.Relative));

    private double _glint, _shown, _sinceSpark;
    private bool _frameRequested;
    private readonly FrameClock _clock = new();
    private (Color Color, IBrush Brush)? _fill;

    private static readonly IBrush Glint = new ImmutableLinearGradientBrush(
        [new ImmutableGradientStop(0, Color.FromArgb(0, 255, 255, 255)), new ImmutableGradientStop(0.5, Color.FromArgb(120, 255, 255, 255)), new ImmutableGradientStop(1, Color.FromArgb(0, 255, 255, 255))],
        startPoint: new RelativePoint(0, 0, RelativeUnit.Relative), endPoint: new RelativePoint(1, 0, RelativeUnit.Relative));

    // Hidden mode's look (see DampfLook): silver for brass and copper, violet for red.
    private static readonly IBrush TroughSecret = new ImmutableSolidColorBrush(Color.Parse("#110b1c"));
    private IBrush Trough => DampfLook.IsSecret(this) ? TroughSecret : TroughNormal;
    private static readonly IPen RimSecret = new ImmutablePen(new ImmutableSolidColorBrush(Color.Parse("#46356b")), 1);
    private IPen Rim => DampfLook.IsSecret(this) ? RimSecret : RimNormal;
    private static readonly IBrush CouplingSecret = new ImmutableLinearGradientBrush([new ImmutableGradientStop(0, Color.Parse("#fbfaff")), new ImmutableGradientStop(0.5, Color.Parse("#b3abcb")), new ImmutableGradientStop(1, Color.Parse("#625a88"))], startPoint: new RelativePoint(0, 0, RelativeUnit.Relative), endPoint: new RelativePoint(0, 1, RelativeUnit.Relative));
    private IBrush Coupling => DampfLook.IsSecret(this) ? CouplingSecret : CouplingNormal;

    public PipeBar()
    {
        Height = 14;
    }

    /// <summary>0 to 100.</summary>
    public double Value
    {
        get => GetValue(ValueProperty);
        set => SetValue(ValueProperty, value);
    }

    public Color Fill
    {
        get => GetValue(FillProperty);
        set => SetValue(FillProperty, value);
    }

    public bool IsIndeterminate
    {
        get => GetValue(IsIndeterminateProperty);
        set => SetValue(IsIndeterminateProperty, value);
    }

    public override void Render(DrawingContext context)
    {
        double w = Bounds.Width, h = Bounds.Height, cap = Math.Min(10, w / 8);
        if (w <= 2 * cap || h <= 0)
        {
            return;
        }

        var tube = new Rect(cap - 2, 1, w - (2 * cap) + 4, h - 2);
        context.DrawRectangle(Trough, Rim, tube, h / 2, h / 2);
        var inner = tube.Deflate(Math.Min(2.5, h * 0.15));
        double fraction = IsIndeterminate ? 1 : Math.Clamp(_shown / 100, 0, 1);
        if (fraction > 0)
        {
            var c = Fill;
            if (_fill is not { } fill || fill.Color != c)
            {
                Color Shade(double f) => Color.FromRgb((byte)Math.Clamp(c.R * f, 0, 255), (byte)Math.Clamp(c.G * f, 0, 255), (byte)Math.Clamp(c.B * f, 0, 255));
                _fill = (c, new ImmutableLinearGradientBrush(
                    [new ImmutableGradientStop(0, Shade(1.25)), new ImmutableGradientStop(0.45, c), new ImmutableGradientStop(1, Shade(0.6))],
                    startPoint: new RelativePoint(0, 0, RelativeUnit.Relative), endPoint: new RelativePoint(0, 1, RelativeUnit.Relative)));
            }

            var brush = _fill.Value.Brush;
            var filled = inner.WithWidth(Math.Max(inner.Height, inner.Width * fraction));
            using (context.PushOpacity(IsIndeterminate ? 0.35 : 1))
            {
                context.DrawRectangle(brush, null, filled, inner.Height / 2, inner.Height / 2);
            }

            // The glint: a soft light running along the filled part.
            double x = filled.X + ((filled.Width + 60) * _glint) - 30;
            using (context.PushClip(new RoundedRect(filled, inner.Height / 2)))
            {
                context.DrawRectangle(Glint, null, new Rect(x - 30, filled.Y, 60, filled.Height));
            }
        }

        // Brass couplings at both ends.
        context.DrawRectangle(Coupling, null, new Rect(0, 0, cap, h), 2, 2);
        context.DrawRectangle(Coupling, null, new Rect(w - cap, 0, cap, h), 2, 2);
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == ValueProperty || change.Property == FillProperty || change.Property == IsIndeterminateProperty)
        {
            InvalidateVisual();
            RequestFrame();
        }
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        RequestFrame();
    }

    /// <summary>Whether it throws sparks or steam at its head while it moves (the big bars; not the little ones in the list).</summary>
    public bool Lively { get; set; } = true;

    /// <summary>Puts the bar at its value at once (for pictures).</summary>
    public void Settle()
    {
        _shown = Value;
        InvalidateVisual();
    }

    /// <summary>Glides the bar towards its value, and makes the glint run.</summary>
    public void Step(double seconds)
    {
        double before = _shown;
        _shown += (Value - _shown) * Math.Min(1, seconds * 5);
        if (Math.Abs(Value - _shown) < 0.05)
        {
            _shown = Value;
        }

        _glint = (_glint + (seconds * 0.55)) % 1;
        _sinceSpark += seconds;
        bool fire = Fill.R > Fill.B;
        if (Lively && _shown > before + 0.001 && _sinceSpark > (fire ? 0.09 : 0.3) && Bounds.Width > 0)
        {
            _sinceSpark = 0;
            double cap = Math.Min(10, Bounds.Width / 8);
            var head = new Point(cap + ((Bounds.Width - (2 * cap)) * Math.Clamp(_shown / 100, 0, 1)), Bounds.Height / 2);
            SmokeLayer.Emit(this, head, fire ? PuffKind.Spark : PuffKind.Steam, fire ? 0.7 : 0.35, fire ? new Vector(60, -140) : new Vector(10, -50));
        }

        InvalidateVisual();
    }

    private bool Busy => IsEffectivelyVisible && (IsIndeterminate || Value is > 0 and < 100 || Math.Abs(Value - _shown) > 0.05);

    private void RequestFrame()
    {
        if (_frameRequested || !Busy || TopLevel.GetTopLevel(this) is not { } top)
        {
            return;
        }

        _frameRequested = true;
        top.RequestAnimationFrame(time =>
        {
            _frameRequested = false;
            Step(_clock.Tick(time));
            if (Busy)
            {
                RequestFrame();
            }
            else
            {
                _clock.Reset();
            }
        });
    }
}
