using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.Immutable;

namespace DeveUpdater.Client.Dampf.Controls;

/// <summary>
/// The status bar's line: one update is one trip of the little train, from the left (it starts) to the right (it is
/// done), and the train never drives back (see <see cref="Dampf.Trip"/>). While part of the game is built from the
/// player's own files, a track gang lays a second track behind the main line at the same time, hammering faster when
/// building goes fast, with their trolley of rails getting emptier; the train brings what is downloaded on the main
/// line. Whichever is first waits: the signal at the end of their stretch only clears when both are done. After the
/// signal the new files are put in place; then this train steams off to the right, and the next one rolls in.
/// </summary>
public sealed class ProgressTrain : Control
{
    /// <summary>How far along the line the train is, 0 to 1.</summary>
    public static readonly StyledProperty<double> TripProperty = AvaloniaProperty.Register<ProgressTrain, double>(nameof(Trip));

    /// <summary>How far the track gang is, 0 to 1 of its stretch; below 0 when there is no gang on this trip.</summary>
    public static readonly StyledProperty<double> GangProperty = AvaloniaProperty.Register<ProgressTrain, double>(nameof(Gang), -1);

    /// <summary>Whether the signal shows the way is clear.</summary>
    public static readonly StyledProperty<bool> ClearProperty = AvaloniaProperty.Register<ProgressTrain, bool>(nameof(Clear));

    /// <summary>Whether something is updating (else the train waits at the start).</summary>
    public static readonly StyledProperty<bool> RunningProperty = AvaloniaProperty.Register<ProgressTrain, bool>(nameof(Running));

    /// <summary>0 to 1: how hard the train works (the download gauge's needle).</summary>
    public static readonly StyledProperty<double> PaceProperty = AvaloniaProperty.Register<ProgressTrain, double>(nameof(Pace));

    /// <summary>0 to 1: how hard the gang works (the building gauge's needle).</summary>
    public static readonly StyledProperty<double> GangPaceProperty = AvaloniaProperty.Register<ProgressTrain, double>(nameof(GangPace));

    private static readonly IBrush Rail = new ImmutableSolidColorBrush(Color.Parse("#7d8794"));
    private static readonly IBrush Sleeper = new ImmutableSolidColorBrush(Color.Parse("#3d3129"));
    private static readonly IBrush Catch = new ImmutableSolidColorBrush(Colors.Transparent);
    private static readonly Color BackRail = Color.Parse("#626c79");
    private static readonly Color BackSleeper = Color.Parse("#33291f");
    private static readonly Color Vest = Color.Parse("#ff8a2a");
    private static readonly Color Helmet = Color.Parse("#ffd23a");
    private static readonly Color Trousers = Color.Parse("#2d3a4c");
    private static readonly Color Skin = Color.Parse("#e8b48a");
    private static readonly Color Wood = Color.Parse("#7a5a3a");
    private static readonly Color Iron = Color.Parse("#4a5563");
    private static readonly Color Steel = Color.Parse("#aab4c0");
    private static readonly Color Spark = Color.Parse("#ffe08a");
    private static readonly Color Mast = Color.Parse("#5b6573");
    private static readonly Color SignalRed = Color.Parse("#e0503f");
    private static readonly Color Stop = Color.Parse("#ff5a48");
    private static readonly Color Go = Color.Parse("#5ee08f");

    /// <summary>Following the update (or waiting at the start); off to the right; the next one rolling in.</summary>
    private enum Phase
    {
        Follow,
        Leaving,
        Arriving,
    }

    private readonly Locomotive _train = new() { DrawsTrack = false, PuffSize = 0.45 };
    private readonly FrameClock _clock = new();
    private double _x, _speed;
    private Phase _phase;
    private bool _frameRequested;

    // The gang: where (0–1 of its stretch), how visible, the hammers' swing, and since when it is done.
    private double _gang = -1, _gangX, _gangShown, _swing, _doneFor;

    // The signal's arm: 0 stop, 1 clear.
    private double _arm = 1;

    public ProgressTrain()
    {
        VisualChildren.Add(_train);
        LogicalChildren.Add(_train);
        ClipToBounds = true; // trains come and go at the ends of the line
    }

    public double Trip
    {
        get => GetValue(TripProperty);
        set => SetValue(TripProperty, value);
    }

    public double Gang
    {
        get => GetValue(GangProperty);
        set => SetValue(GangProperty, value);
    }

