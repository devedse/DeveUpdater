using System.Runtime.CompilerServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;

namespace DeveUpdater.Client.Dampf;

/// <summary>
/// Little animations that make Dampf feel alive: things pop in with a spring, bounce, shake, wobble and flash. Each
/// control gets its own scale, rotation and offset (<see cref="Parts"/>), so several effects can play on it at once.
/// Runs on the window's frames; tests drive it by hand (<see cref="Manual"/>, <see cref="Step"/>).
/// </summary>
public static class Juice
{
    /// <summary>A control's own transforms: scale and rotation around its centre, then an offset.</summary>
    public sealed class Transforms
    {
        public ScaleTransform Scale { get; } = new();

        public RotateTransform Rotate { get; } = new();

        public TranslateTransform Translate { get; } = new();
    }

    private sealed class Run
    {
        public required Control Target { get; init; }

        public required string Key { get; init; }

        public required double Seconds { get; init; }

        public required Action<double> Apply { get; init; }

        public double Delay { get; set; }

        public double Time { get; set; }

        public Action? Done { get; init; }
    }

    private static readonly ConditionalWeakTable<Control, Transforms> Table = new();
    private static readonly List<Run> Runs = [];
    private static bool s_frameRequested;
    private static readonly FrameClock Clock = new();

    /// <summary>When true, animations only move on <see cref="Step"/>.</summary>
    public static bool Manual { get; set; }

    /// <summary>Whether anything is animating.</summary>
    public static bool Busy => Runs.Count > 0;

    /// <summary>The transforms of <paramref name="control"/> (made, and put in place, the first time).</summary>
    public static Transforms Parts(Control control)
    {
        if (!Table.TryGetValue(control, out var parts))
        {
            parts = new Transforms();
            Table.Add(control, parts);
            control.RenderTransformOrigin = RelativePoint.Center;
            control.RenderTransform = new TransformGroup { Children = { parts.Scale, parts.Rotate, parts.Translate } };
        }

        return parts;
    }

    /// <summary>
    /// Runs <paramref name="apply"/> with the time from 0 to 1 over <paramref name="seconds"/> (after <paramref name="delay"/>),
    /// replacing what ran on the same control under the same <paramref name="key"/>.
    /// </summary>
    public static void Animate(Control target, string key, double seconds, Action<double> apply, double delay = 0, Action? done = null)
    {
        Runs.RemoveAll(r => r.Target == target && r.Key == key);
        apply(0);
        Runs.Add(new Run { Target = target, Key = key, Seconds = Math.Max(0.01, seconds), Apply = apply, Delay = delay, Done = done });
        RequestFrame(target);
    }

    /// <summary>Moves every animation on by <paramref name="seconds"/>.</summary>
    public static void Step(double seconds)
    {
        for (int i = Runs.Count - 1; i >= 0; i--)
        {
            if (i >= Runs.Count)
            {
                continue; // an animation that finished started others meanwhile
            }

            var run = Runs[i];
            if (run.Delay > 0)
            {
                run.Delay -= seconds;
                continue;
            }

            run.Time += seconds;
            double t = Math.Min(1, run.Time / run.Seconds);
            run.Apply(t);
            if (t >= 1)
            {
                Runs.Remove(run);
                run.Done?.Invoke();
            }
        }
    }

    // ---- Effects ----

    /// <summary>Pops in: from small (and see-through) to a little too big, and back to its size.</summary>
    public static void Pop(Control c, double from = 0.6, double seconds = 0.5, double delay = 0, double tilt = 0)
    {
        var p = Parts(c);
        Animate(c, "pop", seconds, t =>
        {
            double s = from + ((1 - from) * BackOut(t, 2.2));
            p.Scale.ScaleX = p.Scale.ScaleY = s;
            p.Rotate.Angle = tilt * (1 - QuadOut(t));
            c.Opacity = Math.Min(1, t * 3);
        }, delay);
    }

