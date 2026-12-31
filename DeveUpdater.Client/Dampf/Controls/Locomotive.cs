using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.Immutable;
using DeveUpdater.Client.Dampf.Sound;

namespace DeveUpdater.Client.Dampf.Controls;

/// <summary>
/// Dampf's steam locomotive (with its tender), facing right: the shapes of Assets/locomotive.svg, with wheels that turn
/// and rods that move as it runs, smoke from the chimney with every chuff (four per turn of the driving wheels, as on a
/// real two-cylinder engine), steam from the drain cocks while starting, and steam from the whistle (<see cref="Whistle"/>).
/// Drawn at any size, keeping its shape, standing on the bottom of its space.
/// </summary>
public sealed class Locomotive : Control
{
    /// <summary>How fast it runs, in drawing units (the drawing is 480 wide) per second; 0 stands still.</summary>
    public static readonly StyledProperty<double> SpeedProperty = AvaloniaProperty.Register<Locomotive, double>(nameof(Speed));

    /// <summary>Whether it sends up smoke (a little now and then while standing, a puff with every chuff while running).</summary>
    public static readonly StyledProperty<bool> SmokesProperty = AvaloniaProperty.Register<Locomotive, bool>(nameof(Smokes), true);

    /// <summary>Whether the tender is drawn behind it.</summary>
    public static readonly StyledProperty<bool> ShowTenderProperty = AvaloniaProperty.Register<Locomotive, bool>(nameof(ShowTender), true);

    /// <summary>Whether the drain cocks are open: jets of steam from the cylinders (when starting off).</summary>
    public static readonly StyledProperty<bool> DrainCocksOpenProperty = AvaloniaProperty.Register<Locomotive, bool>(nameof(DrainCocksOpen));

    /// <summary>Whether it draws its own piece of track (off when the scenery has the track, so it can drive along it).</summary>
    public static readonly StyledProperty<bool> DrawsTrackProperty = AvaloniaProperty.Register<Locomotive, bool>(nameof(DrawsTrack), true);

    /// <summary>Whether a chuff sound plays with every chuff (the small train on the status bar does not).</summary>
    public static readonly StyledProperty<bool> ChuffSoundProperty = AvaloniaProperty.Register<Locomotive, bool>(nameof(ChuffSound));

    private const double Width0 = 480, Height0 = 230, CabStart = 108, DriveRadius = 30, Crank = 12;

    private static readonly IBrush Iron = Vertical(("#4a505b", 0), ("#262a31", 0.35), ("#121418", 1));
    private static readonly IBrush BrassNormal = Vertical(("#f6d58b", 0), ("#d9a84e", 0.5), ("#8f6420", 1));
    private static readonly IBrush RedNormal = Vertical(("#e0503f", 0), ("#9c2b20", 1));
    private static readonly IBrush Coal = new ImmutableSolidColorBrush(Color.Parse("#15171b"));
    private static readonly IBrush Smokebox = new ImmutableSolidColorBrush(Color.Parse("#17191d"));
    private static readonly IBrush Steel = new ImmutableSolidColorBrush(Color.Parse("#9aa3ad"));
    private static readonly IBrush Tyre = new ImmutableSolidColorBrush(Color.Parse("#c9ccd1"));
    private static readonly IBrush HubNormal = new ImmutableSolidColorBrush(Color.Parse("#5e1a13"));
    private static readonly IBrush Sleeper = new ImmutableSolidColorBrush(Color.Parse("#5b4636"));
    private static readonly IBrush LampNormal = new ImmutableSolidColorBrush(Color.Parse("#fff3c4"));
    private static readonly IBrush WindowNormal = new ImmutableSolidColorBrush(Color.Parse("#ffcf6e"));
    private static readonly IPen SpokeNormal = new ImmutablePen(new ImmutableSolidColorBrush(Color.Parse("#7a2118")), 3);
    private static readonly IPen SmallSpokeNormal = new ImmutablePen(new ImmutableSolidColorBrush(Color.Parse("#7a2118")), 2);
    private static readonly IPen MainRod = new ImmutablePen(new ImmutableSolidColorBrush(Color.Parse("#b9bdc4")), 7, lineCap: PenLineCap.Round);
    private static readonly IPen CouplingRod = new ImmutablePen(new ImmutableSolidColorBrush(Color.Parse("#d7dade")), 7, lineCap: PenLineCap.Round);
    private static readonly IPen WindowFrameNormal = new ImmutablePen(BrassNormal.ToImmutable(), 4);

