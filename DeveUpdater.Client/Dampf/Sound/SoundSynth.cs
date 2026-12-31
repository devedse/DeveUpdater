namespace DeveUpdater.Client.Dampf.Sound;

/// <summary>
/// Makes Dampf's sounds from nothing but maths (no sound files in the program): steam whistles, the chuff-chuff of a
/// locomotive pulling away, steam hissing out of a valve, a station bell. Mono, 44.1 kHz, peaks at 0.8.
/// </summary>
/// <remarks>
/// The building blocks: <see cref="Whistle"/> (a chord of slightly detuned whistle pipes with breath, a little pitch
/// scoop at the start and a droop at the end), <see cref="Chuff"/> (a burst of filtered noise with a low thump, plus the
/// hiss of the open cylinder cocks while the engine gets going), <see cref="Steam"/> (band-passed noise that sputters)
/// and <see cref="Strike"/> (the partials of a small bell). Each sound with the same seed comes out exactly the same.
/// </remarks>
internal static class SoundSynth
{
    public const int Rate = 44100;

    /// <summary>What every sound is normalised to.</summary>
    public const float Peak = 0.8f;

    /// <summary>The five pipes of the chime whistle: D#4, F#4, G#4, B4, D#5 (the classic "hooo" chord).</summary>
    private static readonly double[] Chime = [311.13, 369.99, 415.30, 493.88, 622.25];

    private static readonly double[] ChimeLevels = [1.0, 0.9, 0.85, 0.75, 0.55];

    public static float[] Render(Sfx sfx, int seed)
    {
        var rng = new Noise(seed * 7919 + (int)sfx * 104729 + 17);
        float[] sound = sfx switch
        {
            Sfx.Click => Click(rng),
            Sfx.Toot => Toot(rng),
            Sfx.TootToot => TootToot(rng),
            Sfx.Departure => Departure(rng),
            Sfx.Chuff => SingleChuff(rng),
            Sfx.Hiss => Hiss(rng),
            Sfx.Ding => Ding(rng),
            Sfx.Wrong => Wrong(rng),
            Sfx.Whoosh => Whoosh(rng),
            Sfx.SadToot => SadToot(rng),
            Sfx.HiddenOn => Hidden(rng, on: true),
            Sfx.HiddenOff => Hidden(rng, on: false),
            _ => [],
        };
        return Finish(sound, fadeIn: sfx == Sfx.Click ? 0.0004 : 0.004, drive: sfx is Sfx.Departure or Sfx.Chuff ? 2.5 : 0);
    }

    private static float[] Buffer(double seconds) => new float[(int)(seconds * Rate)];

    private static int At(double seconds) => (int)(seconds * Rate);

    /// <summary>0 → 1 with a soft start and end.</summary>
    private static double Smooth(double x)
    {
        x = Math.Clamp(x, 0, 1);
        return x * x * (3 - 2 * x);
    }

    // ---- The sounds ----

    /// <summary>A brass valve clacking shut: two quick metallic hits.</summary>
    private static float[] Click(Noise rng)
    {
        var buf = Buffer(0.075);
        double pitch = rng.Between(0.92, 1.08);
        Hit(buf, 0, 1.0, pitch, rng);
        Hit(buf, 0.017, 0.45, pitch * 1.06, rng);
        return buf;
    }

    private static void Hit(float[] buf, double start, double level, double pitch, Noise rng)
    {
        (double F, double A, double Tau)[] modes = [(380, 0.7, 0.014), (1460, 0.5, 0.018), (2350, 0.6, 0.012), (3900, 0.35, 0.007)];
        var phases = new double[modes.Length];
        var air = new OnePole(2500);
        int i0 = At(start);
        for (int j = 0; i0 + j < buf.Length; j++)
        {
            double t = (double)j / Rate, attack = Math.Min(1, t / 0.0003), sum = 0;
            for (int m = 0; m < modes.Length; m++)
            {
                phases[m] += 2 * Math.PI * modes[m].F * pitch / Rate;
                sum += modes[m].A * Math.Exp(-t / modes[m].Tau) * Math.Sin(phases[m]);
            }

            sum += 0.6 * air.HighPass(rng.Next()) * Math.Exp(-t / 0.0015);
            buf[i0 + j] += (float)(level * attack * sum);
        }
    }

    /// <summary>One whistle blast, ending in a puff of steam.</summary>
    private static float[] Toot(Noise rng)
    {
        var buf = Buffer(0.72);
        Whistle(buf, 0, 0.42, Chime, ChimeLevels, rng);
        Steam(buf, 0.52, 0.02, 0.02, 0.06, 0.05, rng);
        return buf;
    }

