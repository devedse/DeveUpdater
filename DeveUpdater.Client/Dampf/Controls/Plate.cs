using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.Immutable;

namespace DeveUpdater.Client.Dampf.Controls;

/// <summary>A riveted steel plate around its content: a rounded panel with rivets in its corners and along its long edges.</summary>
public class Plate : Decorator
{
    public static readonly StyledProperty<IBrush?> BackgroundProperty = AvaloniaProperty.Register<Plate, IBrush?>(nameof(Background), new ImmutableSolidColorBrush(Color.Parse("#1d242e")));

    public static readonly StyledProperty<IBrush?> BorderBrushProperty = AvaloniaProperty.Register<Plate, IBrush?>(nameof(BorderBrush), new ImmutableSolidColorBrush(Color.Parse("#36414f")));

    public static readonly StyledProperty<double> CornerRadiusProperty = AvaloniaProperty.Register<Plate, double>(nameof(CornerRadius), 10);

    /// <summary>The space between rivets along the edges; 0: only in the corners.</summary>
    public static readonly StyledProperty<double> RivetSpacingProperty = AvaloniaProperty.Register<Plate, double>(nameof(RivetSpacing), 90);

    private static readonly IBrush RivetBrush = new RadialGradientBrush
    {
        GradientOrigin = new RelativePoint(0.35, 0.3, RelativeUnit.Relative),
        GradientStops = { new GradientStop(Color.Parse("#a7b2bf"), 0), new GradientStop(Color.Parse("#4b5563"), 0.6), new GradientStop(Color.Parse("#20262f"), 1) },
    }.ToImmutable();

    static Plate()
    {
        AffectsRender<Plate>(BackgroundProperty, BorderBrushProperty, CornerRadiusProperty, RivetSpacingProperty);
    }

    public IBrush? Background
    {
        get => GetValue(BackgroundProperty);
        set => SetValue(BackgroundProperty, value);
    }

    public IBrush? BorderBrush
    {
        get => GetValue(BorderBrushProperty);
        set => SetValue(BorderBrushProperty, value);
    }

    public double CornerRadius
    {
        get => GetValue(CornerRadiusProperty);
        set => SetValue(CornerRadiusProperty, value);
    }

    public double RivetSpacing
    {
        get => GetValue(RivetSpacingProperty);
        set => SetValue(RivetSpacingProperty, value);
    }

    public override void Render(DrawingContext context)
    {
        double w = Bounds.Width, h = Bounds.Height;
        var pen = BorderBrush is { } border ? new ImmutablePen(border.ToImmutable(), 1) : null;
        context.DrawRectangle(Background, pen, new Rect(0.5, 0.5, Math.Max(0, w - 1), Math.Max(0, h - 1)), CornerRadius, CornerRadius);
        double inset = Math.Max(7, CornerRadius * 0.75);
        if (w < 3 * inset || h < 3 * inset)
        {
            return;
        }

        void Rivet(double x, double y) => context.DrawEllipse(RivetBrush, null, new Point(x, y), 2.6, 2.6);
        Rivet(inset, inset);
        Rivet(w - inset, inset);
        Rivet(inset, h - inset);
        Rivet(w - inset, h - inset);
        if (RivetSpacing <= 0)
        {
            return;
        }

        int n = (int)((w - (2 * inset)) / RivetSpacing);
        for (int i = 1; i < n; i++)
        {
            double x = inset + ((w - (2 * inset)) * i / n);
            Rivet(x, inset);
            Rivet(x, h - inset);
        }
    }
}
