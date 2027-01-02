using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Data;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Media.Immutable;
using Avalonia.VisualTree;

namespace DeveUpdater.Client.Dampf.Controls;

/// <summary>
/// The switch between Dampf's two looks (see <see cref="DampfLook"/>): a picture of the window as it looked is laid over
/// it (<see cref="Hold"/>), the look changes underneath, and a wave grows out of the little locomotive in the header
/// (<see cref="Play"/>): a wall of steam with a glowing front, throwing off glints, and behind it the new look. The old
/// one darkens a little as the wave comes. About two seconds; nothing can be clicked away meanwhile (the window under
/// it works as always).
/// </summary>
public sealed class LookSwitch : Control
{
    private const int Steps = 24;

    private RenderTargetBitmap? _before;
    private Point _from;
    private double _t = -1;
    private Billow[] _billows = [];
    private Glint[] _glints = [];
    private IBrush[] _steam = [];
    private IBrush[] _glint = [];
    private Color _accent;

    public LookSwitch()
    {
        IsHitTestVisible = false;
    }

    /// <summary>Whether the old look is on screen (held, or the wave is going).</summary>
    public bool IsPlaying => _before != null;

    /// <summary>How far the wave is, 0 to 1 (-1: nothing on).</summary>
    public double Progress => _t;

    /// <summary>The picture of the old look (for the checks).</summary>
    internal RenderTargetBitmap? Picture => _before;

    /// <summary>
    /// Takes a picture of <paramref name="what"/> as it looks now and lays it over the window, before the look changes.
    /// False when there is nothing to take a picture of (not on screen): then the look just changes.
    /// </summary>
    public bool Hold(Visual what) => Hold(what, null);

    /// <param name="scale">The screen's scaling to take the picture at (the checks try 150%); null: the window's.</param>
    internal bool Hold(Visual what, double? scale)
    {
        Release();
        var size = what.Bounds.Size;
        if (size.Width < 1 || size.Height < 1 || !what.IsEffectivelyVisible || TopLevel.GetTopLevel(this) is not { } top)
        {
            return false;
        }

        double s = scale ?? top.RenderScaling;

        // In a picture at more than 100% (a high-DPI screen), Avalonia draws what is inside an element with a shadow, or
        // inside a half see-through one, out of place (it counts the screen's scaling twice there): the game's icon left
        // its frame, the hidden-mode badge (which pulses) its text. So the picture is taken without shadows, and with
        // such containers solid; for that moment only (nothing on screen changes meanwhile). Half see-through text and
        // pictures (with nothing inside them) stay as they are.
        var overridden = new List<IDisposable?>();
        foreach (var visual in what.GetSelfAndVisualDescendants())
        {
            if (visual is Border { BoxShadow.Count: > 0 } border)
            {
                overridden.Add(border.SetValue(Border.BoxShadowProperty, default, BindingPriority.Animation));
            }
            else if (visual is ContentPresenter { BoxShadow.Count: > 0 } presenter)
            {
                overridden.Add(presenter.SetValue(ContentPresenter.BoxShadowProperty, default, BindingPriority.Animation));
            }

            if (visual.Opacity is > 0 and < 1 && visual.GetVisualChildren().Any())
            {
                overridden.Add(visual.SetValue(Visual.OpacityProperty, 1d, BindingPriority.Animation));
            }
        }

        try
        {
            var picture = new RenderTargetBitmap(new PixelSize((int)Math.Ceiling(size.Width * s), (int)Math.Ceiling(size.Height * s)), new Vector(96 * s, 96 * s));
            picture.Render(what);
            _before = picture;
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            return false; // no picture (a system without one): no wave, only the new look
        }
        finally
        {
            foreach (var value in overridden)
            {
                value?.Dispose(); // the shadows and see-through back
            }
        }

        _t = 0;
        InvalidateVisual();
        return true;
    }

