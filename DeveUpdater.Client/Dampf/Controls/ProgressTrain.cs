using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.Immutable;

namespace DeveUpdater.Client.Dampf.Controls;

/// <summary>
/// The status bar's line: one update builds the line to the new version, from the left to the right, by a convoy in
/// which nobody passes the one in front (see <see cref="Dampf.Trip"/>). A ground crew goes first and lays the bed (while
/// Dampf looks at the files the player has: quickly when there are none), a track gang follows and lays the rails
/// (while the new parts are downloaded and built from the player's own files), and the train waits at the start behind
/// a red signal. Once the line is finished the signal clears, the train runs over it while the new files are put in
/// place, and steams off to the right; the next one rolls in. Each crew hammers or shovels faster when its step goes
/// fast, and steps off the line once it is done.
/// </summary>
public sealed class ProgressTrain : Control
{
    /// <summary>How far the train is along the line, 0 to 1 (it runs while the new files are put in place).</summary>
    public static readonly StyledProperty<double> TripProperty = AvaloniaProperty.Register<ProgressTrain, double>(nameof(Trip));

    /// <summary>How far the ground crew is, 0 to 1; below 0 while it has not started.</summary>
    public static readonly StyledProperty<double> GroundProperty = AvaloniaProperty.Register<ProgressTrain, double>(nameof(Ground), -1);

    /// <summary>How far the track gang is, 0 to 1; below 0 while it has not started.</summary>
    public static readonly StyledProperty<double> TrackProperty = AvaloniaProperty.Register<ProgressTrain, double>(nameof(Track), -1);

    /// <summary>Whether the signal shows the way is clear (the line is finished).</summary>
    public static readonly StyledProperty<bool> ClearProperty = AvaloniaProperty.Register<ProgressTrain, bool>(nameof(Clear));

    /// <summary>Whether something is updating (else the line is finished and the train waits at the start).</summary>
    public static readonly StyledProperty<bool> RunningProperty = AvaloniaProperty.Register<ProgressTrain, bool>(nameof(Running));

    /// <summary>0 to 1: how fast the current step goes (its gauge's needle): how hard the crew at work works.</summary>
    public static readonly StyledProperty<double> PaceProperty = AvaloniaProperty.Register<ProgressTrain, double>(nameof(Pace));

    /// <summary>0 to 1: how fast building from the player's own files goes (the track gang works that hard at least).</summary>
    public static readonly StyledProperty<double> GangPaceProperty = AvaloniaProperty.Register<ProgressTrain, double>(nameof(GangPace));

    private static readonly Color RailColor = Color.Parse("#7d8794");
    private static readonly Color SleeperColor = Color.Parse("#3d3129");
    private static readonly IBrush Rail = new ImmutableSolidColorBrush(RailColor);
    private static readonly IBrush Sleeper = new ImmutableSolidColorBrush(SleeperColor);
    private static readonly IBrush Catch = new ImmutableSolidColorBrush(Colors.Transparent);
    private static readonly Color Ballast = Color.Parse("#4a4038");
    private static readonly Color Orange = Color.Parse("#ff8a2a");
    private static readonly Color Yellow = Color.Parse("#e8d23a");
    private static readonly Color Helmet = Color.Parse("#ffd23a");
    private static readonly Color HelmetWhite = Color.Parse("#e8edf2");
    private static readonly Color Trousers = Color.Parse("#2d3a4c");
    private static readonly Color Skin = Color.Parse("#e8b48a");
    private static readonly Color Wood = Color.Parse("#7a5a3a");
    private static readonly Color Iron = Color.Parse("#4a5563");
    private static readonly Color Steel = Color.Parse("#aab4c0");
    private static readonly Color Spark = Color.Parse("#ffe08a");
    private static readonly Color Gravel = Color.Parse("#8a7f72");
    private static readonly Color Mast = Color.Parse("#5b6573");
    private static readonly Color SignalRed = Color.Parse("#e0503f");
    private static readonly Color Stop = Color.Parse("#ff5a48");
    private static readonly Color Go = Color.Parse("#5ee08f");

