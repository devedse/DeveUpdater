using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Immutable;
using Avalonia.Rendering;
using Avalonia.Threading;
using DeveUpdater.Client.Dampf.Sound;

namespace DeveUpdater.Client.Dampf.Controls;

/// <summary>Which way a pipe's vents blow.</summary>
public enum VentSide
{
    Down,
    Up,
    Left,
    Right,
}

/// <summary>
/// A copper steam pipe along an edge of the window, with flanges, a red valve wheel, and vents that let off steam now
/// and then (while there is steam: see <see cref="SmokeLayer.Steaming"/>). The more <see cref="Pressure"/>, the more
/// often (busy downloading: a lot).
/// </summary>
/// <remarks>
/// The valve wheel is drawn bigger than the pipe is thick, but only the pipe itself answers the mouse: the rim that
/// sticks out must not take clicks meant for a button next to the pipe.
/// </remarks>
public sealed class SteamPipe : Control, ICustomHitTest
{
    public static readonly StyledProperty<Orientation> OrientationProperty = AvaloniaProperty.Register<SteamPipe, Orientation>(nameof(Orientation));

    /// <summary>Where the vents are, as fractions of the length: "0.2 0.7".</summary>
    public static readonly StyledProperty<string> VentsProperty = AvaloniaProperty.Register<SteamPipe, string>(nameof(Vents), string.Empty);

    public static readonly StyledProperty<VentSide> VentSideProperty = AvaloniaProperty.Register<SteamPipe, VentSide>(nameof(VentSide));

    /// <summary>Where the red valve wheel is, as a fraction of the length; negative: none.</summary>
    public static readonly StyledProperty<double> ValveAtProperty = AvaloniaProperty.Register<SteamPipe, double>(nameof(ValveAt), -1);

    /// <summary>0 (calm: a puff every 6–14 s per vent) to 1 (busy: every second or two).</summary>
    public static readonly StyledProperty<double> PressureProperty = AvaloniaProperty.Register<SteamPipe, double>(nameof(Pressure));

    private static readonly IBrush CopperAcrossNormal = Copper(horizontal: true);
    private static readonly IBrush CopperAlongNormal = Copper(horizontal: false);
    private static readonly IBrush FlangeNormal = new ImmutableSolidColorBrush(Color.Parse("#7a4426"));
    private static readonly IBrush BoltNormal = new ImmutableSolidColorBrush(Color.Parse("#e6b48a"));
    private static readonly IBrush Nozzle = new ImmutableSolidColorBrush(Color.Parse("#5b6470"));
    private static readonly IPen ValveRimNormal = new ImmutablePen(new ImmutableSolidColorBrush(Color.Parse("#c0392b")), 3);
    private static readonly IPen ValveSpokeNormal = new ImmutablePen(new ImmutableSolidColorBrush(Color.Parse("#c0392b")), 2);

    // Hidden mode's look (see DampfLook): silver for brass and copper, violet for red.
    private static readonly IBrush CopperAcrossSecret = Silver(horizontal: true);
    private IBrush CopperAcross => DampfLook.IsSecret(this) ? CopperAcrossSecret : CopperAcrossNormal;
    private static readonly IBrush CopperAlongSecret = Silver(horizontal: false);
    private IBrush CopperAlong => DampfLook.IsSecret(this) ? CopperAlongSecret : CopperAlongNormal;
    private static readonly IBrush FlangeSecret = new ImmutableSolidColorBrush(Color.Parse("#4e466c"));
    private IBrush Flange => DampfLook.IsSecret(this) ? FlangeSecret : FlangeNormal;
    private static readonly IBrush BoltSecret = new ImmutableSolidColorBrush(Color.Parse("#ebe6f8"));
    private IBrush Bolt => DampfLook.IsSecret(this) ? BoltSecret : BoltNormal;
    private static readonly IPen ValveRimSecret = new ImmutablePen(new ImmutableSolidColorBrush(Color.Parse("#a476ff")), 3);
    private IPen ValveRim => DampfLook.IsSecret(this) ? ValveRimSecret : ValveRimNormal;
    private static readonly IPen ValveSpokeSecret = new ImmutablePen(new ImmutableSolidColorBrush(Color.Parse("#a476ff")), 2);
    private IPen ValveSpoke => DampfLook.IsSecret(this) ? ValveSpokeSecret : ValveSpokeNormal;

