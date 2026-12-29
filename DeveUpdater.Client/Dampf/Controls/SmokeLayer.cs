using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.VisualTree;

namespace DeveUpdater.Client.Dampf.Controls;

/// <summary>What kind of puff: how it looks and moves.</summary>
public enum PuffKind
{
    /// <summary>White steam from a vent, a whistle or a drain cock: quick, rises, gone in a second or two.</summary>
    Steam,

    /// <summary>Grey smoke from a chimney: bigger, slower, drifts with the wind.</summary>
    Smoke,

    /// <summary>A big faint cloud drifting through the window.</summary>
    Cloud,

    /// <summary>A spark from the firebox: tiny, bright, flies off and falls.</summary>
    Spark,
}

/// <summary>
/// Steam and smoke over the whole window: puffs that grow, rise, drift with the wind and fade. It lies on top of
/// everything and lets every click through. Pipes, the locomotive and buttons add puffs (<see cref="Emit"/>); big faint
/// clouds drift through on their own (<see cref="Ambient"/>). One per window: found with <see cref="Of"/>.
/// </summary>
public sealed class SmokeLayer : Control
{
    private struct Puff
    {
        public double X, Y, Vx, Vy, Radius, Grow, Age, Life, Alpha;
        public PuffKind Kind;
        public byte Shade;
    }

    private const int MaxPuffs = 420;
    private static readonly int Shades = 4;

    private readonly List<Puff> _puffs = [];
    private readonly Random _random = new();
    private IBrush[]? _steam, _smoke, _cloud, _spark;
    private bool _frameRequested;
    private TimeSpan? _last;
    private double _untilCloud = 1.5;

    public SmokeLayer()
    {
        IsHitTestVisible = false;
        ClipToBounds = true;
    }

    /// <summary>Whether puffs are made and drawn at all (the "Smoke and steam" setting).</summary>
    public bool IsOn { get; set; } = true;

    /// <summary>Whether big faint clouds drift through the window by themselves.</summary>
    public bool Ambient { get; set; } = true;

    /// <summary>Horizontal wind in pixels per second (to the right).</summary>
    public double Wind { get; set; } = 14;

    /// <summary>When false, the layer only moves on <see cref="Step"/> (tests take pictures of exact moments).</summary>
    public bool Animate { get; set; } = true;

    /// <summary>How many puffs are in the air.</summary>
    public int Count => _puffs.Count;

    /// <summary>The smoke layer of the window <paramref name="visual"/> is in, or null.</summary>
    public static SmokeLayer? Of(Visual visual)
        => TopLevel.GetTopLevel(visual) is { } top ? top.GetVisualDescendants().OfType<SmokeLayer>().FirstOrDefault() : null;

    /// <summary>
    /// Adds puffs at <paramref name="at"/> on <paramref name="from"/> (in its own coordinates), blowing towards
    /// <paramref name="direction"/> (pixels per second; up by default).
    /// </summary>
    /// <param name="strength">About how many puffs, and how big (1 = one ordinary puff).</param>
    public static void Emit(Visual from, Point at, PuffKind kind, double strength = 1, Vector? direction = null)
    {
        if (Of(from) is { } layer && from.TranslatePoint(at, layer) is { } point)
        {
            layer.Add(point, kind, strength, direction);
        }
    }

