namespace DeveUpdater.Client.Dampf.Sound;

/// <summary>Repeatable white noise (xorshift), so a sound with the same seed always sounds the same.</summary>
internal sealed class Noise(int seed)
{
    private uint _state = (uint)seed * 2654435761u | 1u;

    /// <summary>The next sample, evenly spread over -1..1.</summary>
    public float Next()
    {
        _state ^= _state << 13;
        _state ^= _state >> 17;
        _state ^= _state << 5;
        return (_state >> 8) * (2f / (1 << 24)) - 1f;
    }

    /// <summary>A number in <paramref name="min"/>..<paramref name="max"/>.</summary>
    public double Between(double min, double max) => min + (max - min) * (Next() + 1) / 2;
}

/// <summary>A one-pole filter: a gentle (6 dB per octave) low-pass, or high-pass (the input minus the low-pass).</summary>
internal sealed class OnePole
{
    private float _a, _low;

    public OnePole(double cutoff) => SetCutoff(cutoff);

    public void SetCutoff(double cutoff) => _a = (float)(1 - Math.Exp(-2 * Math.PI * Math.Min(cutoff, SoundSynth.Rate * 0.45) / SoundSynth.Rate));

    public float LowPass(float x) => _low += _a * (x - _low);

    public float HighPass(float x) => x - LowPass(x);
}

/// <summary>A biquad filter (the "Audio EQ Cookbook" one): band-pass with 0 dB at its centre, or low-pass.</summary>
internal sealed class Biquad
{
    private double _b0, _b1, _b2, _a1, _a2, _x1, _x2, _y1, _y2;

    public static Biquad BandPass(double centre, double q)
    {
        var f = new Biquad();
        f.SetBandPass(centre, q);
        return f;
    }

    public static Biquad LowPass(double cutoff, double q = 0.707)
    {
        var f = new Biquad();
        f.SetLowPass(cutoff, q);
        return f;
    }

    /// <summary>Retunes the band-pass (for sweeps); the filter keeps its state, so this does not click.</summary>
    public void SetBandPass(double centre, double q)
    {
        double w = 2 * Math.PI * Math.Clamp(centre, 20, SoundSynth.Rate * 0.45) / SoundSynth.Rate, alpha = Math.Sin(w) / (2 * q), a0 = 1 + alpha;
        (_b0, _b1, _b2, _a1, _a2) = (alpha / a0, 0, -alpha / a0, -2 * Math.Cos(w) / a0, (1 - alpha) / a0);
    }

    public void SetLowPass(double cutoff, double q)
    {
        double w = 2 * Math.PI * Math.Clamp(cutoff, 20, SoundSynth.Rate * 0.45) / SoundSynth.Rate, alpha = Math.Sin(w) / (2 * q), a0 = 1 + alpha, c = Math.Cos(w);
        (_b0, _b1, _b2, _a1, _a2) = ((1 - c) / 2 / a0, (1 - c) / a0, (1 - c) / 2 / a0, -2 * c / a0, (1 - alpha) / a0);
    }

    public float Process(float x)
    {
        double y = _b0 * x + _b1 * _x1 + _b2 * _x2 - _a1 * _y1 - _a2 * _y2;
        (_x2, _x1, _y2, _y1) = (_x1, x, _y1, y);
        return (float)y;
    }
}