    public bool Clear
    {
        get => GetValue(ClearProperty);
        set => SetValue(ClearProperty, value);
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

    public double GangPace
    {
        get => GetValue(GangPaceProperty);
        set => SetValue(GangPaceProperty, value);
    }

    /// <summary>The locomotive (for tests).</summary>
    public Locomotive Train => _train;

    /// <summary>Where the train is, in pixels from the left (for tests).</summary>
    public double TrainX => _x;

    /// <summary>Whether the gang is out on the line (for tests).</summary>
    public bool GangOut => _gangShown > 0.01;

    /// <summary>How far the signal's arm is up: 0 stop, 1 clear (for tests).</summary>
    public double SignalArm => _arm;

    /// <summary>When false, it only moves on <see cref="Step"/> (tests take pictures of exact moments).</summary>
    public bool Animate { get; set; } = true;

    /// <summary>Whether a train is leaving or arriving.</summary>
    public bool Shunting => _phase != Phase.Follow;

    /// <summary>How much of the line's height the train takes (the rest above is for the second track and the signal).</summary>
    private const double Share = 0.72;

    /// <summary>How much bigger the people and their trolley are drawn than true to scale (so they can be seen).</summary>
    private const double Cartoon = 1.25;

    /// <summary>The train's height: the line's height, less room above for the second track and the signal.</summary>
    private double TrainHeight => Math.Round(Bounds.Height * Share);

    private double TrainWidth => TrainHeight * 480 / 230;

    /// <summary>Pixels per unit of the drawings (the train is 40 high at 1).</summary>
    private double Unit => Math.Max(0.05, TrainHeight / 40);

    /// <summary>The top of the main line's rails.</summary>
    private double RailY => Bounds.Height - TrainHeight - 1 + (TrainHeight * 212 / 230);

    /// <summary>The top of the second track's rails (further back, so higher up).</summary>
    private double BackRailY => RailY - (8.5 * Unit);

    /// <summary>How far the train's left end can go: its nose then touches the end of the line.</summary>
    internal double Room => Math.Max(0, Bounds.Width - TrainWidth);

    /// <summary>Where the signal stands: just in front of the train's nose when the train is at the end of the work.</summary>
    private double SignalX => (Dampf.Trip.WorkEnd * Room) + TrainWidth + (5 * Unit);

    /// <summary>
    /// Where the second track starts and ends (the gang's stretch): it ends just behind where the train waits at the
    /// signal, so the gang, once done, stands where the train goes by (not behind it).
    /// </summary>
    private (double From, double To) GangStretch => ((Dampf.Trip.WorkStart * Room) + (TrainWidth * 0.3), (Dampf.Trip.WorkEnd * Room) - (10 * Unit));

    private double Target => Running ? Math.Clamp(Trip, 0, 1) * Room : 0;

    /// <summary>Puts everything where it is going at once (for pictures).</summary>
    public void Settle()
    {
        _phase = Phase.Follow;
        _x = Target;
        if (Running)
        {
            _gang = Gang;
        }

        _gangX = Math.Max(0, _gang);
        _gangShown = _gang >= 0 && Running ? 1 : 0;
        _arm = ArmGoal;
        InvalidateArrange();
        InvalidateVisual();
    }

    public void Step(double seconds)
    {
        double before = _x, scale = Math.Max(0.05, TrainHeight / 230);
        switch (_phase)
        {
            case Phase.Leaving:
                // Off it goes, faster and faster, out of sight on the right.
                _speed += 320 * seconds;
                _x += _speed * seconds;
                if (_x > Bounds.Width + 8)
                {
                    _phase = Phase.Arriving;
                    _x = -TrainWidth - 8;
                    _speed = 0;
                }

                break;
            case Phase.Arriving:
                // The next train rolls in and stops at the start.
                _x += Math.Max(14, -_x * 2.2) * seconds;
                if (_x >= 0)
                {
                    _x = 0;
                    _phase = Phase.Follow;
                }

                break;
            default:
                double target = Target;
                double step = (target - _x) * Math.Min(1, seconds * 2.5);
                _x += Math.Abs(step) < 0.05 ? target - _x : step;
                break;
        }

        double moved = seconds > 0 ? (_x - before) / seconds : 0;
        if (_phase == Phase.Arriving && _x < -TrainWidth)
        {
            moved = 0; // the jump back to the left, out of sight
        }

        // Wheels turn with the movement; while it brings a download they keep turning, faster when the download is
        // fast. Waiting (at the start, or at the signal for the gang) it stands still.
        bool pulling = Running && _phase == Phase.Follow && Pace > 0.005;
        _train.Speed = (pulling ? 60 + (Math.Clamp(Pace, 0, 1) * 420) : 0) + (moved / scale);
        _train.Smokes = false; // the steam is for the start; the little train runs clean
        StepGang(seconds);
        InvalidateArrange();
        InvalidateVisual();
    }

    /// <summary>The gang and the signal move on.</summary>
    private void StepGang(double seconds)
    {
        // While this trip runs, the gang follows its building; when it is over they stay until the train has gone.
        if (Running && _phase == Phase.Follow)
        {
            _gang = Gang;
        }

        bool there = _gang >= 0 && (_phase == Phase.Leaving || (Running && _phase == Phase.Follow));
        _gangShown = Math.Clamp(_gangShown + ((there ? 3 : -2.5) * seconds), 0, 1);
        if (_gangShown <= 0 && !there)
        {
            _gang = -1;
            _gangX = 0;
        }

        double goal = Math.Max(0, _gang);
        double move = (goal - _gangX) * Math.Min(1, seconds * 2.5);
        _gangX += Math.Abs(move) < 0.0005 ? goal - _gangX : move;
        if (_gang is >= 0 and < 1)
        {
            _swing += seconds * (1.1 + (Math.Clamp(GangPace, 0, 1) * 2.6)); // hammer blows per second
            _doneFor = 0;
        }
        else if (_gang >= 1)
        {
            _doneFor += seconds;
        }

        // The signal: at stop while the train works towards it, clear once downloading and building are done (and
        // while nothing updates).
        double arm = ArmGoal;
        double turn = (arm - _arm) * Math.Min(1, seconds * 7);
        _arm += Math.Abs(turn) < 0.002 ? arm - _arm : turn;
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        double h = double.IsInfinity(availableSize.Height) ? 66 : availableSize.Height;
        double th = Math.Round(h * Share);
        _train.Measure(new Size(th * 480 / 230, th));
        return new Size(double.IsInfinity(availableSize.Width) ? 400 : availableSize.Width, h);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        double th = Math.Round(finalSize.Height * Share);
        _train.Arrange(new Rect(_x, finalSize.Height - th - 1, th * 480 / 230, th));
        return finalSize;
    }

    public override void Render(DrawingContext context)
    {
        context.DrawRectangle(Catch, null, new Rect(Bounds.Size)); // the tooltip shows anywhere on the line
        double u = Unit;
        if (_gangShown > 0)
        {
            using (context.PushOpacity(_gangShown))
            {
                DrawGang(context, u);
            }
        }

        DrawSignal(context, u);

        // The main line, in front.
        double rail = RailY;
        for (double x = 3; x < Bounds.Width; x += 12)
        {
            context.DrawRectangle(Sleeper, null, new Rect(x, rail + 1.5, 7, 3));
        }

        context.DrawRectangle(Rail, null, new Rect(0, rail, Bounds.Width, 2));
    }

    /// <summary>The second track (laid up to the gang, only sleepers after it), the trolley with the rails still to lay, and two workers.</summary>
    private void DrawGang(DrawingContext context, double u)
    {
        var (from, to) = GangStretch;
        if (to - from < 20 * u)
        {
            return;
        }

        double y = BackRailY, head = from + ((to - from) * Math.Clamp(_gangX, 0, 1));
        var sleeper = Solid(BackSleeper);
        var rail = Solid(BackRail);
        for (double x = from; x < to; x += 9 * u)
        {
            context.DrawRectangle(x <= head ? sleeper : Solid(BackSleeper, 0.55), null, new Rect(x, y + (1.2 * u), 5 * u, 2 * u));
        }

        context.DrawRectangle(rail, null, new Rect(from, y, Math.Max(0, head - from), 1.5 * u));

        // A buffer stop at the end of the stretch.
        context.DrawRectangle(Solid(SignalRed, 0.8), null, new Rect(to, y - (3.5 * u), 2.2 * u, 4.5 * u));

        // The trolley, behind the workers, with what is left to lay (people and trolley a little bigger than true).
        double done = Math.Clamp(_gangX, 0, 1);
        u *= Cartoon;
        double cart = Math.Max(from, head - (24 * u));
        context.DrawRectangle(Solid(Iron), null, new Rect(cart, y - (4.2 * u), 15 * u, 2.2 * u), 0.6 * u, 0.6 * u);
        context.DrawEllipse(Solid(Iron), null, new Point(cart + (3.5 * u), y - (1.3 * u)), 1.6 * u, 1.6 * u);
        context.DrawEllipse(Solid(Iron), null, new Point(cart + (11.5 * u), y - (1.3 * u)), 1.6 * u, 1.6 * u);
        int left = (int)Math.Ceiling(3 * (1 - done));
        for (int i = 0; i < left; i++)
        {
            context.DrawRectangle(Solid(Steel), null, new Rect(cart - (1 * u), y - ((5.6 + (1.4 * i)) * u), 17 * u, 1 * u));
        }

        // Two workers either side of the end of the rail, hammering in turn (and waving once they are done).
        bool working = _gang is >= 0 and < 1;
        double nail = head + (1 * u);
        Worker(context, u, nail - (5.5 * u), y, facing: 1, working ? _swing : -1, wave: false);
        Worker(context, u, nail + (5.5 * u), y, facing: -1, working ? _swing + 0.5 : -1, wave: !working && _doneFor < 3);
    }

    /// <summary>
    /// A worker standing on the line at <paramref name="x"/>: helmet, orange vest, a hammer. <paramref name="swing"/>
    /// counts the blows (each 0–1: a quick blow down, then up again); below 0 they lean on the hammer.
    /// </summary>
    private void Worker(DrawingContext context, double u, double x, double y, int facing, double swing, bool wave)
    {
        double blow = swing < 0 ? -1 : swing - Math.Floor(swing);
        double bob = blow is >= 0.18 and < 0.3 ? 0.5 * u : 0; // the knees give a little at the blow
        double hip = y - (5 * u) + bob, shoulder = y - (10.5 * u) + bob;
        var legs = new Pen(Solid(Trousers), 1.5 * u, lineCap: PenLineCap.Round);
        context.DrawLine(legs, new Point(x - (1.3 * u), y), new Point(x, hip));
        context.DrawLine(legs, new Point(x + (1.3 * u), y), new Point(x, hip));
        context.DrawRectangle(Solid(Vest), null, new Rect(x - (2.4 * u), shoulder, 4.8 * u, hip - shoulder + (0.6 * u)), 1 * u, 1 * u);
        context.DrawEllipse(Solid(Skin), null, new Point(x, shoulder - (2.2 * u)), 1.9 * u, 1.9 * u);
        context.DrawEllipse(Solid(Helmet), null, new Point(x, shoulder - (3.7 * u)), 2.2 * u, 1.6 * u);
        context.DrawRectangle(Solid(Helmet), null, new Rect(x - (2.7 * u), shoulder - (3.1 * u), 5.4 * u, 0.8 * u));

        // The arm with the hammer: from high behind the head, a quick blow down onto the rail, slowly up again.
        double angle; // 0 = straight ahead, positive = down
        if (blow < 0)
        {
            angle = wave ? -2.1 + (0.45 * Math.Sin(_doneFor * 11)) : 1.25; // waving, or leaning on it
        }
        else if (blow < 0.22)
        {
            angle = -1.9 + (3.05 * EaseIn(blow / 0.22));
        }
        else if (blow < 0.32)
        {
            angle = 1.15;
        }
        else
        {
            angle = 1.15 - (3.05 * EaseOut((blow - 0.32) / 0.68));
        }

        var hand = new Point(x + (facing * 0.6 * u), shoulder + (1.2 * u));
        var (dx, dy) = (Math.Cos(angle) * facing, Math.Sin(angle));
        var grip = new Point(hand.X + (dx * 3.6 * u), hand.Y + (dy * 3.6 * u));
        context.DrawLine(new Pen(Solid(Vest), 1.4 * u, lineCap: PenLineCap.Round), hand, grip);
        if (wave)
        {
            context.DrawEllipse(Solid(Skin), null, grip, 1 * u, 1 * u);
            return;
        }

        var end = new Point(grip.X + (dx * 4.8 * u), grip.Y + (dy * 4.8 * u));
        context.DrawLine(new Pen(Solid(Wood), 1 * u, lineCap: PenLineCap.Round), grip, end);
        var across = new Vector(-dy * facing, dx * facing) * (1.8 * u);
        context.DrawLine(new Pen(Solid(Steel), 2 * u, lineCap: PenLineCap.Flat), end - across, end + across);

        // A spark at the blow.
        if (blow is >= 0.2 and < 0.27)
        {
            var at = new Point(x + (facing * 5.5 * u), y - (0.5 * u));
            var spark = new Pen(Solid(Spark), 0.7 * u, lineCap: PenLineCap.Round);
            context.DrawLine(spark, at, at + new Vector(-2.2 * u, -2.2 * u));
            context.DrawLine(spark, at, at + new Vector(0, -3 * u));
            context.DrawLine(spark, at, at + new Vector(2.2 * u, -2.2 * u));
        }
    }

    /// <summary>
    /// A German semaphore signal (Formsignal) behind the line: a white arm with a red edge and a round end, level at
    /// stop and raised at an angle when the way is clear, and its lamp red or green.
    /// </summary>
    private void DrawSignal(DrawingContext context, double u)
    {
        double x = SignalX, foot = BackRailY + (1.5 * u), top = foot - (27 * u);
        context.DrawLine(new Pen(Solid(Mast), 1.6 * u), new Point(x, foot), new Point(x, top));
        context.DrawRectangle(Solid(Mast), null, new Rect(x - (2.2 * u), foot - (1.2 * u), 4.4 * u, 1.4 * u));

        // The arm turns about the top of the mast, pointing back at the train: level, or 45° up.
        double angle = -Math.PI / 4 * _arm;
        var pivot = new Point(x, top + (1.5 * u));
        using (context.PushTransform(Matrix.CreateTranslation(-pivot.X, -pivot.Y) * Matrix.CreateRotation(-angle) * Matrix.CreateTranslation(pivot.X, pivot.Y)))
        {
            var edge = new Pen(Solid(SignalRed), 0.8 * u);
            context.DrawRectangle(Brushes.White, edge, new Rect(x - (10 * u), pivot.Y - (1.3 * u), 10.5 * u, 2.6 * u), 0.6 * u, 0.6 * u);
            context.DrawEllipse(Brushes.White, edge, new Point(x - (11 * u), pivot.Y), 2.3 * u, 2.3 * u);
        }

        context.DrawEllipse(Solid(Mast), null, pivot, 1 * u, 1 * u);

        // The lamp below the arm: red at stop, green when clear, with a little glow.
        var lamp = new Point(x + (2.6 * u), top + (7 * u));
        var light = _arm > 0.5 ? Go : Stop;
        context.DrawEllipse(Solid(light, 0.22), null, lamp, 3.2 * u, 3.2 * u);
        context.DrawEllipse(Solid(light), null, lamp, 1.3 * u, 1.3 * u);
    }

    private static double EaseIn(double t) => t * t;

    private static double EaseOut(double t) => 1 - ((1 - t) * (1 - t));

    private static readonly Dictionary<(Color, int), IBrush> s_brushes = [];

    /// <summary>A brush of <paramref name="color"/> at <paramref name="alpha"/> (kept, not made every frame).</summary>
    private static IBrush Solid(Color color, double alpha = 1)
    {
        var key = (color, (int)Math.Round(alpha * 100));
        if (!s_brushes.TryGetValue(key, out var brush))
        {
            s_brushes[key] = brush = new ImmutableSolidColorBrush(color, alpha);
        }

        return brush;
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == RunningProperty && change.GetOldValue<bool>() && !change.GetNewValue<bool>())
        {
            Depart();
        }
        else if (change.Property == TripProperty && Running && change.GetNewValue<double>() < change.GetOldValue<double>() - 0.05)
        {
            Depart(); // another game's trip (the line switched games): this train goes, the next one comes for it
        }

        if (change.Property == TripProperty || change.Property == GangProperty || change.Property == ClearProperty || change.Property == RunningProperty
            || change.Property == PaceProperty || change.Property == BoundsProperty)
        {
            RequestFrame();
        }
    }

    /// <summary>The trip is over (or another one starts): this train goes off to the right, and a new one comes.</summary>
    private void Depart()
    {
        if (_phase == Phase.Follow && _x > 1)
        {
            _phase = Phase.Leaving;
            _speed = 40;
        }
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        _train.Smokes = false;
        RequestFrame();
    }

    /// <summary>Where the signal's arm goes: down (stop) while a train works towards it, else up (clear).</summary>
    private double ArmGoal => Running && _phase == Phase.Follow && !Clear ? 0 : 1;

    /// <summary>Whether anything still moves: the train, the gang, the signal's arm.</summary>
    private bool Moving => Running || Shunting || Math.Abs(Target - _x) > 0.05 || _gangShown > 0 || Math.Abs(_arm - ArmGoal) > 0.002;

    private void RequestFrame()
    {
        if (_frameRequested || !Animate || TopLevel.GetTopLevel(this) is not { } top)
        {
            return;
        }

        _frameRequested = true;
        top.RequestAnimationFrame(time =>
        {
            _frameRequested = false;
            Step(_clock.Tick(time));
            if (Moving)
            {
                RequestFrame();
            }
            else
            {
                _clock.Reset();
                _train.Speed = 0;
            }
        });
    }
}