    /// <summary>Slides in from below while fading in.</summary>
    public static void Rise(Control c, double distance = 18, double seconds = 0.4, double delay = 0)
    {
        var p = Parts(c);
        Animate(c, "rise", seconds, t =>
        {
            p.Translate.Y = distance * (1 - CubicOut(t));
            c.Opacity = CubicOut(t);
        }, delay);
    }

    /// <summary>Jumps up and lands with a little squash.</summary>
    public static void Bounce(Control c, double height = 22, double seconds = 0.7, double delay = 0)
    {
        var p = Parts(c);
        Animate(c, "bounce", seconds, t =>
        {
            double up = t < 0.55 ? Math.Sin(t / 0.55 * Math.PI) : 0;
            p.Translate.Y = -height * up;
            double squash = t >= 0.55 ? Math.Sin((t - 0.55) / 0.45 * Math.PI) * 0.12 * (1 - t) * 2 : 0;
            p.Scale.ScaleX = 1 + squash;
            p.Scale.ScaleY = 1 - squash;
        }, delay);
    }

    /// <summary>Shakes sideways (and a little up and down), dying away.</summary>
    public static void Shake(Control c, double strength = 8, double seconds = 0.45)
    {
        var p = Parts(c);
        Animate(c, "shake", seconds, t =>
        {
            double fade = 1 - t;
            p.Translate.X = Math.Sin(t * 70) * strength * fade;
            p.Translate.Y = Math.Cos(t * 53) * strength * 0.35 * fade;
        });
    }

    /// <summary>Wobbles around its centre, dying away.</summary>
    public static void Wobble(Control c, double degrees = 6, double seconds = 0.6)
    {
        var p = Parts(c);
        Animate(c, "wobble", seconds, t => p.Rotate.Angle = Math.Sin(t * 22) * degrees * (1 - t));
    }

    /// <summary>A ring that grows out of <paramref name="ring"/>'s place and fades (a shock wave).</summary>
    public static void Ring(Control ring, double grow = 0.9, double seconds = 0.7, double delay = 0)
    {
        var p = Parts(ring);
        Animate(ring, "ring", seconds, t =>
        {
            p.Scale.ScaleX = p.Scale.ScaleY = 1 + (grow * CubicOut(t));
            ring.Opacity = t <= 0 ? 0 : 0.95 * (1 - t);
        }, delay);
    }

    // ---- Easing ----

    public static double CubicOut(double t) => 1 - Math.Pow(1 - t, 3);

    public static double QuadOut(double t) => 1 - ((1 - t) * (1 - t));

    /// <summary>Goes a little past the end and comes back.</summary>
    public static double BackOut(double t, double s = 1.70158) => 1 + ((s + 1) * Math.Pow(t - 1, 3)) + (s * Math.Pow(t - 1, 2));

    private static void RequestFrame(Control target)
    {
        if (s_frameRequested || Manual)
        {
            return;
        }

        if (TopLevel.GetTopLevel(target) is not { } top)
        {
            // Not on screen yet (a view that is being shown): start as soon as it is, so nothing stays half-way (or invisible).
            void Attached(object? sender, VisualTreeAttachmentEventArgs e)
            {
                target.AttachedToVisualTree -= Attached;
                RequestFrame(target);
            }

            target.AttachedToVisualTree += Attached;
            return;
        }

        s_frameRequested = true;
        top.RequestAnimationFrame(time =>
        {
            s_frameRequested = false;
            Step(Clock.Tick(time));
            if (Runs.Count > 0 && Runs.Find(r => TopLevel.GetTopLevel(r.Target) != null) is { } next)
            {
                RequestFrame(next.Target);
            }
            else
            {
                Clock.Reset();

                // What is not on screen now finishes at once (it would otherwise wait half-way, or stay invisible).
                foreach (var run in Runs.ToList())
                {
                    Runs.Remove(run);
                    run.Apply(1);
                    run.Done?.Invoke();
                }
            }
        });
    }
}