    /// <summary>How much of the line's height the train takes (the rest above is for the crews and the signal).</summary>
    private const double Share = 0.72;

    /// <summary>How much bigger the people and their carts are drawn than true to scale (so they can be seen).</summary>
    private const double Cartoon = 1.25;

    /// <summary>Following the update (or waiting at the start); off to the right; the next one rolling in.</summary>
    private enum Phase
    {
        Follow,
        Leaving,
        Arriving,
    }

    /// <summary>A crew: how far its step is (below 0: not started), where its front is (pixels), whether it has stepped off the line.</summary>
    private sealed class Crew
    {
        public double Goal = -1, Head, Aside, Swing, DoneFor;

        public bool Out => Goal >= 0;

        public bool Done => Goal >= 1;

        /// <summary>Still on the line (in the way of whoever follows).</summary>
        public bool InTheWay => Out && Aside < 0.5;
    }

    private readonly Locomotive _train = new() { DrawsTrack = false, PuffSize = 0.45, SmokesAlways = true, IdlePuffs = (2.6, 0.3) };
    private readonly FrameClock _clock = new();
    private readonly Crew _ground = new(), _gang = new();
    private double _x, _speed;
    private Phase _phase;
    private bool _frameRequested;

    // How much the building site shows (0: a finished line, as between updates), and the signal's arm (0 stop, 1 clear).
    private double _site, _arm = 1;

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

    public double Ground
    {
        get => GetValue(GroundProperty);
        set => SetValue(GroundProperty, value);
    }

