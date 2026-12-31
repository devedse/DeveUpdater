using DeveUpdater.Client.Dampf.Sound;

namespace DeveUpdater.Client.Tests;

/// <summary>
/// Checks of Dampf's sound effects (made in code, so they can be checked without speakers): each one renders, is not
/// silent, stays within -1..1, starts and ends at silence (no click), has a sensible length, and comes out the same for
/// the same seed. With DAMPF_SOUNDS_OUT set to a folder, every sound is also written there as a WAV file to listen to.
/// </summary>
internal static class SoundChecks
{
    public static void Run()
    {
        string? output = Environment.GetEnvironmentVariable("DAMPF_SOUNDS_OUT");
        if (!string.IsNullOrEmpty(output))
        {
            Directory.CreateDirectory(output);
        }

        foreach (var sfx in Enum.GetValues<Sfx>())
        {
            for (int seed = 0; seed < SoundBoard.Variants(sfx); seed++)
            {
                var samples = SoundBoard.Render(sfx, seed);
                string name = SoundBoard.Variants(sfx) > 1 ? $"{sfx} (variant {seed})" : sfx.ToString();
                double seconds = samples.Length / 44100.0;
                var (shortest, longest) = Length(sfx);
                Check(seconds >= shortest && seconds <= longest, $"{name} lasts {seconds:0.00} s, expected {shortest}–{longest} s.");
                Check(samples.All(float.IsFinite), $"{name} has samples that are not numbers.");
                float peak = samples.Max(Math.Abs);
                Check(peak <= 1f, $"{name} goes outside -1..1 (peak {peak}).");
                Check(peak > 0.5f, $"{name} is (nearly) silent (peak {peak}).");
                double rms = Math.Sqrt(samples.Average(s => (double)s * s));
                Check(rms > 0.01, $"{name} is (nearly) silent (RMS {rms:0.0000}).");
                Check(Math.Abs(samples[0]) < 0.01f && Math.Abs(samples[^1]) < 0.01f, $"{name} does not start and end at silence ({samples[0]}, {samples[^1]}): it would click.");
                Check(samples.AsSpan().SequenceEqual(SoundBoard.Render(sfx, seed)), $"{name} differs between two renders with the same seed.");
                if (!string.IsNullOrEmpty(output))
                {
                    Wav.Write(Path.Combine(output, (SoundBoard.Variants(sfx) > 1 ? $"{sfx}-{seed}" : sfx.ToString()) + ".wav"), samples);
                }
            }

            if (SoundBoard.Variants(sfx) > 1)
            {
                Check(!SoundBoard.Render(sfx, 0).AsSpan().SequenceEqual(SoundBoard.Render(sfx, 1)), $"The variants of {sfx} are all the same.");
            }
        }

        // Playing never throws, also with silly numbers (there may be no sound device at all here).
        SoundBoard.Play(Sfx.Click, volume: double.NaN);
        SoundBoard.Play(Sfx.Click, pitch: double.PositiveInfinity, volume: 0);

        // A WAV file is a 44-byte header and 16-bit samples.
        var wav = Wav.Encode([0f, 1f, -1f]);
        Check(wav.Length == 44 + 6 && wav[0] == 'R' && wav[8] == 'W', "A WAV file does not have the expected header.");
    }

    /// <summary>The shortest and longest each sound may be, in seconds.</summary>
    private static (double Shortest, double Longest) Length(Sfx sfx) => sfx switch
    {
        Sfx.Click => (0.02, 0.1),
        Sfx.Toot => (0.4, 0.9),
        Sfx.TootToot => (1.4, 2.2),
        Sfx.Departure => (3.0, 4.6),
        Sfx.Chuff => (0.1, 0.7),
        Sfx.Hiss => (0.4, 1.0),
        Sfx.Ding => (0.8, 2.0),
        Sfx.Wrong => (1.0, 2.0),
        Sfx.Whoosh => (0.2, 0.6),
        Sfx.SadToot => (2.5, 3.2),
        Sfx.HiddenOn or Sfx.HiddenOff => (1.2, 2.6),
        _ => (0, 0),
    };

    private static void Check(bool condition, string message)
    {
        if (!condition)
        {
            throw new InvalidOperationException("Sound check failed: " + message);
        }
    }
}