    /// <summary>"Toot—tooooot": a short and a long blast (the password was right, off we go).</summary>
    private static float[] TootToot(Noise rng)
    {
        var buf = Buffer(1.85);
        Whistle(buf, 0, 0.2, Chime, ChimeLevels, rng, release: 0.1);
        Whistle(buf, 0.48, 1.0, Chime, ChimeLevels, rng, release: 0.2);
        Steam(buf, 1.6, 0.03, 0.03, 0.07, 0.05, rng);
        return buf;
    }

    /// <summary>
    /// A locomotive pulling away: slow heavy chuffs with the cylinder cocks hissing, quicker and quicker (from 0.55 s
    /// apart to about 0.16 s), strong and weak in turn, and quieter and duller as it leaves.
    /// </summary>
    private static float[] Departure(Noise rng)
    {
        var buf = Buffer(4.3);
        double t = 0.02;
        for (int k = 0; t < 4.0; k++)
        {
            double accent = k % 2 == 0 ? 1.0 : 0.72;
            Chuff(buf, t, accent * rng.Between(0.9, 1.1), cocks: 0.9 * Math.Exp(-k / 2.5), rng);
            t += 0.15 + 0.40 * Math.Exp(-k / 3.2);
        }

        // Now and then the safety valve lets off a little steam.
        Steam(buf, rng.Between(1.15, 1.35), 0.04, 0.12, 0.09, 0.22, rng);
        Steam(buf, rng.Between(2.5, 2.8), 0.04, 0.1, 0.08, 0.2, rng);

        // Going away: from 1.8 s on, quieter and duller (less high sound reaches you from further away).
        var distance = new OnePole(9000);
        for (int i = 0; i < buf.Length; i++)
        {
            double time = (double)i / Rate, away = Math.Clamp((time - 1.8) / 2.4, 0, 1);
            if (i % 32 == 0)
            {
                distance.SetCutoff(9000 * (1 - 0.75 * away));
            }

            buf[i] = (float)(distance.LowPass(buf[i]) * Math.Pow(1 - away, 1.6));
        }

        return buf;
    }

    private static float[] SingleChuff(Noise rng)
    {
        var buf = Buffer(0.55);
        Chuff(buf, 0.002, rng.Between(0.9, 1.0), cocks: 0.35, rng);
        return buf;
    }

    /// <summary>Steam escaping from a valve: soft, with a little sputter; a different length and colour per seed.</summary>
    private static float[] Hiss(Noise rng)
    {
        var buf = Buffer(0.85);
        Steam(buf, 0, 0.05, rng.Between(0.15, 0.25), rng.Between(0.1, 0.13), 1.0, rng, colour: rng.Between(0.85, 1.15));
        return buf;
    }

    /// <summary>A station bell: ding-ding.</summary>
    private static float[] Ding(Noise rng)
    {
        var buf = Buffer(1.7);
        Strike(buf, 0, 1.0, rng);
        Strike(buf, 0.3, 0.85, rng);
        return buf;
    }

    /// <summary>
    /// Hidden mode: a rush of steam under a run of small glassy bells, up (on) or down (off), ending in a whistle: a
    /// low, mysterious minor chord going on, an ordinary toot going back.
    /// </summary>
    private static float[] Hidden(Noise rng, bool on)
    {
        var buf = Buffer(2.4);
        Steam(buf, 0, 0.12, 0.25, 0.7, 0.35, rng, colour: on ? 0.8 : 1.1);

        // D minor with an added ninth: D5 F5 A5 E6 A6 D7 (up), or the other way.
        double[] run = [587.33, 698.46, 880.00, 1318.51, 1760.00, 2349.32];
        for (int k = 0; k < run.Length; k++)
        {
            int note = on ? k : run.Length - 1 - k;
            Glass(buf, 0.05 + (k * 0.085), run[note], 0.55 - (0.04 * k), rng);
        }

        if (on)
        {
            Whistle(buf, 0.62, 0.9, [293.66, 349.23, 440.00], [1, 0.8, 0.6], rng, release: 0.5, scoop: 0.06, breath: 1.2,
                vibrato: t => 0.006, vibratoRate: 4.5);
        }
        else
        {
            Whistle(buf, 0.62, 0.32, Chime, ChimeLevels, rng);
            Steam(buf, 1.1, 0.02, 0.02, 0.06, 0.05, rng);
        }

        return buf;
    }

