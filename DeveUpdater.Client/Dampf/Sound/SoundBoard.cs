using System.Collections.Concurrent;
using System.Diagnostics;

namespace DeveUpdater.Client.Dampf.Sound;

/// <summary>Dampf's sound effects.</summary>
public enum Sfx
{
    /// <summary>A brass valve clacking: for buttons (quiet).</summary>
    Click,

    /// <summary>One steam-whistle blast.</summary>
    Toot,

    /// <summary>A short and a long blast: the password was right.</summary>
    TootToot,

    /// <summary>A locomotive pulling away, chuff-chuff ever quicker, fading out (about 4 s).</summary>
    Departure,

    /// <summary>One chuff.</summary>
    Chuff,

    /// <summary>Steam softly escaping from a valve (played often, so gentle).</summary>
    Hiss,

    /// <summary>A station bell, ding-ding: a game was installed or updated.</summary>
    Ding,

    /// <summary>A sad whistle running out of steam: the password was wrong.</summary>
    Wrong,

    /// <summary>A soft rush of steam, for changing pages.</summary>
    Whoosh,

    /// <summary>"Poot, poot, poooooot": the whistle's sad goodbye when the sound is turned off.</summary>
    SadToot,

    /// <summary>Hidden mode goes on: a rush of steam and a glittering run of bells going up, to a low whistle.</summary>
    HiddenOn,

    /// <summary>Hidden mode goes off: the bells run down again, and an ordinary toot.</summary>
    HiddenOff,
}

/// <summary>
/// Plays Dampf's sound effects, which are made in code (see <see cref="SoundSynth"/>) the first time they are needed.
/// On Windows they are mixed and played through waveOut (<see cref="WaveOutPlayer"/>); elsewhere each is played by the
/// system's own player (pw-play, paplay, aplay or afplay; <see cref="ProcessPlayer"/>). No sound device or player means
/// silence, never an error.
/// </summary>
public static class SoundBoard
{
    private static readonly ConcurrentDictionary<(Sfx Sfx, int Seed), float[]> s_samples = new();
    private static readonly Lock s_lock = new();
    private static ISoundOutput? s_output;
    private static bool s_shutDown;
    private static double s_volume = 0.8;

    /// <summary>Every sound as it is played (for tests: how quiet Dampf is).</summary>
    internal static event Action<Sfx>? Played;

    /// <summary>Every clip (a game's own sound) as it is played, by its name (for tests).</summary>
    internal static event Action<string>? PlayedClip;

    /// <summary>
    /// Plays <paramref name="samples"/> (mono, 44.1 kHz: a game's own sound), named <paramref name="key"/> (the same
    /// name for the same samples). Returns at once; never throws.
    /// </summary>
    public static void PlayClip(float[] samples, string key, double volume = 1)
    {
        try
        {
            if (!Enabled || s_shutDown || !(volume > 0) || !(Volume > 0) || samples.Length == 0)
            {
                return;
            }

            PlayedClip?.Invoke(key);
            float gain = (float)(Math.Min(volume, 2) * Volume);
            ThreadPool.QueueUserWorkItem(_ =>
            {
                try
                {
                    Output()?.Play(samples, gain, 1, key);
                }
                catch (Exception e)
                {
                    Trace.WriteLine(e);
                }
            });
        }
        catch (Exception e)
        {
            Trace.WriteLine(e);
        }
    }

    /// <summary>How long <paramref name="sfx"/> lasts.</summary>
    public static TimeSpan Length(Sfx sfx) => TimeSpan.FromSeconds(Samples(sfx, 0).Length / (double)SoundSynth.Rate);

    /// <summary>Whether sounds are played at all (the player's setting).</summary>
    public static bool Enabled { get; set; } = true;

    /// <summary>The volume of every sound, 0..1 (the player's setting).</summary>
    public static double Volume
    {
        get => s_volume;
        set => s_volume = double.IsNaN(value) ? 0 : Math.Clamp(value, 0, 1);
    }

