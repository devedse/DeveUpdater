using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.Immutable;

namespace DeveUpdater.Client.Dampf.Controls;

/// <summary>
/// The station at night, behind the sign-in: stars, the moon, hills, a little station building with lit windows, a
/// lamp post and the platform along the track. The track itself is the locomotive's.
/// </summary>
public sealed class StationScenery : Control
{
    /// <summary>How high above the bottom the rails are (the locomotive stands on them).</summary>
    public static readonly StyledProperty<double> TrackHeightProperty = AvaloniaProperty.Register<StationScenery, double>(nameof(TrackHeight), 70);

    private static readonly IBrush SkyNormal = new LinearGradientBrush
    {
        StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative),
        EndPoint = new RelativePoint(0, 1, RelativeUnit.Relative),
        GradientStops = { new GradientStop(Color.Parse("#070b14"), 0), new GradientStop(Color.Parse("#13203a"), 0.55), new GradientStop(Color.Parse("#2b3550"), 1) },
    }.ToImmutable();

    private static readonly IBrush Star = new ImmutableSolidColorBrush(Color.Parse("#e8eefc"));
    private static readonly IBrush Moon = new ImmutableSolidColorBrush(Color.Parse("#f4ecd0"));
    private static readonly IBrush MoonGlow = new RadialGradientBrush
    {
        GradientStops = { new GradientStop(Color.Parse("#40f4ecd0"), 0), new GradientStop(Color.Parse("#00f4ecd0"), 1) },
    }.ToImmutable();

    private static readonly IBrush FarHillsNormal = new ImmutableSolidColorBrush(Color.Parse("#1a2438"));
    private static readonly IBrush NearHillsNormal = new ImmutableSolidColorBrush(Color.Parse("#121a29"));
    private static readonly IBrush Building = new ImmutableSolidColorBrush(Color.Parse("#0e131c"));
    private static readonly IBrush RoofNormal = new ImmutableSolidColorBrush(Color.Parse("#3a1f1a"));
    private static readonly IBrush LitNormal = new ImmutableSolidColorBrush(Color.Parse("#ffcf6e"));
    private static readonly IBrush Platform = new ImmutableSolidColorBrush(Color.Parse("#2a2f38"));
    private static readonly IBrush PlatformEdge = new ImmutableSolidColorBrush(Color.Parse("#c9b98f"));
    private static readonly IBrush Ground = new ImmutableSolidColorBrush(Color.Parse("#0b0f16"));
    private static readonly IBrush Ballast = new ImmutableSolidColorBrush(Color.Parse("#1e1b1a"));
    private static readonly IBrush Sleeper = new ImmutableSolidColorBrush(Color.Parse("#5b4636"));
    private static readonly IBrush Rail = new ImmutableSolidColorBrush(Color.Parse("#9aa3ad"));
    private static readonly IBrush Post = new ImmutableSolidColorBrush(Color.Parse("#20252e"));
    private static readonly IBrush LampGlow = new RadialGradientBrush
    {
        GradientStops = { new GradientStop(Color.Parse("#70ffcf6e"), 0), new GradientStop(Color.Parse("#00ffcf6e"), 1) },
    }.ToImmutable();

    // Hidden mode's look (see DampfLook): silver for brass and copper, violet for red.
    private static readonly IBrush SkySecret = new LinearGradientBrush { StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative), EndPoint = new RelativePoint(0, 1, RelativeUnit.Relative), GradientStops = { new GradientStop(Color.Parse("#0b0615"), 0), new GradientStop(Color.Parse("#25113f"), 0.55), new GradientStop(Color.Parse("#46285e"), 1) } }.ToImmutable();
    private IBrush Sky => DampfLook.IsSecret(this) ? SkySecret : SkyNormal;
    private static readonly IBrush FarHillsSecret = new ImmutableSolidColorBrush(Color.Parse("#25173d"));
    private IBrush FarHills => DampfLook.IsSecret(this) ? FarHillsSecret : FarHillsNormal;
    private static readonly IBrush NearHillsSecret = new ImmutableSolidColorBrush(Color.Parse("#190f2b"));
    private IBrush NearHills => DampfLook.IsSecret(this) ? NearHillsSecret : NearHillsNormal;
    private static readonly IBrush RoofSecret = new ImmutableSolidColorBrush(Color.Parse("#34205a"));
    private IBrush Roof => DampfLook.IsSecret(this) ? RoofSecret : RoofNormal;
    private static readonly IBrush LitSecret = new ImmutableSolidColorBrush(Color.Parse("#e9d4ff"));
    private IBrush Lit => DampfLook.IsSecret(this) ? LitSecret : LitNormal;

    static StationScenery()
    {
        AffectsRender<StationScenery>(DampfLook.SecretProperty);
    }

    private readonly (double X, double Y, double R)[] _stars;

    public StationScenery()
    {
        IsHitTestVisible = false;
        var random = new Random(1829); // the Rocket's year: the same sky every time
        _stars = Enumerable.Range(0, 140).Select(_ => (random.NextDouble(), random.NextDouble() * 0.62, 0.5 + (random.NextDouble() * random.NextDouble() * 1.6))).ToArray();
    }

    public double TrackHeight
    {
        get => GetValue(TrackHeightProperty);
        set => SetValue(TrackHeightProperty, value);
    }

    public override void Render(DrawingContext context)
    {
        double w = Bounds.Width, h = Bounds.Height, rail = h - TrackHeight;
        context.DrawRectangle(Sky, null, new Rect(0, 0, w, h));
        foreach (var (x, y, r) in _stars)
        {
            using (context.PushOpacity(0.35 + (r / 3)))
            {
                context.DrawEllipse(Star, null, new Point(x * w, y * h), r, r);
            }
        }

        var moon = new Point(w * 0.46, h * 0.15);
        context.DrawEllipse(MoonGlow, null, moon, 120, 120);
        context.DrawEllipse(Moon, null, moon, 30, 30);

        // Two rows of hills.
        context.DrawGeometry(FarHills, null, Hills(w, rail - 40, 70, 0.004, 1.3));
        context.DrawGeometry(NearHills, null, Hills(w, rail - 8, 44, 0.007, 4.1));

        // The station building on the far right, behind the platform.
        double bx = w - 330, by = rail - 34 - 150;
        context.DrawRectangle(Building, null, new Rect(bx, by, 250, 150));
        var roof = new StreamGeometry();
        using (var g = roof.Open())
        {
            g.BeginFigure(new Point(bx - 16, by + 2), true);
            g.LineTo(new Point(bx + 125, by - 54));
            g.LineTo(new Point(bx + 266, by + 2));
            g.EndFigure(true);
        }

        context.DrawGeometry(Roof, null, roof);
        for (int i = 0; i < 4; i++)
        {
            context.DrawRectangle(Lit, null, new Rect(bx + 22 + (i * 58), by + 40, 26, 38), 3, 3);
        }

        context.DrawRectangle(Lit, null, new Rect(bx + 112, by + 98, 30, 52), 2, 2);

        // The platform, the ground, and the track: ballast, sleepers, rail.
        context.DrawRectangle(Ground, null, new Rect(0, rail, w, TrackHeight));
        context.DrawRectangle(Platform, null, new Rect(w - 520, rail - 34, 520, 30));
        context.DrawRectangle(PlatformEdge, null, new Rect(w - 520, rail - 34, 520, 4));
        context.DrawRectangle(Ballast, null, new Rect(0, rail + 2, w, 16));
        for (double x = 6; x < w; x += 26)
        {
            context.DrawRectangle(Sleeper, null, new Rect(x, rail + 6, 16, 7), 1, 1);
        }

        context.DrawRectangle(Rail, null, new Rect(0, rail, w, 5));

        // A lamp post on the platform.
        double lx = w - 470, top = rail - 34;
        context.DrawEllipse(LampGlow, null, new Point(lx, top - 140), 70, 70);
        context.DrawRectangle(Post, null, new Rect(lx - 3, top - 134, 6, 134));
        context.DrawRectangle(Post, null, new Rect(lx - 12, top - 150, 24, 18), 3, 3);
        context.DrawRectangle(Lit, null, new Rect(lx - 8, top - 146, 16, 11), 2, 2);
    }

    private static Geometry Hills(double width, double baseY, double height, double frequency, double phase)
    {
        var geometry = new StreamGeometry();
        using var g = geometry.Open();
        g.BeginFigure(new Point(0, baseY + 40), true);
        for (double x = 0; x <= width + 20; x += 20)
        {
            double y = baseY - (height * (0.55 + (0.3 * Math.Sin((x * frequency) + phase)) + (0.15 * Math.Sin((x * frequency * 2.7) + (phase * 2)))));
            g.LineTo(new Point(x, y));
        }

        g.LineTo(new Point(width + 20, baseY + 40));
        g.EndFigure(true);
        return geometry;
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == TrackHeightProperty)
        {
            InvalidateVisual();
        }
    }
}