    /// <summary>A small glass bell (a celesta's note): a pure tone with a few quick overtones, shimmering a little.</summary>
    private static void Glass(float[] buf, double start, double f0, double level, Noise rng)
    {
        (double Ratio, double A, double Tau)[] partials = [(1, 1, 0.55), (2.0, 0.35, 0.22), (3.0, 0.12, 0.12), (4.2, 0.08, 0.06)];
        double detune = rng.Between(0.6, 1.4);
        int i0 = At(start);
        for (int j = 0; i0 + j < buf.Length && j < At(1.6); j++)
        {
            double t = (double)j / Rate, attack = Math.Min(1, t / 0.002), sum = 0;
            foreach (var (ratio, a, tau) in partials)
            {
                double f = f0 * ratio;
                sum += a * Math.Exp(-t / tau) * 0.5 * (Math.Sin(2 * Math.PI * f * t) + Math.Sin(2 * Math.PI * (f + detune) * t));
            }

            buf[i0 + j] += (float)(level * attack * sum);
        }
    }

    /// <summary>
    /// The whistle running out of steam: "wah" and a long drooping "wahhh" that wobbles, in a sad minor third, ending
    /// in a sigh of steam (the password was wrong).
    /// </summary>
    private static float[] Wrong(Noise rng)
    {
        var buf = Buffer(1.65);
        Whistle(buf, 0, 0.26, [493.88, 587.33], [1, 0.8], rng, release: 0.1, scoop: 0.03, glide: t => 1 - 0.05 * Math.Min(1, t / 0.36));
        Whistle(buf, 0.42, 0.75, [440.0, 523.25], [1, 0.8], rng, release: 0.25, scoop: 0.03, breath: 0.9,
            glide: t => 1 - 0.22 * Smooth(t / 0.95),
            vibrato: t => 0.004 + 0.03 * Smooth((t - 0.25) / 0.3), vibratoRate: 6.5);
        Steam(buf, 1.3, 0.04, 0.05, 0.08, 0.12, rng);
        return buf;
    }

    /// <summary>
    /// The whistle's sad goodbye when the sound is turned off: "poot, poot, poooooot", each a step lower, in a sad minor
    /// third; the last one sags a long way down while its wobble grows and slows, as if the boiler runs dry; then the
    /// last of the steam sputters out.
    /// </summary>
    private static float[] SadToot(Noise rng)
    {
        var buf = Buffer(3.0);
        Whistle(buf, 0, 0.17, [392.00, 466.16], [1, 0.75], rng, release: 0.08, scoop: 0.03);
        Whistle(buf, 0.36, 0.17, [369.99, 440.00], [1, 0.75], rng, release: 0.08, scoop: 0.03);
        Whistle(buf, 0.72, 1.45, [349.23, 415.30], [1, 0.75], rng, release: 0.45, scoop: 0.04, breath: 1.1,
            glide: t => 1 - 0.32 * Smooth(Math.Max(0, t - 0.25) / 1.6),
            vibrato: t => 0.004 + 0.045 * Smooth((t - 0.35) / 0.9), vibratoRate: 4.2);
        Steam(buf, 2.55, 0.01, 0.02, 0.05, 0.10, rng);
        Steam(buf, 2.7, 0.01, 0.01, 0.04, 0.06, rng);
        Steam(buf, 2.82, 0.01, 0.01, 0.03, 0.035, rng);
        return buf;
    }

    /// <summary>A soft rush of steam going by: noise through a band that sweeps up and back down.</summary>
    private static float[] Whoosh(Noise rng)
    {
        double length = 0.42, top = rng.Between(1900, 2700);
        var buf = Buffer(length);
        var band = Biquad.BandPass(450, 0.9);
        var air = new OnePole(3000);
        for (int i = 0; i < buf.Length; i++)
        {
            double u = (double)i / buf.Length;
            if (i % 16 == 0)
            {
                band.SetBandPass(450 + (top - 450) * Math.Pow(Math.Sin(Math.PI * Math.Min(1, u * 1.1)), 1.5), 0.9);
            }

            float x = rng.Next();
            double env = Math.Pow(Math.Sin(Math.PI * Math.Pow(u, 0.8)), 2);
            buf[i] = (float)(env * (3 * band.Process(x) + 0.15 * air.HighPass(x)));
        }

        return buf;
    }

    // ---- Building blocks ----