    private static readonly Geometry TenderCoal = Geometry.Parse("M18 112 q8 -16 20 -10 q8 -12 20 -4 q10 -12 22 -2 q10 -10 20 0 q6 4 8 16 z");
    private static readonly Geometry CabRoof = Geometry.Parse("M112 66 q48 -18 98 0 v8 h-98 z");
    private static readonly Geometry SmokeboxShape = Geometry.Parse("M420 102 h28 q10 0 10 12 v40 q0 12 -10 12 h-28 z");
    private static readonly Geometry Chimney = Geometry.Parse("M424 104 l3 -38 l-7 -10 h30 l-7 10 l3 38 z");
    private static readonly Geometry Dome = Geometry.Parse("M312 106 q0 -24 20 -24 q20 0 20 24 z");

    private static readonly (double X, double Y, double R)[] Wheels =
        [(240, 182, 30), (306, 182, 30), (372, 182, 30), (160, 195, 17), (432, 195, 17), (40, 195, 17), (88, 195, 17)];

    // Hidden mode's look (see DampfLook): silver for brass and copper, violet for red.
    private static readonly IBrush BrassSecret = Vertical(("#fbfaff", 0), ("#c9c2de", 0.5), ("#6f6792", 1));
    private IBrush Brass => DampfLook.IsSecret(this) ? BrassSecret : BrassNormal;
    private static readonly IBrush RedSecret = Vertical(("#9d6cff", 0), ("#5323b0", 1));
    private IBrush Red => DampfLook.IsSecret(this) ? RedSecret : RedNormal;
    private static readonly IBrush HubSecret = new ImmutableSolidColorBrush(Color.Parse("#2f1466"));
    private IBrush Hub => DampfLook.IsSecret(this) ? HubSecret : HubNormal;
    private static readonly IBrush LampSecret = new ImmutableSolidColorBrush(Color.Parse("#f3ecff"));
    private IBrush Lamp => DampfLook.IsSecret(this) ? LampSecret : LampNormal;
    private static readonly IBrush WindowSecret = new ImmutableSolidColorBrush(Color.Parse("#e2cfff"));
    private IBrush Window => DampfLook.IsSecret(this) ? WindowSecret : WindowNormal;
    private static readonly IPen SpokeSecret = new ImmutablePen(new ImmutableSolidColorBrush(Color.Parse("#3b1a86")), 3);
    private IPen Spoke => DampfLook.IsSecret(this) ? SpokeSecret : SpokeNormal;
    private static readonly IPen SmallSpokeSecret = new ImmutablePen(new ImmutableSolidColorBrush(Color.Parse("#3b1a86")), 2);
    private IPen SmallSpoke => DampfLook.IsSecret(this) ? SmallSpokeSecret : SmallSpokeNormal;
    private static readonly IPen WindowFrameSecret = new ImmutablePen(BrassSecret.ToImmutable(), 4);
    private IPen WindowFrame => DampfLook.IsSecret(this) ? WindowFrameSecret : WindowFrameNormal;

    static Locomotive()
    {
        AffectsRender<Locomotive>(DampfLook.SecretProperty);
    }

    private double _angle, _sinceChuff, _sinceIdle, _sinceDrain;
    private int _quarter;
    private bool _frameRequested;
    private readonly FrameClock _clock = new();
    private Avalonia.Threading.DispatcherTimer? _idle;

    public Locomotive()
    {
        IsHitTestVisible = false;
    }

    public double Speed
    {
        get => GetValue(SpeedProperty);
        set => SetValue(SpeedProperty, value);
    }

    public bool Smokes
    {
        get => GetValue(SmokesProperty);
        set => SetValue(SmokesProperty, value);
    }