    public double Track
    {
        get => GetValue(TrackProperty);
        set => SetValue(TrackProperty, value);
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

    /// <summary>Where the front of the train is (for tests).</summary>
    internal double Nose => _x + TrainWidth;

    /// <summary>Where the ground crew is, and whether it is out and still on the line (for tests).</summary>
    internal (double Head, bool OnTheLine) GroundCrew => (_ground.Head, _ground.InTheWay && _site > 0);

    /// <summary>Where the track gang is (the end of the rails), and whether it is out and still on the line (for tests).</summary>
    internal (double Head, bool OnTheLine) TrackGang => (_gang.Head, _gang.InTheWay && _site > 0);

    /// <summary>How far behind its front a crew reaches (its cart), plus room to the next: nobody comes closer.</summary>
    internal double CrewLength => (33 * Unit * Cartoon) + (3 * Unit);

    /// <summary>Whether the building site shows (for tests).</summary>
    public bool Building => _site > 0.01;

    /// <summary>How far the signal's arm is up: 0 stop, 1 clear (for tests).</summary>
    public double SignalArm => _arm;

    /// <summary>When false, it only moves on <see cref="Step"/> (tests take pictures of exact moments).</summary>
    public bool Animate { get; set; } = true;

    /// <summary>Whether a train is leaving or arriving.</summary>
    public bool Shunting => _phase != Phase.Follow;

    /// <summary>The train's height: the line's height, less room above for the crews and the signal.</summary>
    private double TrainHeight => Math.Round(Bounds.Height * Share);

    private double TrainWidth => TrainHeight * 480 / 230;

    /// <summary>Pixels per unit of the drawings (the train is 40 high at 1).</summary>
    private double Unit => Math.Max(0.05, TrainHeight / 40);

    /// <summary>The top of the rails.</summary>
    private double RailY => Bounds.Height - TrainHeight - 1 + (TrainHeight * 212 / 230);

    /// <summary>Just behind the line (where the signal stands and where a crew steps when it is done).</summary>
    private double BehindY => RailY - (8.5 * Unit);

    /// <summary>How far the train's left end can go: its front then touches the end of the line.</summary>
    internal double Room => Math.Max(0, Bounds.Width - TrainWidth);

    /// <summary>The signal: just in front of the train waiting at the start.</summary>
    private double SignalX => TrainWidth + (5 * Unit);

    /// <summary>Where the crews' fronts go: from just past the signal (with their carts behind them) to the end of the line.</summary>
    private (double From, double To) Stretch => (SignalX + (6 * Unit) + CrewLength, Bounds.Width - (10 * Unit * Cartoon));

    private double Target => Running ? Math.Clamp(Trip, 0, 1) * Room : 0;

    private double HeadOf(double goal)
    {
        var (from, to) = Stretch;
        return from + (Math.Clamp(goal, 0, 1) * Math.Max(0, to - from));
    }

    /// <summary>Where the train goes: its target, but never into a crew still on the line in front of it.</summary>
    private double TrainGoal
    {
        get
        {
            double goal = Target;
            if (_site > 0 && _phase == Phase.Follow)
            {
                if (_gang.InTheWay)
                {
                    goal = Math.Min(goal, _gang.Head - CrewLength - TrainWidth);
                }

                if (_ground.InTheWay)
                {
                    goal = Math.Min(goal, _ground.Head - CrewLength - TrainWidth);
                }
            }

            return Math.Max(0, goal);
        }
    }

    /// <summary>Puts everything where it is going at once (for pictures).</summary>
    public void Settle()
    {
        _phase = Phase.Follow;
        Take();
        _site = Running && _ground.Out ? 1 : 0;
        foreach (var crew in new[] { _ground, _gang })
        {
            crew.Head = HeadOf(crew.Goal);
            crew.Aside = crew.Done ? 1 : 0;
        }

        if (_ground.InTheWay)
        {
            _gang.Head = Math.Min(_gang.Head, _ground.Head - CrewLength);
        }

        _x = TrainGoal;
        _arm = ArmGoal;
        InvalidateArrange();
        InvalidateVisual();
    }

    /// <summary>While the trip runs, the crews follow its steps; when it is over they stay as they are until it has gone.</summary>
    private void Take()
    {
        if (Running && _phase == Phase.Follow)
        {
            _ground.Goal = Ground;
            _gang.Goal = Track;
        }
    }

    public void Step(double seconds)
    {
        Take();
        StepSite(seconds);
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
                double target = TrainGoal;
                double step = (target - _x) * Math.Min(1, seconds * 2.5);
                _x += Math.Abs(step) < 0.05 ? target - _x : step;
                _x = Math.Min(_x, Math.Max(0, TrainGoal)); // never into a crew
                break;
        }

        double moved = seconds > 0 ? (_x - before) / seconds : 0;
        if (_phase == Phase.Arriving && _x < -TrainWidth)
        {
            moved = 0; // the jump back to the left, out of sight
        }

        _train.Speed = moved / scale;
        _train.Smokes = Running || Math.Abs(moved) > 1; // steamed up while an update runs (silently), also after start-up
        InvalidateArrange();
        InvalidateVisual();
    }

    /// <summary>The crews and the signal move on.</summary>
    private void StepSite(double seconds)
    {
        // The building site shows while a trip runs (and while its train leaves), then the line is just a line again.
        bool site = _ground.Out && (_phase == Phase.Leaving || (Running && _phase == Phase.Follow));
        _site = Math.Clamp(_site + ((site ? 3 : -2) * seconds), 0, 1);
        if (_site <= 0 && !site)
        {
            _ground.Goal = _gang.Goal = -1;
            _ground.Aside = _gang.Aside = 0;
        }

        double pace = Math.Clamp(Pace, 0, 1);
        Move(_ground, null, pace, seconds);
        Move(_gang, _ground, Math.Max(pace, Math.Clamp(GangPace, 0, 1)), seconds);

        // The signal: at stop while the line is being built, clear once it is finished (and while nothing updates).
        double arm = ArmGoal;
        double turn = (arm - _arm) * Math.Min(1, seconds * 7);
        _arm += Math.Abs(turn) < 0.002 ? arm - _arm : turn;
    }