    /// <summary>Adds puffs at <paramref name="point"/> (in this layer's coordinates).</summary>
    public void Add(Point point, PuffKind kind, double strength = 1, Vector? direction = null)
    {
        if (!IsOn)
        {
            return;
        }

        int count = Math.Max(1, (int)Math.Round(strength * (kind is PuffKind.Steam or PuffKind.Spark ? 3 : 2)));
        var dir = direction ?? new Vector(0, kind == PuffKind.Steam ? -60 : -34);
        for (int i = 0; i < count && _puffs.Count < MaxPuffs; i++)
        {
            double spread = kind == PuffKind.Spark ? 0.9 : kind == PuffKind.Steam ? 0.35 : 0.22;
            var v = new Vector(dir.X + (dir.Length * spread * (_random.NextDouble() - 0.5) * 2), dir.Y + (dir.Length * spread * (_random.NextDouble() - 0.5) * 2));
            _puffs.Add(kind switch
            {
                PuffKind.Steam => new Puff
                {
                    X = point.X, Y = point.Y, Vx = v.X, Vy = v.Y, Kind = kind,
                    Radius = (4 + (_random.NextDouble() * 5)) * Math.Sqrt(strength), Grow = 26 + (_random.NextDouble() * 22),
                    Life = 1.1 + (_random.NextDouble() * 1.1), Alpha = 0.32 + (_random.NextDouble() * 0.18), Shade = (byte)_random.Next(Shades),
                },
                PuffKind.Spark => new Puff
                {
                    X = point.X, Y = point.Y, Vx = v.X * 1.6, Vy = v.Y * 1.6, Kind = kind,
                    Radius = 1.4 + (_random.NextDouble() * 1.6), Grow = -1.2,
                    Life = 0.35 + (_random.NextDouble() * 0.45), Alpha = 1, Shade = (byte)_random.Next(Shades),
                },
                PuffKind.Smoke => new Puff
                {
                    X = point.X, Y = point.Y, Vx = v.X, Vy = v.Y, Kind = kind,
                    Radius = (6 + (_random.NextDouble() * 6)) * Math.Sqrt(strength), Grow = 16 + (_random.NextDouble() * 14),
                    Life = 2.4 + (_random.NextDouble() * 1.8), Alpha = 0.38 + (_random.NextDouble() * 0.17), Shade = (byte)_random.Next(Shades),
                },
                _ => new Puff
                {
                    X = point.X, Y = point.Y, Vx = v.X, Vy = v.Y, Kind = kind,
                    Radius = 110 + (_random.NextDouble() * 140), Grow = 4 + (_random.NextDouble() * 6),
                    Life = 16 + (_random.NextDouble() * 10), Alpha = 0.05 + (_random.NextDouble() * 0.05), Shade = (byte)_random.Next(Shades),
                },
            });
        }

        RequestFrame();
    }

    /// <summary>Moves everything on by <paramref name="seconds"/>.</summary>
    public void Step(double seconds)
    {
        seconds = Math.Clamp(seconds, 0, 0.1); // after a pause (minimised), carry on rather than jump
        if (IsOn && Ambient && Bounds.Width > 0)
        {
            _untilCloud -= seconds;
            if (_untilCloud <= 0)
            {
                _untilCloud = 5 + (_random.NextDouble() * 7);
                double y = Bounds.Height * (0.15 + (_random.NextDouble() * 0.75));
                Add(new Point(-160, y), PuffKind.Cloud, 1, new Vector(22 + (_random.NextDouble() * 22), (_random.NextDouble() - 0.5) * 6));
            }
        }

        for (int i = _puffs.Count - 1; i >= 0; i--)
        {
            var p = _puffs[i];
            p.Age += seconds;
            if (p.Age >= p.Life || p.X - p.Radius > Bounds.Width + 50 || p.Y + p.Radius < -80 || p.Y - p.Radius > Bounds.Height + 20)
            {
                _puffs.RemoveAt(i);
                continue;
            }

            if (p.Kind == PuffKind.Spark)
            {
                p.Vy += 520 * seconds; // sparks fall
                p.X += p.Vx * seconds;
                p.Y += p.Vy * seconds;
                p.Radius = Math.Max(0.4, p.Radius + (p.Grow * seconds));
                _puffs[i] = p;
                continue;
            }

            double drag = p.Kind == PuffKind.Cloud ? 0 : p.Kind == PuffKind.Steam ? 1.6 : 0.7;
            p.Vx += ((Wind * (p.Kind == PuffKind.Cloud ? 0 : 1)) - p.Vx) * Math.Min(1, drag * seconds * 0.6);
            p.Vy *= 1 - Math.Min(0.9, drag * seconds * 0.5);
            p.Vy -= (p.Kind == PuffKind.Steam ? 14 : p.Kind == PuffKind.Smoke ? 9 : 0) * seconds; // warm: it rises
            p.X += p.Vx * seconds;
            p.Y += p.Vy * seconds;
            p.Radius += p.Grow * seconds * (1 - (p.Age / p.Life * 0.6));
            _puffs[i] = p;
        }

        InvalidateVisual();
    }

