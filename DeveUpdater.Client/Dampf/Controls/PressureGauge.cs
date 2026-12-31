using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.Immutable;

namespace DeveUpdater.Client.Dampf.Controls;

/// <summary>
/// A brass pressure gauge like the ones in a locomotive's cab: a needle that swings (with a little overshoot, and a
/// tremble while there is pressure) to <see cref="Value"/>, a red zone at the end, and a reading underneath.
/// </summary>
public sealed class PressureGauge : Control
{
    /// <summary>Where the needle goes, 0 to 1.</summary>
    public static readonly StyledProperty<double> ValueProperty = AvaloniaProperty.Register<PressureGauge, double>(nameof(Value));

    /// <summary>The reading under the needle ("38 MB/s").</summary>
    public static readonly StyledProperty<string?> ReadingProperty = AvaloniaProperty.Register<PressureGauge, string?>(nameof(Reading));

    /// <summary>The name on the dial ("Download").</summary>
    public static readonly StyledProperty<string?> CaptionProperty = AvaloniaProperty.Register<PressureGauge, string?>(nameof(Caption));

    /// <summary>The colour of the needle's tip and the arc of the reading.</summary>
    public static readonly StyledProperty<Color> AccentProperty = AvaloniaProperty.Register<PressureGauge, Color>(nameof(Accent), Color.Parse("#8fd0ea"));

    private const double Sweep = 270, Start = 135; // degrees, clockwise from the right: 0 at bottom left, full at bottom right

    private static readonly IBrush BezelNormal = Gradient(("#f6d58b", 0), ("#c08c34", 0.5), ("#7a5418", 1));
    private static readonly IBrush FaceNormal = new RadialGradientBrush { GradientStops = { new GradientStop(Color.Parse("#fbf6e9"), 0), new GradientStop(Color.Parse("#e4d7b8"), 1) } }.ToImmutable();
    private static readonly IBrush Ink = new ImmutableSolidColorBrush(Color.Parse("#2a2118"));
    private static readonly IPen Tick = new ImmutablePen(new ImmutableSolidColorBrush(Color.Parse("#2a2118")), 1.4);
    private static readonly IPen BigTick = new ImmutablePen(new ImmutableSolidColorBrush(Color.Parse("#2a2118")), 2.2);
    private static readonly IPen RedZone = new ImmutablePen(new ImmutableSolidColorBrush(Color.Parse("#c0392b")), 4);
    private static readonly IBrush Needle = new ImmutableSolidColorBrush(Color.Parse("#7a1d14"));
    private static readonly Typeface Text = new(DampfFonts.Ui, FontStyle.Normal, FontWeight.Bold);

    private double _needle, _velocity, _time;
    private bool _frameRequested;
    private readonly FrameClock _clock = new();
    private (string Text, double Size, FormattedText Formatted)? _caption, _reading;
    private IBrush? _accent;
    private static readonly IBrush ReadingInk = new ImmutableSolidColorBrush(Color.Parse("#3a2c1c"));

    // Hidden mode's look (see DampfLook): silver for brass and copper, violet for red.
    private static readonly IBrush BezelSecret = Gradient(("#fbfaff", 0), ("#b9b2d1", 0.5), ("#5f5785", 1));
    private IBrush Bezel => DampfLook.IsSecret(this) ? BezelSecret : BezelNormal;
    private static readonly IBrush FaceSecret = new RadialGradientBrush { GradientStops = { new GradientStop(Color.Parse("#fcfaff"), 0), new GradientStop(Color.Parse("#ddd3ef"), 1) } }.ToImmutable();
    private IBrush Face => DampfLook.IsSecret(this) ? FaceSecret : FaceNormal;

    static PressureGauge()
    {
        AffectsRender<PressureGauge>(DampfLook.SecretProperty);
    }

    public PressureGauge()
    {
        IsHitTestVisible = true;
    }

    public double Value
    {
        get => GetValue(ValueProperty);
        set => SetValue(ValueProperty, value);
    }

    public string? Reading
    {
        get => GetValue(ReadingProperty);
        set => SetValue(ReadingProperty, value);
    }

    public string? Caption
    {
        get => GetValue(CaptionProperty);
        set => SetValue(CaptionProperty, value);
    }

    public Color Accent
    {
        get => GetValue(AccentProperty);
        set => SetValue(AccentProperty, value);
    }

    /// <summary>When false, the needle only moves on <see cref="Step"/>.</summary>
    public bool Animate { get; set; } = true;

    /// <summary>Puts the needle where it is going (for pictures).</summary>
    public void Settle() => (_needle, _velocity) = (Math.Clamp(Value, 0, 1), 0);

    /// <summary>Swings the needle on by <paramref name="seconds"/>: a spring towards the value, with a tremble under pressure.</summary>
    public void Step(double seconds)
    {
        seconds = Math.Clamp(seconds, 0, FrameClock.Longest);
        _time += seconds;
        double target = Math.Clamp(Value, 0, 1);
        if (target > 0.02)
        {
            target += 0.012 * Math.Sin(_time * 23) * Math.Sin(_time * 3.1); // steam is never quite steady
        }

        _velocity += ((target - _needle) * 60 * seconds) - (_velocity * 7 * seconds);
        _needle += _velocity * seconds * 4;
        InvalidateVisual();
    }