    /// <summary>
    /// A blast of a chime whistle from <paramref name="start"/> seconds: every pipe slightly detuned and with its own
    /// vibrato, starting a bit flat and scooping up to pitch, breathy at the start, drooping a little as the steam is
    /// shut off over <paramref name="release"/>.
    /// </summary>
    /// <param name="hold">How long it blows at full strength (including the attack).</param>
    /// <param name="glide">A pitch factor over time (1: none), for a whistle that droops.</param>
    /// <param name="vibrato">The vibrato depth over time (default 0.4 %).</param>
    private static void Whistle(float[] buf, double start, double hold, double[] freqs, double[] levels, Noise rng,
        double release = 0.15, double attack = 0.06, double scoop = 0.06, double breath = 0.6,
        Func<double, double>? glide = null, Func<double, double>? vibrato = null, double vibratoRate = 5.5)
    {
        int voices = freqs.Length;
        var phases = new double[voices];
        var detune = new double[voices];
        var vibPhase = new double[voices];
        var vibRate = new double[voices];
        for (int k = 0; k < voices; k++)
        {
            detune[k] = Math.Pow(2, rng.Between(-5, 5) / 1200); // a few cents out, as real pipes are
            vibPhase[k] = rng.Between(0, 2 * Math.PI);
            vibRate[k] = vibratoRate * rng.Between(0.93, 1.07);
        }

        double levelSum = levels.Sum();
        var breathHigh = Biquad.BandPass(2400, 0.9);
        var breathLow = Biquad.BandPass(freqs.Average() * 2, 2.5);
        int i0 = At(start), n = At(hold + release);
        for (int j = 0; j < n && i0 + j < buf.Length; j++)
        {
            double t = (double)j / Rate;
            double env = t < attack ? Smooth(t / attack) : t < hold ? 1 : Math.Pow(1 - (t - hold) / release, 2);
            double chiff = Math.Exp(-t / 0.035);
            double pitch = (1 - scoop * Math.Exp(-t / 0.045)) * (t > hold ? 1 - 0.025 * (t - hold) / release : 1) * (glide?.Invoke(t) ?? 1);
            double depth = vibrato?.Invoke(t) ?? 0.004, tone = 0;
            for (int k = 0; k < voices; k++)
            {
                double f = freqs[k] * detune[k] * pitch * (1 + depth * Math.Sin(2 * Math.PI * vibRate[k] * t + vibPhase[k]));
                phases[k] += 2 * Math.PI * f / Rate;
                double p = phases[k];
                tone += levels[k] * (Math.Sin(p) + 0.22 * Math.Sin(2 * p) + 0.07 * Math.Sin(3 * p));
            }

            float noise = rng.Next();
            double air = breathHigh.Process(noise) * (0.8 + 2.5 * chiff) + 1.5 * breathLow.Process(noise);
            double flutter = 1 + 0.025 * Math.Sin(2 * Math.PI * 6.7 * t);
            buf[i0 + j] += (float)(env * flutter * (tone + breath * levelSum * air));
        }
    }

    /// <summary>
    /// One chuff from <paramref name="start"/> seconds: a burst of low noise ("whoomph"), the "sh" of the exhaust steam
    /// and a low thump; <paramref name="cocks"/> adds the long hiss of open cylinder cocks (strong when starting off).
    /// </summary>
    private static void Chuff(float[] buf, double start, double strength, double cocks, Noise rng)
    {
        var body = Biquad.BandPass(rng.Between(330, 460), 0.7);
        var bodyLow = Biquad.LowPass(1300);
        var steamHigh = new OnePole(1400);
        var steamLow = new OnePole(6500);
        var cock1 = new OnePole(2200);
        var cock2 = new OnePole(2200);
        double thump = 0;
        int i0 = At(start), n = At(cocks > 0.05 ? 1.2 : 0.5);
        for (int j = 0; j < n && i0 + j < buf.Length; j++)
        {
            double t = (double)j / Rate, attack = Math.Min(1, t / 0.004);
            double eBody = attack * Math.Exp(-t / 0.055);
            double eSteam = Math.Min(1, t / 0.006) * Math.Exp(-t / 0.08);
            double eThump = attack * Math.Exp(-t / 0.035);
            double eCock = Math.Min(1, t / 0.02) * Math.Exp(-t / 0.22);
            float x = rng.Next();
            double b = bodyLow.Process(body.Process(x));
            double s = steamLow.LowPass(steamHigh.HighPass(x));
            thump += 2 * Math.PI * (48 + 30 * Math.Exp(-t / 0.02)) / Rate;
            double c = cock2.HighPass(cock1.HighPass(rng.Next()));
            buf[i0 + j] += (float)(strength * (4.5 * eBody * b + 0.6 * eSteam * s + 0.15 * eThump * Math.Sin(thump)) + cocks * 0.55 * eCock * c);
        }
    }