    static SteamPipe()
    {
        AffectsRender<SteamPipe>(DampfLook.SecretProperty);
    }

    private readonly Random _random = new();
    private readonly List<double> _timers = [];
    private DispatcherTimer? _timer;

    private double _valveAngle;

    public SteamPipe()
    {
        // Only the valve wheel answers the mouse: turn it and the pipe blows off steam.
        PointerMoved += (_, e) => Cursor = NearValve(e.GetPosition(this)) ? new Cursor(StandardCursorType.Hand) : Cursor.Default;
        PointerPressed += (_, e) =>
        {
            if (NearValve(e.GetPosition(this)))
            {
                TurnValve();
                e.Handled = true;
            }
        };
    }

    private Point ValveCentre
    {
        get
        {
            bool horizontal = Orientation == Orientation.Horizontal;
            double length = horizontal ? Bounds.Width : Bounds.Height, thick = horizontal ? Bounds.Height : Bounds.Width;
            return horizontal ? new Point(length * ValveAt, thick / 2) : new Point(thick / 2, length * ValveAt);
        }
    }

    /// <summary>How often the valve was turned (for tests).</summary>
    internal int Turns { get; private set; }

    /// <summary>Only the pipe's own space (not what is drawn outside it) answers the mouse.</summary>
    public bool HitTest(Point point) => new Rect(Bounds.Size).Contains(point);

    private bool NearValve(Point p)
        => ValveAt is >= 0 and <= 1 && Math.Abs(p.X - ValveCentre.X) < 16 && Math.Abs(p.Y - ValveCentre.Y) < 16;

    /// <summary>Spins the valve wheel round with a clack (and lets off a lot of steam, while there is steam).</summary>
    public void TurnValve()
    {
        Turns++;
        double from = _valveAngle;
        Dampf.Juice.Animate(this, "valve", 0.7, t =>
        {
            _valveAngle = from + (Math.PI * 2 * Dampf.Juice.BackOut(t));
            InvalidateVisual();
        });
        Blow(2.6);
        SoundBoard.Play(Sfx.Click, 0.6, 0.7);
    }

    public Orientation Orientation
    {
        get => GetValue(OrientationProperty);
        set => SetValue(OrientationProperty, value);
    }

    public string Vents
    {
        get => GetValue(VentsProperty);
        set => SetValue(VentsProperty, value);
    }

    public VentSide VentSide
    {
        get => GetValue(VentSideProperty);
        set => SetValue(VentSideProperty, value);
    }

    public double ValveAt
    {
        get => GetValue(ValveAtProperty);
        set => SetValue(ValveAtProperty, value);
    }

    public double Pressure
    {
        get => GetValue(PressureProperty);
        set => SetValue(PressureProperty, value);
    }

    private IReadOnlyList<double> VentPositions
        => Vents.Split([' ', ','], StringSplitOptions.RemoveEmptyEntries).Select(v => double.TryParse(v, System.Globalization.CultureInfo.InvariantCulture, out var d) ? d : -1).Where(d => d is >= 0 and <= 1).ToList();

    /// <summary>Lets off steam at every vent now (a burst).</summary>
    public void Blow(double strength = 1.5)
    {
        foreach (double at in VentPositions)
        {
            Vent(at, strength);
        }
    }

    private void Vent(double at, double strength)
    {
        bool horizontal = Orientation == Orientation.Horizontal;
        double thick = horizontal ? Bounds.Height : Bounds.Width;
        double along = (horizontal ? Bounds.Width : Bounds.Height) * at;
        var (point, direction) = VentSide switch
        {
            VentSide.Down => (new Point(along, thick + 4), new Vector(0, 70)),
            VentSide.Up => (new Point(along, -4), new Vector(0, -80)),
            VentSide.Left => (new Point(-4, along), new Vector(-80, -10)),
            _ => (new Point(thick + 4, along), new Vector(80, -10)),
        };
        SmokeLayer.Emit(this, point, PuffKind.Steam, strength, direction);
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        _timer = new DispatcherTimer(TimeSpan.FromMilliseconds(250), DispatcherPriority.Background, (_, _) => Tick(0.25));
        _timer.Start();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        _timer?.Stop();
        _timer = null;
    }