    public bool ShowTender
    {
        get => GetValue(ShowTenderProperty);
        set => SetValue(ShowTenderProperty, value);
    }

    public bool DrainCocksOpen
    {
        get => GetValue(DrainCocksOpenProperty);
        set => SetValue(DrainCocksOpenProperty, value);
    }

    public bool DrawsTrack
    {
        get => GetValue(DrawsTrackProperty);
        set => SetValue(DrawsTrackProperty, value);
    }

    public bool ChuffSound
    {
        get => GetValue(ChuffSoundProperty);
        set => SetValue(ChuffSoundProperty, value);
    }

    /// <summary>When false, it only moves on <see cref="Step"/> (tests take pictures of exact moments).</summary>
    public bool Animate { get; set; } = true;

    /// <summary>How big its puffs are (a small train makes small ones).</summary>
    public double PuffSize { get; set; } = 1;

    /// <summary>Whether its chimney smokes also after start-up (the status bar's little train, which shows that Dampf works).</summary>
    public bool SmokesAlways { get; set; }

    /// <summary>While it stands: a puff every this many seconds, this big (the little train waits a long time: less).</summary>
    public (double Every, double Size) IdlePuffs { get; set; } = (1.1, 0.5);

    private long _steppedAt;

    /// <summary>The angle of the driving wheels, in radians.</summary>
    public double WheelAngle => _angle;

    /// <summary>Where the top of the rails is, in this control's coordinates (for scenery that draws the track).</summary>
    public double RailTop => ToLocal(new Point(0, 212)).Y;

    /// <summary>Where the top of the chimney is, in this control's coordinates.</summary>
    public Point ChimneyTop => ToLocal(new Point(435, 50));

    /// <summary>Blows the whistle: a column of steam from it (the sound is the caller's).</summary>
    public void Whistle(double strength = 3)
    {
        if (Smokes)
        {
            SmokeLayer.Emit(this, ToLocal(new Point(205, 72)), PuffKind.Steam, strength, new Vector(-6, -150 * Scale));
        }
    }

    /// <summary>Moves on by <paramref name="seconds"/>: wheels, chuffs, smoke.</summary>
    public void Step(double seconds)
    {
        seconds = Math.Clamp(seconds, 0, 0.1);
        _steppedAt = Environment.TickCount64;
        double speed = Speed;
        if (Math.Abs(speed) > 0.01)
        {
            _angle += speed / DriveRadius * seconds;
            int quarter = (int)Math.Floor(_angle / (Math.PI / 2));
            _sinceChuff += seconds;
            if (quarter != _quarter)
            {
                _quarter = quarter;
                Chuffed(speed);
            }
        }
        else if (Smokes && (_sinceIdle += seconds) > IdlePuffs.Every)
        {
            _sinceIdle = 0;
            SmokeLayer.Emit(this, ChimneyTop, PuffKind.Smoke, IdlePuffs.Size * PuffSize, new Vector(4, -40 * Scale), SmokesAlways);
        }

        if (DrainCocksOpen && Smokes && (_sinceDrain += seconds) > 0.12)
        {
            _sinceDrain = 0;
            double s = Scale;
            SmokeLayer.Emit(this, ToLocal(new Point(452, 198)), PuffKind.Steam, 0.8, new Vector(160 * s, 30 * s));
            SmokeLayer.Emit(this, ToLocal(new Point(396, 198)), PuffKind.Steam, 0.6, new Vector(-120 * s, 40 * s));
        }

        if (Math.Abs(speed) > 0.01)
        {
            InvalidateVisual(); // only the wheels and rods move; standing still, nothing needs drawing again
        }
    }

    /// <summary>While it stands: a little smoke now and then, by a timer (no frames needed for that; with frames, they puff).</summary>
    private void IdleSmoke()
    {
        if (Animate && Smokes && Math.Abs(Speed) <= 0.01 && Environment.TickCount64 - _steppedAt > 500 && IsEffectivelyVisible
            && TopLevel.GetTopLevel(this) is not Window { WindowState: WindowState.Minimized } && (_sinceIdle += 1.1) > IdlePuffs.Every)
        {
            _sinceIdle = 0;
            SmokeLayer.Emit(this, ChimneyTop, PuffKind.Smoke, IdlePuffs.Size * PuffSize, new Vector(4, -40 * Scale), SmokesAlways);
        }
    }