    /// <summary>A crew walks on to where its step is, but never into the crew <paramref name="ahead"/> (nor back).</summary>
    private void Move(Crew crew, Crew? ahead, double pace, double seconds)
    {
        if (!crew.Out)
        {
            crew.Head = HeadOf(0);
            return;
        }

        double goal = HeadOf(crew.Goal);
        if (ahead is { InTheWay: true })
        {
            goal = Math.Min(goal, ahead.Head - CrewLength); // behind the crew in front (it waits at the start for room)
        }

        double move = (goal - crew.Head) * Math.Min(1, seconds * 2.5);
        crew.Head = Math.Max(crew.Head, crew.Head + (Math.Abs(move) < 0.05 ? goal - crew.Head : move));

        // Done (and where its step ends): off the line, behind it, to wave the train by.
        bool there = crew.Done && Math.Abs(HeadOf(1) - crew.Head) < 1;
        crew.Aside = Math.Clamp(crew.Aside + ((there ? 2.5 : -2.5) * seconds), 0, 1);
        if (crew.Done)
        {
            crew.DoneFor += seconds;
        }
        else
        {
            crew.DoneFor = 0;
            crew.Swing += seconds * (1.1 + (pace * 2.6)); // blows (or shovelfuls) per second
        }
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
        double u = Unit, rail = RailY, site = _site;

        // How far the line is built: the bed (sleepers) up to where the ground crew works, the rails up to where the track
        // gang works. While no gang has come, there are no new rails (unless the line is finished: nothing needed laying).
        double work = 10 * u * Cartoon;
        bool gangShows = _gang.Out && (!_ground.InTheWay || _ground.Head - _gang.Head >= CrewLength - 0.5);
        double bedTo = _ground.Out ? _ground.Head - work : Bounds.Width;
        double railsTo = gangShows ? _gang.Head - work : Clear ? Bounds.Width : Stretch.From - CrewLength;
        if (_ground.Done && _ground.Aside > 0.99)
        {
            bedTo = Bounds.Width;
        }

        if (_gang.Done && _gang.Aside > 0.99)
        {
            railsTo = Bounds.Width;
        }

        // Bare ground where nothing is built yet.
        if (site > 0 && bedTo < Bounds.Width)
        {
            context.DrawRectangle(Solid(Ballast, 0.55 * site), null, new Rect(bedTo, rail + 2, Bounds.Width - bedTo, 2.5));
        }

        for (double x = 3; x < Bounds.Width; x += 12)
        {
            context.DrawRectangle(x + 7 <= bedTo || site <= 0 ? Sleeper : Solid(SleeperColor, 1 - site), null, new Rect(x, rail + 1.5, 7, 3));
        }

        if (site > 0 && railsTo < Bounds.Width)
        {
            context.DrawRectangle(Rail, null, new Rect(0, rail, Math.Max(0, railsTo), 2));
            if (site < 1)
            {
                context.DrawRectangle(Solid(RailColor, 1 - site), null, new Rect(railsTo, rail, Bounds.Width - railsTo, 2));
            }
        }
        else
        {
            context.DrawRectangle(Rail, null, new Rect(0, rail, Bounds.Width, 2));
        }

        DrawSignal(context, u);
        if (site > 0)
        {
            using (context.PushOpacity(site))
            {
                if (_ground.Out && _ground.DoneFor < 2.5)
                {
                    using (context.PushOpacity(1 - Math.Clamp((_ground.DoneFor - 1.5) / 1, 0, 1)))
                    {
                        DrawCrew(context, u, _ground, shovels: true); // done: they wave, and go home
                    }
                }

                if (gangShows)
                {
                    DrawCrew(context, u, _gang, shovels: false); // (once there is room behind the ground crew)
                }
            }
        }
    }