    /// <summary>
    /// The wave, from <paramref name="from"/> (in this control), to hidden mode's look (<paramref name="toSecret"/>:
    /// violet glow and starry glints) or back to the normal one (brass glow and sparks).
    /// </summary>
    public void Play(Point from, bool toSecret, double seconds = 1.9)
    {
        if (_before == null)
        {
            return;
        }

        _from = from;
        _accent = DampfLook.Accent(toSecret);
        var steam = toSecret ? Color.Parse("#eee6ff") : Color.Parse("#f4f1ea");
        _steam = Enumerable.Range(0, Steps).Select(i => (IBrush)new RadialGradientBrush
        {
            Opacity = (double)i / (Steps - 1),
            GradientOrigin = new RelativePoint(0.42, 0.4, RelativeUnit.Relative),
            GradientStops =
            {
                new GradientStop(Color.FromArgb(235, steam.R, steam.G, steam.B), 0),
                new GradientStop(Color.FromArgb(150, steam.R, steam.G, steam.B), 0.45),
                new GradientStop(Color.FromArgb(45, steam.R, steam.G, steam.B), 0.78),
                new GradientStop(Color.FromArgb(0, steam.R, steam.G, steam.B), 1),
            },
        }.ToImmutable()).ToArray();
        var spark = toSecret ? Color.Parse("#f3ecff") : Color.Parse("#ffe2a0");
        _glint = Enumerable.Range(0, Steps).Select(i => (IBrush)new ImmutableSolidColorBrush(spark, (double)i / (Steps - 1))).ToArray();

        // Only the directions that reach the window (from the header, about a quarter of the circle) get steam.
        var size = Bounds.Size;
        double[] corners = [Angle(0, 0), Angle(size.Width, 0), Angle(0, size.Height), Angle(size.Width, size.Height)];
        double start = corners.Min() - 0.25, end = corners.Max() + 0.25;
        var random = new Random(toSecret ? 13 : 31);
        _billows = Enumerable.Range(0, 54).Select(i => new Billow(
            start + ((end - start) * (i + random.NextDouble()) / 54),
            0.7 + (random.NextDouble() * 0.6),
            random.NextDouble() * Math.Tau,
            0.75 + (random.NextDouble() * 0.5))).ToArray();
        _glints = Enumerable.Range(0, toSecret ? 90 : 70).Select(_ => new Glint(
            start + ((end - start) * random.NextDouble()),
            0.04 + (random.NextDouble() * 0.7),
            0.28 + (random.NextDouble() * 0.35),
            20 + (random.NextDouble() * 110),
            1.4 + (random.NextDouble() * 2.6),
            random.NextDouble() * Math.Tau)).ToArray();
        double drawn = -1;
        Juice.Animate(this, "switch", seconds, t =>
        {
            // The whole window is drawn again, with a wall of steam: about 80 times a second is as smooth as it gets, and
            // a third of the work on a 240 Hz screen.
            if (t > 0 && t < 1 && (t - drawn) * seconds < 0.0115)
            {
                return;
            }

            _t = drawn = t;
            InvalidateVisual();
        }, done: Release);

        double Angle(double x, double y) => Math.Atan2(y - from.Y, x - from.X);
    }

    /// <summary>Takes the old look away (the wave is over, or did not come).</summary>
    public void Release()
    {
        _before?.Dispose();
        _before = null;
        _t = -1;
        InvalidateVisual();
    }