    /// <summary>Counts down to each vent's next puff.</summary>
    private void Tick(double seconds)
    {
        var vents = VentPositions;
        while (_timers.Count < vents.Count)
        {
            _timers.Add(2 + (_random.NextDouble() * 8));
        }

        if (!IsEffectivelyVisible || TopLevel.GetTopLevel(this) is Window { WindowState: WindowState.Minimized } or { IsVisible: false })
        {
            return;
        }

        double pressure = Math.Clamp(Pressure, 0, 1);
        for (int i = 0; i < vents.Count; i++)
        {
            _timers[i] -= seconds;
            if (_timers[i] > 0)
            {
                continue;
            }

            _timers[i] = (6 - (4.6 * pressure)) + (_random.NextDouble() * (8 - (6 * pressure)));
            Vent(vents[i], 0.9 + (pressure * 0.8) + (_random.NextDouble() * 0.6)); // without a sound: Dampf is quiet while it works
        }
    }

    public override void Render(DrawingContext context)
    {
        bool horizontal = Orientation == Orientation.Horizontal;
        double length = horizontal ? Bounds.Width : Bounds.Height, thick = horizontal ? Bounds.Height : Bounds.Width;
        if (length <= 0 || thick <= 0)
        {
            return;
        }

        double pipe = thick * 0.62, edge = (thick - pipe) / 2;
        Rect Along(double from, double size, double inset) => horizontal ? new Rect(from, inset, size, thick - (2 * inset)) : new Rect(inset, from, thick - (2 * inset), size);

        context.DrawRectangle(horizontal ? CopperAcross : CopperAlong, null, Along(0, length, edge));

        // Flanges with bolts every so often.
        for (double at = 90; at < length - 30; at += 220)
        {
            context.DrawRectangle(Flange, null, Along(at, 9, 0), 2, 2);
            foreach (double b in (double[])[0.22, 0.78])
            {
                var bolt = horizontal ? new Point(at + 4.5, thick * b) : new Point(thick * b, at + 4.5);
                context.DrawEllipse(Bolt, null, bolt, 1.6, 1.6);
            }
        }

        // Vent nozzles.
        foreach (double at in VentPositions)
        {
            double a = length * at;
            var nozzle = VentSide switch
            {
                VentSide.Down => new Rect(a - 4, thick - edge - 1, 8, edge + 1),
                VentSide.Up => new Rect(a - 4, 0, 8, edge + 1),
                VentSide.Left => new Rect(0, a - 4, edge + 1, 8),
                _ => new Rect(thick - edge - 1, a - 4, edge + 1, 8),
            };
            context.DrawRectangle(Nozzle, null, nozzle, 1.5, 1.5);
        }

        // The valve wheel.
        if (ValveAt is >= 0 and <= 1)
        {
            var centre = ValveCentre;
            double r = thick * 0.75;
            context.DrawEllipse(null, ValveRim, centre, r, r);
            for (int k = 0; k < 4; k++)
            {
                double angle = (Math.PI / 4) + (k * Math.PI / 2) + _valveAngle;
                context.DrawLine(ValveSpoke, centre, new Point(centre.X + (r * Math.Cos(angle)), centre.Y + (r * Math.Sin(angle))));
            }

            context.DrawEllipse(Bolt, null, centre, 2.2, 2.2);
        }
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == OrientationProperty || change.Property == VentsProperty || change.Property == VentSideProperty || change.Property == ValveAtProperty)
        {
            InvalidateVisual();
        }
    }

    /// <summary>Copper, lit from above (or from the left): light in the middle of the pipe, dark at its edges.</summary>
    private static IBrush Copper(bool horizontal) => Pipe(horizontal, ("#6e3b22", 0.0), ("#e3a27a", 0.3), ("#b8734a", 0.55), ("#5a2f1a", 1.0));

    /// <summary>Polished silver, the same way (hidden mode).</summary>
    private static IBrush Silver(bool horizontal) => Pipe(horizontal, ("#4a4466", 0.0), ("#f2effa", 0.3), ("#a9a2c4", 0.55), ("#3c3656", 1.0));

    private static IBrush Pipe(bool horizontal, params (string Color, double Offset)[] stops)
    {
        var brush = new LinearGradientBrush
        {
            StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative),
            EndPoint = horizontal ? new RelativePoint(0, 1, RelativeUnit.Relative) : new RelativePoint(1, 0, RelativeUnit.Relative),
        };
        foreach (var (color, offset) in stops)
        {
            brush.GradientStops.Add(new GradientStop(Color.Parse(color), offset));
        }

        return brush.ToImmutable();
    }
}