    /// <summary>
    /// Plays <paramref name="sfx"/> (several at once mix). Returns at once; never throws.
    /// </summary>
    /// <param name="volume">This play's volume on top of <see cref="Volume"/> (0..2).</param>
    /// <param name="pitch">Faster and higher above 1, slower and lower below (0.25..4).</param>
    public static void Play(Sfx sfx, double volume = 1, double pitch = 1)
    {
        try
        {
            if (!Enabled || s_shutDown || !(volume > 0) || !(Volume > 0) || double.IsNaN(pitch))
            {
                return;
            }

            Played?.Invoke(sfx);

            float gain = (float)(Math.Min(volume, 2) * Volume * Level(sfx));
            pitch = Math.Clamp(pitch, 0.25, 4);
            int seed = Variants(sfx) > 1 ? Random.Shared.Next(Variants(sfx)) : 0;
            ThreadPool.QueueUserWorkItem(_ => PlayNow(sfx, seed, gain, pitch));
        }
        catch (Exception e)
        {
            Trace.WriteLine(e);
        }
    }

    /// <summary>Makes every sound in the background, so the first play of each starts without delay.</summary>
    public static void Prepare()
    {
        ThreadPool.QueueUserWorkItem(_ =>
        {
            try
            {
                foreach (var sfx in Enum.GetValues<Sfx>())
                {
                    for (int seed = 0; seed < Variants(sfx); seed++)
                    {
                        Samples(sfx, seed);
                    }
                }
            }
            catch (Exception e)
            {
                Trace.WriteLine(e);
            }
        });
    }

    /// <summary>Stops every sound and closes the sound device (when the program ends).</summary>
    public static void Shutdown()
    {
        lock (s_lock)
        {
            s_shutDown = true;
            try
            {
                s_output?.Dispose();
            }
            catch (Exception e)
            {
                Trace.WriteLine(e);
            }

            s_output = null;
        }
    }

    /// <summary>
    /// The sound <paramref name="sfx"/> as mono 44.1 kHz samples (peak 0.8), made anew; the sounds that are played
    /// often have a few variants (<paramref name="seed"/>), so they do not sound the same every time.
    /// </summary>
    internal static float[] Render(Sfx sfx, int seed = 0) => SoundSynth.Render(sfx, seed);

    /// <summary>How many variants of <paramref name="sfx"/> there are (picked at random when played).</summary>
    internal static int Variants(Sfx sfx) => sfx switch
    {
        Sfx.Click or Sfx.Hiss => 3,
        Sfx.Chuff => 4,
        Sfx.Whoosh => 2,
        _ => 1,
    };

    /// <summary>
    /// How loud <paramref name="sfx"/> is played relative to the others (all are made with the same peak): the ones
    /// heard all the time are quieter.
    /// </summary>
    internal static double Level(Sfx sfx) => sfx switch
    {
        Sfx.Click => 0.45,
        Sfx.Hiss => 0.4,
        Sfx.Whoosh => 0.5,
        Sfx.Chuff => 0.75,
        Sfx.Ding => 0.7,
        _ => 0.85,
    };

    private static float[] Samples(Sfx sfx, int seed) => s_samples.GetOrAdd((sfx, seed), key => SoundSynth.Render(key.Sfx, key.Seed));

    private static void PlayNow(Sfx sfx, int seed, float gain, double pitch)
    {
        try
        {
            var samples = Samples(sfx, seed);
            if (Output() is { } output)
            {
                output.Play(samples, gain, pitch, $"{sfx}-{seed}");
            }
        }
        catch (Exception e)
        {
            Trace.WriteLine(e);
        }
    }

    private static ISoundOutput? Output()
    {
        lock (s_lock)
        {
            if (s_output == null && !s_shutDown)
            {
                s_output = OperatingSystem.IsWindows() ? new WaveOutPlayer() : new ProcessPlayer();
            }

            return s_output;
        }
    }
}

/// <summary>Where the sounds go: the sound device (Windows) or the system's player (elsewhere).</summary>
internal interface ISoundOutput : IDisposable
{
    /// <param name="samples">Mono 44.1 kHz.</param>
    /// <param name="gain">The volume to play it at.</param>
    /// <param name="pitch">The speed (and so the pitch) to play it at.</param>
    /// <param name="key">A name for these samples, the same for the same samples (for files made from them).</param>
    void Play(float[] samples, float gain, double pitch, string key);
}