    /// <summary>
    /// A crew at its front: a cart with what is left to lay (sleepers for the ground crew, rails for the track gang)
    /// and two workers, shovelling gravel or hammering spikes in turn; once done, a step back off the line, waving.
    /// </summary>
    private void DrawCrew(DrawingContext context, double u, Crew crew, bool shovels)
    {
        double head = crew.Head, done = Math.Clamp(crew.Goal, 0, 1);
        double y = RailY - (crew.Aside * (RailY - BehindY));
        u *= Cartoon; // people and carts a little bigger than true
        double cart = head - (33 * u);
        context.DrawRectangle(Solid(Iron), null, new Rect(cart, y - (4.2 * u), 15 * u, 2.2 * u), 0.6 * u, 0.6 * u);
        context.DrawEllipse(Solid(Iron), null, new Point(cart + (3.5 * u), y - (1.3 * u)), 1.6 * u, 1.6 * u);
        context.DrawEllipse(Solid(Iron), null, new Point(cart + (11.5 * u), y - (1.3 * u)), 1.6 * u, 1.6 * u);
        int left = (int)Math.Ceiling(3 * (1 - done));
        for (int i = 0; i < left; i++)
        {
            context.DrawRectangle(Solid(shovels ? Wood : Steel), null, shovels
                ? new Rect(cart + (1 * u), y - ((5.8 + (1.6 * i)) * u), 13 * u, 1.3 * u)
                : new Rect(cart - (1 * u), y - ((5.6 + (1.4 * i)) * u), 17 * u, 1 * u));
        }

        bool working = !crew.Done;
        var (vest, helmet) = shovels ? (Yellow, HelmetWhite) : (Orange, Helmet);
        double at = head - (10 * u);
        Worker(context, u, at - (5.5 * u), y, facing: 1, working ? crew.Swing : -1, wave: false, shovels, vest, helmet, crew.DoneFor);
        Worker(context, u, at + (5.5 * u), y, facing: -1, working ? crew.Swing + 0.5 : -1, wave: !working && crew.DoneFor < 3, shovels, vest, helmet, crew.DoneFor);
    }

