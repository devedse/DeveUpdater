using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.Immutable;
using Avalonia.Threading;

namespace DeveUpdater.Client.Dampf.Controls;

/// <summary>
/// A night sky behind the header and the status bar in hidden mode: small stars that twinkle, and now and then a
/// shooting star. Only moves while it is shown (and the sky is the same every time: the stars have their places), and
/// then <see cref="Rate"/> times a second: twinkling needs no more, and drawing it at every refresh of a fast screen
/// (240 a second) kept a processor core and the graphics busy for as long as hidden mode was on.
/// </summary>
public sealed class Stars : Control
{
    public static readonly StyledProperty<int> CountProperty = AvaloniaProperty.Register<Stars, int>(nameof(Count), 60);

    private const int Steps = 16;
    private static readonly IBrush[] Light = Enumerable.Range(0, Steps).Select(i => (IBrush)new ImmutableSolidColorBrush(Color.Parse("#efe6ff"), (double)i / (Steps - 1))).ToArray();
    private static readonly IBrush[] Warm = Enumerable.Range(0, Steps).Select(i => (IBrush)new ImmutableSolidColorBrush(Color.Parse("#ffd9f2"), (double)i / (Steps - 1))).ToArray();

    /// <summary>How many times a second the sky moves; a shooting star, which goes fast, twice as often.</summary>
    private const double Rate = 20;

    private readonly DispatcherTimer _timer;
    private long _last;
    private (double X, double Y, double Size, double Speed, double Phase, bool Warm)[] _stars = [];
    private double _time, _untilShooting = 4;
    private (double X, double Y, double Age)? _shooting;

    public Stars()
    {
        IsHitTestVisible = false;
        _timer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromSeconds(1 / Rate) };
        _timer.Tick += (_, _) => Move();
    }

    public int Count
    {
        get => GetValue(CountProperty);
        set => SetValue(CountProperty, value);
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        Run();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        _timer.Stop();
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == IsVisibleProperty || change.Property == BoundsProperty || change.Property == CountProperty)
        {
            if (change.Property != IsVisibleProperty)
            {
                _stars = [];
            }

            Run();
        }
    }

    private void Run()
    {
        if (!_timer.IsEnabled && IsEffectivelyVisible && TopLevel.GetTopLevel(this) != null)
        {
            _last = Environment.TickCount64;
            _timer.Start();
        }
    }

    private void Move()
    {
        if (!IsEffectivelyVisible)
        {
            _timer.Stop(); // out of hidden mode: started again when it is shown
            return;
        }

        long now = Environment.TickCount64;
        double seconds = Math.Min((now - _last) / 1000.0, FrameClock.Longest);
        _last = now;
        if (TopLevel.GetTopLevel(this) is Window { WindowState: WindowState.Minimized } or { IsVisible: false })
        {
            return; // minimised or in the tray: the sky waits
        }

        _time += seconds;
        if (_shooting is { } s)
        {
            _shooting = s.Age + seconds > 0.9 ? null : (s.X, s.Y, s.Age + seconds);
        }
        else if ((_untilShooting -= seconds) <= 0)
        {
            _untilShooting = 7 + (Random.Shared.NextDouble() * 9);
            _shooting = (Bounds.Width * (0.15 + (Random.Shared.NextDouble() * 0.6)), Bounds.Height * Random.Shared.NextDouble() * 0.4, 0);
        }

        _timer.Interval = TimeSpan.FromSeconds(1 / (_shooting == null ? Rate : 2 * Rate));
        InvalidateVisual();
    }

    public override void Render(DrawingContext context)
    {
        var size = Bounds.Size;
        if (size.Width < 1 || size.Height < 1)
        {
            return;
        }

        if (_stars.Length == 0)
        {
            var random = new Random(7);
            int count = Math.Max(1, (int)(Count * size.Width / 1200));
            _stars = Enumerable.Range(0, count).Select(_ => (
                random.NextDouble() * size.Width,
                random.NextDouble() * size.Height,
                0.5 + (random.NextDouble() * random.NextDouble() * 1.3),
                0.6 + (random.NextDouble() * 2.2),
                random.NextDouble() * Math.Tau,
                random.NextDouble() < 0.15)).ToArray();
        }

        foreach (var (x, y, s, speed, phase, warm) in _stars)
        {
            double alpha = (0.35 + (0.25 * s)) * (0.6 + (0.4 * Math.Sin((_time * speed) + phase)));
            var brush = (warm ? Warm : Light)[(int)Math.Round(Math.Clamp(alpha, 0, 1) * (Steps - 1))];
            context.DrawEllipse(brush, null, new Point(x, y), s, s);
            if (s > 1.35)
            {
                context.DrawEllipse(brush, null, new Point(x, y), s * 2.6, 0.35); // a little glint across the bigger ones
            }
        }

        if (_shooting is { } shooting)
        {
            double t = shooting.Age / 0.9, fade = Math.Sin(Math.PI * t);
            var head = new Point(shooting.X + (220 * t), shooting.Y + (60 * t));
            var tail = new Point(head.X - (70 * fade), head.Y - (19 * fade));
            var trail = new LinearGradientBrush
            {
                StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative), // the tail (it flies right and down)
                EndPoint = new RelativePoint(1, 1, RelativeUnit.Relative),
                GradientStops = { new GradientStop(Color.FromArgb(0, 239, 230, 255), 0), new GradientStop(Color.FromArgb((byte)(220 * fade), 255, 255, 255), 1) },
            };
            context.DrawLine(new Pen(trail, 1.4, lineCap: PenLineCap.Round), tail, head);
        }
    }
}
