namespace DeveUpdater.Client.Dampf;

/// <summary>
/// The time between two frames of an animation, from the frame times the window gives (one per screen refresh). The
/// timer behind them wobbles by a millisecond or two, which makes things that move at a steady speed stutter a little;
/// so the time is smoothed: steady frames give a steady step. A frame that really took long (the computer was busy) is
/// taken as it is, up to a tenth of a second (after that, the animation waits rather than jumps).
/// </summary>
public sealed class FrameClock
{
    /// <summary>The longest step: after a longer pause (a minimised window), animations carry on rather than jump.</summary>
    public const double Longest = 0.1;

    private TimeSpan? _last;
    private double _step = 1 / 60.0;

    /// <summary>The time to move on by for the frame at <paramref name="now"/>, in seconds.</summary>
    public double Tick(TimeSpan now)
    {
        if (_last is not { } last)
        {
            _last = now;
            return _step; // the first frame after a pause: one ordinary frame
        }

        _last = now;
        double real = (now - last).TotalSeconds;
        if (real <= 0)
        {
            return 0;
        }

        // Much longer than the frames so far: the computer was busy. Take it as it is (smoothing would make the
        // animation lag behind for a while). Otherwise follow the real frame time gently.
        _step = real > _step * 1.7 || real < _step * 0.45 ? real : _step + ((real - _step) * 0.2);
        return Math.Min(_step, Longest);
    }

    /// <summary>The animation stops: the next frame starts afresh.</summary>
    public void Reset() => _last = null;
}