    private void Chuffed(double speed)
    {
        if (Smokes)
        {
            double strength = Math.Clamp(0.7 + (Math.Abs(speed) / 300), 0.7, 1.8);
            SmokeLayer.Emit(this, ChimneyTop, PuffKind.Smoke, strength * PuffSize, new Vector(-speed * Scale * 0.3, -150 * Scale), SmokesAlways);
        }

        if (ChuffSound && _sinceChuff > 0.08)
        {
            SoundBoard.Play(Sfx.Chuff, 0.35);
        }

        _sinceChuff = 0;
    }

    /// <summary>How many pixels one drawing unit is.</summary>
    private double Scale => Math.Min(Bounds.Width / DrawnWidth, Bounds.Height / Height0) is var s && s > 0 ? s : 1;

    private double DrawnWidth => ShowTender ? Width0 : Width0 - CabStart;

    private double DrawnLeft => ShowTender ? 0 : CabStart;

    /// <summary>A point of the drawing (480 × 230 units) in this control's coordinates.</summary>
    private Point ToLocal(Point design)
    {
        double s = Scale;
        double x0 = (Bounds.Width - (DrawnWidth * s)) / 2, y0 = Bounds.Height - (Height0 * s);
        return new Point(x0 + ((design.X - DrawnLeft) * s), y0 + (design.Y * s));
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        double w = double.IsInfinity(availableSize.Width) ? DrawnWidth : availableSize.Width;
        double h = double.IsInfinity(availableSize.Height) ? Height0 * w / DrawnWidth : availableSize.Height;
        return new Size(w, h);
    }