    public override void Render(DrawingContext context)
    {
        if (_before is not { } before || _t < 0)
        {
            return;
        }

        var bounds = new Rect(Bounds.Size);
        double reach = Farthest(bounds, _from) + 110;
        double t = _t;
        double front = reach * InOut(Math.Clamp(t / 0.8, 0, 1));
        double fade = 1 - Smooth((t - 0.74) / 0.26);

        // The old look, outside the wave, darkening a little just ahead of it.
        if (front < reach)
        {
            var wave = new EllipseGeometry(new Rect(_from.X - front, _from.Y - front, 2 * front, 2 * front));
            using (context.PushGeometryClip(new CombinedGeometry(GeometryCombineMode.Exclude, new RectangleGeometry(bounds), wave)))
            {
                DrawPicture(context, before, bounds);
                if (front > 2)
                {
                    double shade = front + 160;
                    context.DrawEllipse(Ring(front / shade, front / shade, Color.FromArgb(110, 0, 0, 0), 0), null, _from, shade, shade);
                }
            }
        }

        if (fade <= 0)
        {
            return;
        }

        // The glow on the wave's front, and a thin bright edge.
        if (front > 2)
        {
            double width = 60 + (90 * front / reach), outer = front + (width * 0.4);
            context.DrawEllipse(Ring(Math.Max(0, front - width) / outer, front / outer, Color.FromArgb((byte)(150 * fade), _accent.R, _accent.G, _accent.B), 0), null, _from, outer, outer);
            context.DrawEllipse(null, new Pen(new ImmutableSolidColorBrush(Color.FromArgb((byte)(200 * fade), 255, 255, 255)), 1.6), _from, front, front);
        }

        // The wall of steam riding on the front.
        foreach (var b in _billows)
        {
            double r = (26 + (0.075 * front)) * b.Size * (0.85 + (0.15 * Math.Sin((t * 9) + b.Phase)));
            double at = front - (r * 0.3);
            double angle = b.Angle + (0.012 * Math.Sin((t * 6) + b.Phase));
            var centre = new Point(_from.X + (at * Math.Cos(angle)), _from.Y + (at * Math.Sin(angle)));
            if (at <= 0 || !bounds.Inflate(r).Contains(centre))
            {
                continue;
            }

            double alpha = 0.62 * b.Strength * fade * Math.Min(1, front / 120);
            int step = (int)Math.Round(Math.Clamp(alpha, 0, 1) * (Steps - 1));
            if (step > 0)
            {
                context.DrawEllipse(_steam[step], null, centre, r, r);
            }
        }

        // Glints the wave throws off: little four-pointed stars (or sparks) that twinkle and drift out.
        foreach (var g in _glints)
        {
            double age = (t - g.Born) / g.Life;
            if (age is <= 0 or >= 1)
            {
                continue;
            }

            double from = reach * InOut(Math.Clamp(g.Born / 0.8, 0, 1));
            double at = from + (g.Drift * Juice.CubicOut(age));
            var centre = new Point(_from.X + (at * Math.Cos(g.Angle)), _from.Y + (at * Math.Sin(g.Angle)));
            if (!bounds.Contains(centre))
            {
                continue;
            }

            double alpha = Math.Sin(Math.PI * age) * (0.65 + (0.35 * Math.Sin((age * 38) + g.Phase)));
            int step = (int)Math.Round(Math.Clamp(alpha, 0, 1) * (Steps - 1));
            if (step <= 0)
            {
                continue;
            }

            var brush = _glint[step];
            double s = g.Size * (0.8 + (0.4 * Math.Sin(age * Math.PI)));
            context.DrawEllipse(brush, null, centre, s * 3.2, s * 0.45);
            context.DrawEllipse(brush, null, centre, s * 0.45, s * 3.2);
            context.DrawEllipse(brush, null, centre, s * 0.9, s * 0.9);
        }

        // A flash at the locomotive as it lets go.
        if (t < 0.22)
        {
            double f = t / 0.22, r = 30 + (260 * Juice.CubicOut(f));
            context.DrawEllipse(Ring(0, 0, Color.FromArgb((byte)(200 * (1 - f)), 255, 255, 255), 0), null, _from, r, r);
        }
    }

    /// <summary>
    /// Draws all of <paramref name="picture"/> into <paramref name="into"/>. The part of a picture to draw is counted in
    /// its pixels when it is drawn, while its Size is in the window's units: for a picture taken at 150% (a high-DPI
    /// screen) that would be only two thirds of it, stretched over the window (the old look zoomed in, and out of place).
    /// </summary>
    internal static void DrawPicture(DrawingContext context, Bitmap picture, Rect into)
        => context.DrawImage(picture, new Rect(0, 0, picture.PixelSize.Width, picture.PixelSize.Height), into);

    /// <summary>
    /// A round glow: clear inside <paramref name="inner"/>, <paramref name="color"/> at <paramref name="peak"/> (both
    /// as fractions of the radius), clear again at the edge (or, with <paramref name="edge"/>, that much of the colour).
    /// </summary>
    private static IBrush Ring(double inner, double peak, Color color, double edge)
    {
        inner = Math.Clamp(inner, 0, 1);
        peak = Math.Clamp(Math.Max(peak, inner), 0, 1);
        var clear = Color.FromArgb(0, color.R, color.G, color.B);
        return new RadialGradientBrush
        {
            GradientStops =
            {
                new GradientStop(inner > 0 ? clear : color, 0),
                new GradientStop(inner > 0 ? clear : color, inner),
                new GradientStop(color, peak),
                new GradientStop(Color.FromArgb((byte)(color.A * edge), color.R, color.G, color.B), 1),
            },
        };
    }

    private static double Farthest(Rect bounds, Point from)
        => new[] { bounds.TopLeft, bounds.TopRight, bounds.BottomLeft, bounds.BottomRight }.Max(c => Math.Sqrt(((c.X - from.X) * (c.X - from.X)) + ((c.Y - from.Y) * (c.Y - from.Y))));

    /// <summary>Gathering, quick, settling.</summary>
    private static double InOut(double x) => x < 0.5 ? 2 * x * x : 1 - (Math.Pow((-2 * x) + 2, 2) / 2);

    private static double Smooth(double x)
    {
        x = Math.Clamp(x, 0, 1);
        return x * x * (3 - (2 * x));
    }

    private readonly record struct Billow(double Angle, double Size, double Phase, double Strength);

    private readonly record struct Glint(double Angle, double Born, double Life, double Drift, double Size, double Phase);
}
