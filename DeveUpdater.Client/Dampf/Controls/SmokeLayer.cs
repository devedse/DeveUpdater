using System.Runtime.CompilerServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.Immutable;
using Avalonia.Rendering.Composition;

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
/// <remarks>
/// The puffs live and are drawn on the render thread (a composition visual, <see cref="Steamworks"/>), at the screen's
/// own refresh rate (up to about 80 a second): whatever the window's own thread is busy with (a progress report, a layout), the smoke keeps
/// moving smoothly. This control only sends it messages: "puff here", the settings, and (in tests) "move on by".
/// </remarks>
public sealed class SmokeLayer : Control
{
    private static readonly ConditionalWeakTable<TopLevel, SmokeLayer> Layers = new();

    private CompositionCustomVisual? _visual;
    private bool _isOn = true, _ambient = true, _animate = true, _steaming = true;
    private double _wind = 14;

    public SmokeLayer()
    {
        IsHitTestVisible = false;
        ClipToBounds = true;
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == DampfLook.SecretProperty)
        {
            SendSettings(); // hidden mode: lavender steam and violet sparks
        }
    }

    /// <summary>Whether puffs are made and drawn at all (the "Smoke and steam" setting).</summary>
    public bool IsOn
    {
        get => _isOn;
        set
        {
            _isOn = value;
            SendSettings();
        }
    }

    /// <summary>
    /// Whether there is steam now. Dampf steams at start-up (the station, the train leaving, the first moments with the
    /// games); after that the window stays clear: no new puffs and no clouds drifting through (what is still there drifts
    /// off), except the little train in the status bar, which puffs while it works.
    /// </summary>
    public bool Steaming
    {
        get => _steaming;
        set
        {
            _steaming = value;
            SendSettings();
        }
    }

    /// <summary>Whether big faint clouds drift through the window by themselves (while <see cref="Steaming"/>).</summary>
    public bool Ambient
    {
        get => _ambient;
        set
        {
            _ambient = value;
            SendSettings();
        }
    }

    /// <summary>Horizontal wind in pixels per second (to the right).</summary>
    public double Wind
    {
        get => _wind;
        set
        {
            _wind = value;
            SendSettings();
        }
    }

    /// <summary>When false, the smoke only moves on <see cref="Step"/> (tests take pictures of exact moments).</summary>
    public bool Animate
    {
        get => _animate;
        set
        {
            _animate = value;
            SendSettings();
        }
    }

    /// <summary>The smoke layer of the window <paramref name="visual"/> is in, or null.</summary>
    public static SmokeLayer? Of(Visual visual)
        => TopLevel.GetTopLevel(visual) is { } top && Layers.TryGetValue(top, out var layer) ? layer : null;

    /// <summary>
    /// Adds puffs at <paramref name="at"/> on <paramref name="from"/> (in its own coordinates), blowing towards
    /// <paramref name="direction"/> (pixels per second; up by default).
    /// </summary>
    /// <param name="strength">About how many puffs, and how big (1 = one ordinary puff).</param>
    /// <param name="always">Also after start-up (when <see cref="Steaming"/> is over): the status bar's little train.</param>
    public static void Emit(Visual from, Point at, PuffKind kind, double strength = 1, Vector? direction = null, bool always = false)
    {
        if (Of(from) is { } layer && from.TranslatePoint(at, layer) is { } point)
        {
            layer.Add(point, kind, strength, direction, always);
        }
    }

    /// <summary>How many times puffs were let through (for tests).</summary>
    internal int Puffed { get; private set; }

    /// <summary>Adds puffs at <paramref name="point"/> (in this layer's coordinates).</summary>
    /// <param name="always">Also after start-up (when <see cref="Steaming"/> is over).</param>
    public void Add(Point point, PuffKind kind, double strength = 1, Vector? direction = null, bool always = false)
    {
        if (_isOn && (_steaming || always))
        {
            Puffed++;
            _visual?.SendHandlerMessage(new Steamworks.Puffs(point, kind, strength, direction));
        }
    }

    /// <summary>Moves the smoke on by <paramref name="seconds"/> (for <see cref="Animate"/> off).</summary>
    public void Step(double seconds) => _visual?.SendHandlerMessage(new Steamworks.MoveOn(seconds));

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        if (TopLevel.GetTopLevel(this) is { } top)
        {
            Layers.AddOrUpdate(top, this);
        }

        if (ElementComposition.GetElementVisual(this)?.Compositor is { } compositor)
        {
            _visual = compositor.CreateCustomVisual(new Steamworks());
            _visual.ClipToBounds = true;
            ElementComposition.SetElementChildVisual(this, _visual);
            _visual.Size = new Vector(Bounds.Width, Bounds.Height);
            SendSettings();
        }
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        if (e.RootVisual is TopLevel top && Layers.TryGetValue(top, out var layer) && layer == this)
        {
            Layers.Remove(top);
        }

        ElementComposition.SetElementChildVisual(this, null);
        _visual = null;
    }

    protected override void OnSizeChanged(SizeChangedEventArgs e)
    {
        base.OnSizeChanged(e);
        if (_visual != null)
        {
            _visual.Size = new Vector(e.NewSize.Width, e.NewSize.Height);
        }
    }

    private void SendSettings() => _visual?.SendHandlerMessage(new Steamworks.Settings(_isOn, _ambient && _steaming, _wind, _animate, DampfLook.IsSecret(this)));

    /// <summary>The smoke itself, on the render thread: every puff, moved and drawn as the screen refreshes.</summary>
    private sealed class Steamworks : CompositionCustomVisualHandler
    {
        public sealed record Puffs(Point At, PuffKind Kind, double Strength, Vector? Direction);

        public sealed record Settings(bool IsOn, bool Ambient, double Wind, bool Animate, bool Secret);

        public sealed record MoveOn(double Seconds);

        private struct Puff
        {
            public double X, Y, Vx, Vy, Radius, Grow, Age, Life, Alpha;
            public PuffKind Kind;
            public byte Shade;
        }

        private const int MaxPuffs = 420, Shades = 4, AlphaSteps = 48;

        /// <summary>Soft round puffs per kind, shade and how see-through (drawn without a layer per puff).</summary>
        private static readonly IImmutableBrush[][][] Brushes =
        [
            Make(Color.FromRgb(0xf4, 0xf7, 0xfa), Color.FromRgb(0xdc, 0xe3, 0xea)),
            Make(Color.FromRgb(0x9a, 0xa1, 0xab), Color.FromRgb(0x5e, 0x65, 0x6f)),
            Make(Color.FromRgb(0xe8, 0xee, 0xf4), Color.FromRgb(0xb8, 0xc2, 0xce)),
            Make(Color.FromRgb(0xff, 0xf1, 0x9c), Color.FromRgb(0xff, 0x8a, 0x2a)),
        ];

        /// <summary>The same in hidden mode: steam with a touch of lavender, and violet sparks.</summary>
        private static readonly IImmutableBrush[][][] SecretBrushes =
        [
            Make(Color.FromRgb(0xf6, 0xf2, 0xff), Color.FromRgb(0xdf, 0xd5, 0xf2)),
            Make(Color.FromRgb(0xa3, 0x9a, 0xb8), Color.FromRgb(0x63, 0x5a, 0x7a)),
            Make(Color.FromRgb(0xee, 0xe8, 0xfa), Color.FromRgb(0xc2, 0xb6, 0xdc)),
            Make(Color.FromRgb(0xf6, 0xe8, 0xff), Color.FromRgb(0xb0, 0x7c, 0xff)),
        ];

        private readonly List<Puff> _puffs = [];
        private readonly Random _random = new();
        private readonly FrameClock _clock = new();
        private bool _isOn = true, _ambient = true, _animate = true, _running, _secret;
        private double _wind = 14, _untilCloud = 1.5;

        /// <summary>
        /// Smoke moves at most about 80 times a second: it is soft and slow, and on a 240 Hz screen drawing it for every
        /// refresh is three times the work for the same picture.
        /// </summary>
        private static readonly TimeSpan Shortest = TimeSpan.FromMilliseconds(11.5);

        private TimeSpan _moved;
        private Rect _area;

        public override void OnMessage(object message)
        {
            switch (message)
            {
                case Puffs p:
                    Add(p.At, p.Kind, p.Strength, p.Direction);
                    break;
                case Settings s:
                    (_isOn, _ambient, _wind, _animate, _secret) = (s.IsOn, s.Ambient, s.Wind, s.Animate, s.Secret);
                    Invalidate();
                    if (!_isOn)
                    {
                        _puffs.Clear();
                        Invalidate();
                    }

                    break;
                case MoveOn m:
                    Move(m.Seconds);
                    Invalidate();
                    break;
            }

            Run();
        }

        public override void OnAnimationFrameUpdate()
        {
            _running = false;
            if (!_animate)
            {
                _clock.Reset();
                return;
            }

            if (CompositionNow - _moved >= Shortest || CompositionNow < _moved)
            {
                _moved = CompositionNow;
                Move(_clock.Tick(CompositionNow));
                Redraw();
            }

            Run();
        }

        /// <summary>
        /// Draws again only where there is smoke, or was: a puff from the status bar's little train (which puffs as long
        /// as a game downloads) does not draw the whole window again.
        /// </summary>
        private void Redraw()
        {
            var area = default(Rect);
            foreach (var p in _puffs)
            {
                double r = Reach(p) + 2;
                var puff = new Rect(p.X - r, p.Y - r, 2 * r, 2 * r);
                area = area == default ? puff : area.Union(puff);
            }

            if (_area != default)
            {
                Invalidate(_area);
            }

            if (area != default && area != _area)
            {
                Invalidate(area);
            }

            _area = area;
        }

        /// <summary>How far a puff is drawn from its middle.</summary>
        private static double Reach(in Puff p) => p.Kind == PuffKind.Spark ? p.Radius * 2.2 : p.Radius;

        /// <summary>Asks for the next frame while there is something to move.</summary>
        private void Run()
        {
            if (_running || !_animate || !_isOn || (_puffs.Count == 0 && !_ambient))
            {
                if (_puffs.Count == 0 && !_ambient)
                {
                    _clock.Reset();
                }

                return;
            }

            _running = true;
            RegisterForNextAnimationFrameUpdate();
        }

        private void Add(Point point, PuffKind kind, double strength, Vector? direction)
        {
            if (!_isOn)
            {
                return;
            }

            int count = Math.Max(1, (int)Math.Round(strength * (kind is PuffKind.Steam or PuffKind.Spark ? 3 : 2)));
            var dir = direction ?? new Vector(0, kind == PuffKind.Steam ? -60 : -34);
            for (int i = 0; i < count && _puffs.Count < MaxPuffs; i++)
            {
                double spread = kind == PuffKind.Spark ? 0.9 : kind == PuffKind.Steam ? 0.35 : 0.22;
                var v = new Vector(dir.X + (dir.Length * spread * (_random.NextDouble() - 0.5) * 2), dir.Y + (dir.Length * spread * (_random.NextDouble() - 0.5) * 2));
                byte shade = (byte)_random.Next(Shades);
                _puffs.Add(kind switch
                {
                    PuffKind.Steam => new Puff
                    {
                        X = point.X, Y = point.Y, Vx = v.X, Vy = v.Y, Kind = kind, Shade = shade,
                        Radius = (4 + (_random.NextDouble() * 5)) * Math.Sqrt(strength), Grow = 26 + (_random.NextDouble() * 22),
                        Life = 1.1 + (_random.NextDouble() * 1.1), Alpha = 0.32 + (_random.NextDouble() * 0.18),
                    },
                    PuffKind.Spark => new Puff
                    {
                        X = point.X, Y = point.Y, Vx = v.X * 1.6, Vy = v.Y * 1.6, Kind = kind, Shade = shade,
                        Radius = 1.4 + (_random.NextDouble() * 1.6), Grow = -1.2,
                        Life = 0.35 + (_random.NextDouble() * 0.45), Alpha = 1,
                    },
                    PuffKind.Smoke => new Puff
                    {
                        X = point.X, Y = point.Y, Vx = v.X, Vy = v.Y, Kind = kind, Shade = shade,
                        Radius = (6 + (_random.NextDouble() * 6)) * Math.Sqrt(strength), Grow = 16 + (_random.NextDouble() * 14),
                        Life = 2.4 + (_random.NextDouble() * 1.8), Alpha = 0.38 + (_random.NextDouble() * 0.17),
                    },
                    _ => new Puff
                    {
                        X = point.X, Y = point.Y, Vx = v.X, Vy = v.Y, Kind = kind, Shade = shade,
                        Radius = 110 + (_random.NextDouble() * 140), Grow = 4 + (_random.NextDouble() * 6),
                        Life = 16 + (_random.NextDouble() * 10), Alpha = 0.05 + (_random.NextDouble() * 0.05),
                    },
                });
            }
        }

        private void Move(double seconds)
        {
            seconds = Math.Clamp(seconds, 0, FrameClock.Longest);
            var size = EffectiveSize;
            if (_isOn && _ambient && size.X > 0)
            {
                _untilCloud -= seconds;
                if (_untilCloud <= 0)
                {
                    _untilCloud = 5 + (_random.NextDouble() * 7);
                    double y = size.Y * (0.15 + (_random.NextDouble() * 0.75));
                    Add(new Point(-160, y), PuffKind.Cloud, 1, new Vector(22 + (_random.NextDouble() * 22), (_random.NextDouble() - 0.5) * 6));
                }
            }

            for (int i = _puffs.Count - 1; i >= 0; i--)
            {
                var p = _puffs[i];
                p.Age += seconds;
                if (p.Age >= p.Life || p.X - p.Radius > size.X + 50 || p.Y + p.Radius < -80 || p.Y - p.Radius > size.Y + 20)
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
                p.Vx += ((_wind * (p.Kind == PuffKind.Cloud ? 0 : 1)) - p.Vx) * Math.Min(1, drag * seconds * 0.6);
                p.Vy *= 1 - Math.Min(0.9, drag * seconds * 0.5);
                p.Vy -= (p.Kind == PuffKind.Steam ? 14 : p.Kind == PuffKind.Smoke ? 9 : 0) * seconds; // warm: it rises
                p.X += p.Vx * seconds;
                p.Y += p.Vy * seconds;
                p.Radius += p.Grow * seconds * (1 - (p.Age / p.Life * 0.6));
                _puffs[i] = p;
            }
        }

        public override void OnRender(ImmediateDrawingContext context)
        {
            if (!_isOn)
            {
                return;
            }

            var brushes = _secret ? SecretBrushes : Brushes;
            foreach (var p in _puffs)
            {
                double t = p.Age / p.Life;
                double alpha = p.Kind switch
                {
                    PuffKind.Spark => 1 - t,
                    PuffKind.Cloud => p.Alpha * Math.Min(1, t / 0.2) * Math.Min(1, (1 - t) / 0.3),
                    _ => p.Alpha * Math.Min(1, t / 0.12) * Math.Pow(1 - t, 1.4),
                };
                int step = (int)Math.Round(Math.Clamp(alpha, 0, 1) * (AlphaSteps - 1));
                if (step <= 0)
                {
                    continue;
                }

                double r = Reach(p);
                context.DrawEllipse(brushes[(int)p.Kind][p.Shade][step], null, new Point(p.X, p.Y), r, r);
            }
        }

        /// <summary>
        /// Soft round puffs from <paramref name="light"/> to <paramref name="dark"/> (per shade), solid in the middle and
        /// gone at the edge, in <see cref="AlphaSteps"/> steps of see-through.
        /// </summary>
        private static IImmutableBrush[][] Make(Color light, Color dark)
        {
            var shades = new IImmutableBrush[Shades][];
            for (int i = 0; i < Shades; i++)
            {
                double mix = (double)i / (Shades - 1);
                var c = Color.FromRgb((byte)(light.R + ((dark.R - light.R) * mix)), (byte)(light.G + ((dark.G - light.G) * mix)), (byte)(light.B + ((dark.B - light.B) * mix)));
                shades[i] = new IImmutableBrush[AlphaSteps];
                for (int a = 0; a < AlphaSteps; a++)
                {
                    shades[i][a] = new RadialGradientBrush
                    {
                        Opacity = (double)a / (AlphaSteps - 1),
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
            }

            return shades;
        }
    }
}