    /// <summary>
    /// A worker standing on the line at <paramref name="x"/>: helmet, vest, and a hammer or a shovel.
    /// <paramref name="swing"/> counts the blows (each 0–1: quickly down, slowly up again); below 0 they lean on it.
    /// </summary>
    private static void Worker(DrawingContext context, double u, double x, double y, int facing, double swing, bool wave, bool shovel, Color vest, Color helmet, double doneFor)
    {
        double blow = swing < 0 ? -1 : swing - Math.Floor(swing);
        double bob = blow is >= 0.18 and < 0.3 ? 0.5 * u : 0; // the knees give a little at the blow
        double hip = y - (5 * u) + bob, shoulder = y - (10.5 * u) + bob;
        var legs = new Pen(Solid(Trousers), 1.5 * u, lineCap: PenLineCap.Round);
        context.DrawLine(legs, new Point(x - (1.3 * u), y), new Point(x, hip));
        context.DrawLine(legs, new Point(x + (1.3 * u), y), new Point(x, hip));
        context.DrawRectangle(Solid(vest), null, new Rect(x - (2.4 * u), shoulder, 4.8 * u, hip - shoulder + (0.6 * u)), 1 * u, 1 * u);
        context.DrawEllipse(Solid(Skin), null, new Point(x, shoulder - (2.2 * u)), 1.9 * u, 1.9 * u);
        context.DrawEllipse(Solid(helmet), null, new Point(x, shoulder - (3.7 * u)), 2.2 * u, 1.6 * u);
        context.DrawRectangle(Solid(helmet), null, new Rect(x - (2.7 * u), shoulder - (3.1 * u), 5.4 * u, 0.8 * u));

        // The arm with the tool: from high behind the head, quickly down to the ground in front, slowly up again.
        double angle; // 0 = straight ahead, positive = down
        if (blow < 0)
        {
            angle = wave ? -2.1 + (0.45 * Math.Sin(doneFor * 11)) : 1.25; // waving, or leaning on it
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
        context.DrawLine(new Pen(Solid(vest), 1.4 * u, lineCap: PenLineCap.Round), hand, grip);
        if (wave)
        {
            context.DrawEllipse(Solid(Skin), null, grip, 1 * u, 1 * u);
            return;
        }

        var end = new Point(grip.X + (dx * 4.8 * u), grip.Y + (dy * 4.8 * u));
        context.DrawLine(new Pen(Solid(Wood), 1 * u, lineCap: PenLineCap.Round), grip, end);
        var across = new Vector(-dy * facing, dx * facing) * (1.8 * u);
        if (shovel)
        {
            // A shovel's blade, in line with the handle; a little gravel flies off it at the top of the swing.
            var blade = new Vector(dx, dy) * (2.6 * u);
            context.DrawGeometry(Solid(Steel), null, new PolylineGeometry([end - (across * 0.7), end + (across * 0.7), end + blade + (across * 0.4), end + blade - (across * 0.4)], isFilled: true));
            if (blow is >= 0.5 and < 0.62)
            {
                for (int k = 0; k < 3; k++)
                {
                    context.DrawEllipse(Solid(Gravel), null, end + new Vector(facing * (1.5 + (k * 1.4)) * u, -(1 + k) * u), 0.6 * u, 0.6 * u);
                }
            }

            return;
        }

        context.DrawLine(new Pen(Solid(Steel), 2 * u, lineCap: PenLineCap.Flat), end - across, end + across);

        // A spark at the blow.
        if (blow is >= 0.2 and < 0.27)
        {
            var spot = new Point(x + (facing * 5.5 * u), y - (0.5 * u));
            var spark = new Pen(Solid(Spark), 0.7 * u, lineCap: PenLineCap.Round);
            context.DrawLine(spark, spot, spot + new Vector(-2.2 * u, -2.2 * u));
            context.DrawLine(spark, spot, spot + new Vector(0, -3 * u));
            context.DrawLine(spark, spot, spot + new Vector(2.2 * u, -2.2 * u));
        }
    }

    /// <summary>
    /// A German semaphore signal (Formsignal) behind the line, in front of the train at the start: a white arm with a
    /// red edge and a round end, level at stop and raised at an angle when the way is clear, and its lamp red or green.
    /// </summary>
    private void DrawSignal(DrawingContext context, double u)
    {
        double x = SignalX, foot = BehindY + (1.5 * u), top = foot - (27 * u);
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
        else if ((change.Property == TripProperty || change.Property == GroundProperty || change.Property == TrackProperty) && Running
            && change.GetNewValue<double>() < change.GetOldValue<double>() - 0.05)
        {
            Depart(); // another game's trip (the line switched games): this train goes, the next one comes for it
        }

        if (change.Property == TripProperty || change.Property == GroundProperty || change.Property == TrackProperty || change.Property == ClearProperty
            || change.Property == RunningProperty || change.Property == PaceProperty || change.Property == BoundsProperty)
        {
            RequestFrame();
        }
    }

    /// <summary>
    /// A game has arrived (installed or updated): the train runs the rest of the line and off to the right, from
    /// wherever it is. Putting the new files in place is often over before it got going.
    /// </summary>
    public void Finish()
    {
        if (_phase == Phase.Follow)
        {
            _phase = Phase.Leaving;
            _speed = 40;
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

    /// <summary>Where the signal's arm goes: down (stop) while the line is being built, else up (clear).</summary>
    private double ArmGoal => Running && _phase == Phase.Follow && !Clear ? 0 : 1;

    /// <summary>Whether anything still moves: the train, the crews, the signal's arm.</summary>
    private bool Moving => Running || Shunting || Math.Abs(Target - _x) > 0.05 || _site > 0 || Math.Abs(_arm - ArmGoal) > 0.002;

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
                _train.Smokes = false; // nothing to do: no smoke either
            }
        });
    }
}