    public override void Render(DrawingContext context)
    {
        if (!IsOn)
        {
            return;
        }

        _steam ??= Brushes(Color.FromRgb(0xf4, 0xf7, 0xfa), Color.FromRgb(0xdc, 0xe3, 0xea));
        _smoke ??= Brushes(Color.FromRgb(0x9a, 0xa1, 0xab), Color.FromRgb(0x5e, 0x65, 0x6f));
        _cloud ??= Brushes(Color.FromRgb(0xe8, 0xee, 0xf4), Color.FromRgb(0xb8, 0xc2, 0xce));
        _spark ??= Brushes(Color.FromRgb(0xff, 0xf1, 0x9c), Color.FromRgb(0xff, 0x8a, 0x2a));
        foreach (var p in _puffs)
        {
            double t = p.Age / p.Life;
            if (p.Kind == PuffKind.Spark)
            {
                using (context.PushOpacity(Math.Clamp(1 - t, 0, 1)))
                {
                    context.DrawEllipse(_spark[p.Shade], null, new Point(p.X, p.Y), p.Radius * 2.2, p.Radius * 2.2);
                }

                continue;
            }

            double alpha = p.Kind == PuffKind.Cloud
                ? p.Alpha * Math.Min(1, t / 0.2) * Math.Min(1, (1 - t) / 0.3)
                : p.Alpha * Math.Min(1, t / 0.12) * Math.Pow(1 - t, 1.4);
            if (alpha < 0.004)
            {
                continue;
            }

            var brushes = p.Kind switch { PuffKind.Steam => _steam, PuffKind.Smoke => _smoke, _ => _cloud };
            using (context.PushOpacity(alpha))
            {
                context.DrawEllipse(brushes[p.Shade], null, new Point(p.X, p.Y), p.Radius, p.Radius);
            }
        }
    }

    /// <summary>Soft round puffs from <paramref name="light"/> to <paramref name="dark"/>, solid in the middle and gone at the edge.</summary>
    private static IBrush[] Brushes(Color light, Color dark)
    {
        var brushes = new IBrush[Shades];
        for (int i = 0; i < Shades; i++)
        {
            double mix = (double)i / (Shades - 1);
            var c = Color.FromRgb((byte)(light.R + ((dark.R - light.R) * mix)), (byte)(light.G + ((dark.G - light.G) * mix)), (byte)(light.B + ((dark.B - light.B) * mix)));
            brushes[i] = new RadialGradientBrush
            {
                GradientOrigin = new RelativePoint(0.42, 0.38, RelativeUnit.Relative),
                GradientStops =
                {
                    new GradientStop(Color.FromArgb(215, c.R, c.G, c.B), 0),
                    new GradientStop(Color.FromArgb(120, c.R, c.G, c.B), 0.4),
                    new GradientStop(Color.FromArgb(40, c.R, c.G, c.B), 0.75),
                    new GradientStop(Color.FromArgb(0, c.R, c.G, c.B), 1),
                },
            }.ToImmutable();
        }

        return brushes;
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
        if (!Animate || TopLevel.GetTopLevel(this) is not { } top)
        {
            _last = null;
            return;
        }

        double seconds = _last is { } last ? (time - last).TotalSeconds : 1 / 60.0;
        _last = time;
        if (top is Window { WindowState: WindowState.Minimized } || !top.IsVisible)
        {
            _last = null;
            DispatcherLater(top);
            return;
        }

        Step(seconds);
        if (_puffs.Count > 0 || (IsOn && Ambient))
        {
            RequestFrame();
        }
        else
        {
            _last = null;
        }
    }

    /// <summary>While the window is minimised or hidden: look again in a second instead of drawing every frame.</summary>
    private void DispatcherLater(TopLevel top)
        => Avalonia.Threading.DispatcherTimer.RunOnce(() => { if (TopLevel.GetTopLevel(this) == top) { RequestFrame(); } }, TimeSpan.FromSeconds(1));
}