    public override void Render(DrawingContext context)
    {
        double s = Scale;
        double x0 = (Bounds.Width - (DrawnWidth * s)) / 2, y0 = Bounds.Height - (Height0 * s);
        using var _ = context.PushTransform(Matrix.CreateTranslation(-DrawnLeft, 0) * Matrix.CreateScale(s, s) * Matrix.CreateTranslation(x0, y0));

        if (DrawsTrack)
        {
            context.DrawRectangle(Sleeper, null, new Rect(DrawnLeft, 218, DrawnWidth, 6));
            context.DrawRectangle(Steel, null, new Rect(DrawnLeft, 212, DrawnWidth, 5));
        }

        if (ShowTender)
        {
            context.DrawRectangle(Iron, null, new Rect(14, 112, 98, 66));
            context.DrawGeometry(Coal, null, TenderCoal);
            context.DrawRectangle(Brass, null, new Rect(14, 124, 98, 5));
            context.DrawRectangle(Red, null, new Rect(10, 176, 106, 10));
        }

        // Cab.
        context.DrawRectangle(Iron, null, new Rect(122, 70, 76, 108));
        context.DrawGeometry(Coal, null, CabRoof);
        context.DrawRectangle(Window, WindowFrame, new Rect(138, 86, 44, 34), 5, 5);

        // Boiler, bands, smokebox.
        context.DrawRectangle(Iron, null, new Rect(198, 106, 224, 56));
        foreach (double x in (double[])[248, 306, 364])
        {
            context.DrawRectangle(Brass, null, new Rect(x, 106, 5, 56));
        }

        context.DrawGeometry(Smokebox, null, SmokeboxShape);

        // Chimney, dome, whistle, lamp.
        context.DrawGeometry(Iron, null, Chimney);
        context.DrawRectangle(Brass, null, new Rect(418, 50, 34, 8), 2, 2);
        context.DrawGeometry(Brass, null, Dome);
        context.DrawRectangle(Brass, null, new Rect(203, 86, 5, 20));
        context.DrawRectangle(Brass, null, new Rect(199, 74, 13, 15), 3, 3);
        context.DrawRectangle(Brass, null, new Rect(448, 108, 14, 14), 3, 3);
        context.DrawEllipse(Lamp, null, new Point(462, 115), 5, 5);

        // Frame, buffer beam, cylinder.
        context.DrawRectangle(Red, null, new Rect(118, 162, 346, 14));
        context.DrawRectangle(Red, null, new Rect(458, 158, 14, 26));
        context.DrawRectangle(Steel, null, new Rect(472, 164, 6, 12), 2, 2);
        context.DrawRectangle(Iron, null, new Rect(398, 172, 50, 26));
        context.DrawRectangle(Brass, null, new Rect(396, 170, 5, 30));
        context.DrawRectangle(Brass, null, new Rect(445, 170, 5, 30));

        // Wheels, turning: the small ones faster.
        foreach (var (x, y, r) in Wheels)
        {
            if (!ShowTender && x < CabStart)
            {
                continue;
            }

            double angle = _angle * DriveRadius / r;
            double inner = r * 0.87;
            var centre = new Point(x, y);
            context.DrawEllipse(Tyre, null, centre, r, r);
            context.DrawEllipse(Red, null, centre, inner, inner);
            int spokes = r > 20 ? 10 : 6;
            for (int k = 0; k < spokes; k++)
            {
                double a = angle + (2 * Math.PI * k / spokes);
                context.DrawLine(r > 20 ? Spoke : SmallSpoke, centre, new Point(x + (inner * Math.Cos(a)), y + (inner * Math.Sin(a))));
            }

            context.DrawEllipse(Hub, null, centre, r * 0.25, r * 0.25);
        }

        // Coupling rod over the three driving wheels, and the main rod to the crosshead in front of them.
        double cx = Crank * Math.Cos(_angle), cy = Crank * Math.Sin(_angle);
        var pin1 = new Point(240 + cx, 182 + cy);
        var pin3 = new Point(372 + cx, 182 + cy);
        context.DrawLine(CouplingRod, pin1, pin3);
        double crosshead = pin3.X + Math.Sqrt(Math.Max(0, (44 * 44) - ((pin3.Y - 185) * (pin3.Y - 185))));
        context.DrawLine(MainRod, pin3, new Point(crosshead, 185));
        foreach (double x in (double[])[240, 306, 372])
        {
            context.DrawEllipse(Steel, null, new Point(x + cx, 182 + cy), 4, 4);
        }
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == SpeedProperty || change.Property == DrainCocksOpenProperty || change.Property == SmokesProperty)
        {
            RequestFrame();
        }
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        _idle ??= new Avalonia.Threading.DispatcherTimer(TimeSpan.FromSeconds(1.1), Avalonia.Threading.DispatcherPriority.Background, (_, _) => IdleSmoke());
        _idle.Start();
        RequestFrame();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        _idle?.Stop();
    }

    private void RequestFrame()
    {
        if (_frameRequested || !Animate || !Moving || TopLevel.GetTopLevel(this) is not { } top)
        {
            return;
        }

        _frameRequested = true;
        top.RequestAnimationFrame(OnFrame);
    }

    private void OnFrame(TimeSpan time)
    {
        _frameRequested = false;
        if (!Animate || TopLevel.GetTopLevel(this) is not { } top || !IsEffectivelyVisible)
        {
            _clock.Reset();
            return;
        }

        if (top is Window { WindowState: WindowState.Minimized })
        {
            _clock.Reset();
            Avalonia.Threading.DispatcherTimer.RunOnce(RequestFrame, TimeSpan.FromSeconds(1));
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

    /// <summary>Whether something moves (and so needs a frame every screen refresh).</summary>
    private bool Moving => Math.Abs(Speed) > 0.01 || DrainCocksOpen;

    private static IBrush Vertical(params (string Color, double Offset)[] stops)
    {
        var brush = new LinearGradientBrush { StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative), EndPoint = new RelativePoint(0, 1, RelativeUnit.Relative) };
        foreach (var (color, offset) in stops)
        {
            brush.GradientStops.Add(new GradientStop(Color.Parse(color), offset));
        }

        return brush.ToImmutable();
    }
}