    private bool Moving => Math.Abs(Math.Clamp(Value, 0, 1) - _needle) > 0.002 || Math.Abs(_velocity) > 0.002 || Value > 0.02;

    public override void Render(DrawingContext context)
    {
        double size = Math.Min(Bounds.Width, Bounds.Height);
        if (size <= 0)
        {
            return;
        }

        var c = new Point(Bounds.Width / 2, Bounds.Height / 2);
        double r = size / 2;
        context.DrawEllipse(Bezel, null, c, r, r);
        context.DrawEllipse(Face, null, c, r * 0.84, r * 0.84);

        // The red zone and the ticks.
        var red = new StreamGeometry();
        using (var g = red.Open())
        {
            g.BeginFigure(At(c, r * 0.72, 0.85), false);
            g.ArcTo(At(c, r * 0.72, 1), new Size(r * 0.72, r * 0.72), 0, false, SweepDirection.Clockwise);
        }

        context.DrawGeometry(null, RedZone, red);
        for (int i = 0; i <= 20; i++)
        {
            double f = i / 20.0;
            bool big = i % 5 == 0;
            context.DrawLine(big ? BigTick : Tick, At(c, r * (big ? 0.6 : 0.66), f), At(c, r * 0.76, f));
        }

        // Caption and reading.
        if (Caption is { Length: > 0 } caption)
        {
            var text = Formatted(ref _caption, caption, Math.Max(8, r * 0.15), Ink);
            context.DrawText(text, new Point(c.X - (text.Width / 2), c.Y - (r * 0.42)));
        }

        if (Reading is { Length: > 0 } reading)
        {
            var text = Formatted(ref _reading, reading, Math.Max(8, r * 0.15), ReadingInk);
            context.DrawText(text, new Point(c.X - (text.Width / 2), c.Y + (r * 0.36)));
        }

        // The needle: dark, with the accent colour on its tip.
        double angle = (Start + (Sweep * Math.Clamp(_needle, -0.02, 1.04))) * Math.PI / 180;
        var tip = new Point(c.X + (Math.Cos(angle) * r * 0.7), c.Y + (Math.Sin(angle) * r * 0.7));
        var tail = new Point(c.X - (Math.Cos(angle) * r * 0.16), c.Y - (Math.Sin(angle) * r * 0.16));
        var side = new Vector(-Math.Sin(angle), Math.Cos(angle)) * (r * 0.045);
        var needle = new StreamGeometry();
        using (var g = needle.Open())
        {
            g.BeginFigure(tail + side, true);
            g.LineTo(tip);
            g.LineTo(tail - side);
            g.EndFigure(true);
        }

        context.DrawGeometry(Needle, null, needle);
        context.DrawEllipse(_accent ??= new ImmutableSolidColorBrush(Accent), null, tip, r * 0.045, r * 0.045);
        context.DrawEllipse(Bezel, null, c, r * 0.09, r * 0.09);
    }

    /// <summary>The laid-out text, made again only when the text or its size changes (laying out text every frame is slow).</summary>
    private static FormattedText Formatted(ref (string Text, double Size, FormattedText Formatted)? cache, string text, double size, IBrush ink)
    {
        if (cache is not { } c || c.Text != text || Math.Abs(c.Size - size) > 0.01)
        {
            cache = (text, size, new FormattedText(text, CultureInfo.CurrentCulture, FlowDirection.LeftToRight, Text, size, ink));
        }

        return cache.Value.Formatted;
    }

    private static Point At(Point c, double radius, double fraction)
    {
        double a = (Start + (Sweep * fraction)) * Math.PI / 180;
        return new Point(c.X + (Math.Cos(a) * radius), c.Y + (Math.Sin(a) * radius));
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == ValueProperty)
        {
            RequestFrame();
        }
        else if (change.Property == ReadingProperty || change.Property == CaptionProperty || change.Property == AccentProperty)
        {
            _accent = null;
            InvalidateVisual();
        }
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        RequestFrame();
    }

    private void RequestFrame()
    {
        if (_frameRequested || !Animate || TopLevel.GetTopLevel(this) is not { } top)
        {
            return;
        }

        _frameRequested = true;
        top.RequestAnimationFrame(OnFrame);
    }

    private void OnFrame(TimeSpan time)
    {
        _frameRequested = false;
        if (!IsEffectivelyVisible)
        {
            _clock.Reset();
            return;
        }

        Step(_clock.Tick(time));
        if (Moving)
        {
            RequestFrame();
        }
        else
        {
            _clock.Reset();
        }
    }

    private static IBrush Gradient(params (string Color, double Offset)[] stops)
    {
        var brush = new LinearGradientBrush { StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative), EndPoint = new RelativePoint(1, 1, RelativeUnit.Relative) };
        foreach (var (color, offset) in stops)
        {
            brush.GradientStops.Add(new GradientStop(Color.Parse(color), offset));
        }

        return brush.ToImmutable();
    }
}