    /// <summary>
    /// Steam out of a valve from <paramref name="start"/> seconds: band-passed noise that swells in over
    /// <paramref name="attack"/>, holds, and dies away with time constant <paramref name="decay"/>, sputtering a little.
    /// </summary>
    /// <param name="colour">Above 1 brighter, below 1 darker.</param>
    private static void Steam(float[] buf, double start, double attack, double hold, double decay, double level, Noise rng, double colour = 1)
    {
        var high1 = new OnePole(1800 * colour);
        var high2 = new OnePole(1800 * colour);
        var low = Biquad.LowPass(5500 * colour, 0.6);
        var sputter = new OnePole(12);
        int i0 = At(start), n = At(attack + hold + 6 * decay);
        for (int j = 0; j < n && i0 + j < buf.Length; j++)
        {
            double t = (double)j / Rate;
            double env = t < attack ? Smooth(t / attack) : t < attack + hold ? 1 : Math.Exp(-(t - attack - hold) / decay);
            double wobble = Math.Max(0.2, 1 + 12 * sputter.LowPass(rng.Next()));
            float x = low.Process(high2.HighPass(high1.HighPass(rng.Next())));
            buf[i0 + j] += (float)(level * env * wobble * x);
        }
    }

    /// <summary>One strike of a small bell from <paramref name="start"/> seconds: its partials, each a pair of oscillators a hair apart (the shimmer).</summary>
    private static void Strike(float[] buf, double start, double level, Noise rng)
    {
        const double f0 = 1174.66; // D6
        (double Ratio, double A, double Tau)[] partials = [(1, 1, 1.0), (2.0, 0.3, 0.45), (2.76, 0.45, 0.32), (4.07, 0.2, 0.18), (5.40, 0.12, 0.1)];
        var tick = new OnePole(3000);
        int i0 = At(start);
        for (int j = 0; i0 + j < buf.Length; j++)
        {
            double t = (double)j / Rate, attack = Math.Min(1, t / 0.0008), sum = 0;
            foreach (var (ratio, a, tau) in partials)
            {
                double f = f0 * ratio;
                sum += a * Math.Exp(-t / tau) * 0.5 * (Math.Sin(2 * Math.PI * f * t) + Math.Sin(2 * Math.PI * (f + 0.9) * t));
            }

            sum += 0.25 * tick.HighPass(rng.Next()) * Math.Exp(-t / 0.003);
            buf[i0 + j] += (float)(level * attack * sum);
        }
    }

    /// <summary>
    /// The finish every sound gets: no DC, the silent tail cut off, a short fade at both ends (no click when it starts
    /// or stops), and a peak of <see cref="Peak"/>.
    /// </summary>
    /// <param name="drive">
    /// Above 0, rounds off the loudest moments (a soft clipper) so that sounds that are mostly short bursts (chuffs)
    /// are not much quieter than the rest at the same peak.
    /// </param>
    private static float[] Finish(float[] sound, double fadeIn, double drive = 0)
    {
        if (sound.Length == 0)
        {
            return sound;
        }

        // DC blocker (removes anything below ~35 Hz).
        float previousIn = 0, previousOut = 0;
        for (int i = 0; i < sound.Length; i++)
        {
            float y = sound[i] - previousIn + 0.995f * previousOut;
            previousIn = sound[i];
            sound[i] = previousOut = y;
        }

        float peak = sound.Max(Math.Abs);
        if (peak <= 0 || float.IsNaN(peak))
        {
            return sound;
        }

        if (drive > 0)
        {
            float gain = (float)drive / peak, top = MathF.Tanh((float)drive);
            for (int i = 0; i < sound.Length; i++)
            {
                sound[i] = MathF.Tanh(sound[i] * gain) / top;
            }

            peak = 1;
        }

        int end = sound.Length;
        while (end > 1 && Math.Abs(sound[end - 1]) < peak * 0.0015)
        {
            end--;
        }

        if (end < sound.Length)
        {
            Array.Resize(ref sound, Math.Min(sound.Length, end + At(0.005)));
        }

        int inLength = Math.Max(1, At(fadeIn)), outLength = Math.Min(At(0.012), sound.Length / 4);
        for (int i = 0; i < inLength && i < sound.Length; i++)
        {
            sound[i] *= (float)i / inLength;
        }

        for (int i = 0; i < outLength; i++)
        {
            sound[sound.Length - 1 - i] *= (float)i / outLength;
        }

        float scale = Peak / peak;
        for (int i = 0; i < sound.Length; i++)
        {
            sound[i] *= scale;
        }

        return sound;
    }
}
