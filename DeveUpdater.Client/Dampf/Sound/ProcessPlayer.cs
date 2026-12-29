using System.Diagnostics;
using System.Globalization;

namespace DeveUpdater.Client.Dampf.Sound;

/// <summary>
/// Plays sounds on Linux and macOS with the system's own player: the first of pw-play (PipeWire), paplay
/// (PulseAudio), aplay (ALSA) and afplay (macOS) that is on the PATH. Every sound is written once as a WAV file (per
/// volume and pitch, rounded) into a folder in the temp folder, and each play starts the player on it, so sounds
/// overlap. No player means silence.
/// </summary>
internal sealed class ProcessPlayer : ISoundOutput
{
    /// <summary>Changes when the sounds change, so files of an older Dampf are not played.</summary>
    private const int SoundVersion = 1;

    /// <summary>At most this many players at once (a burst of sounds must not start a hundred processes).</summary>
    private const int MaxPlaying = 8;

    private static readonly (string Name, string[] Arguments)[] Candidates = [("pw-play", []), ("paplay", []), ("aplay", ["-q"]), ("afplay", [])];

    private readonly (string Path, string[] Arguments)? _player = Find();
    private readonly string _folder = Path.Combine(Path.GetTempPath(), "dampf-sounds-" + SafeName(Environment.UserName));
    private readonly Lock _lock = new();
    private readonly List<Process> _playing = [];
    private bool _broken;

    public void Play(float[] samples, float gain, double pitch, string key)
    {
        if (_player is not { } player || _broken)
        {
            return;
        }

        try
        {
            int volumeStep = (int)Math.Round(Math.Clamp(gain, 0, 2) * 20), pitchStep = (int)Math.Round(pitch * 20);
            if (volumeStep == 0)
            {
                return;
            }

            string file = Path.Combine(_folder, string.Create(CultureInfo.InvariantCulture, $"{key}-v{volumeStep}-p{pitchStep}-{SoundVersion}.wav"));
            if (!File.Exists(file))
            {
                Directory.CreateDirectory(_folder);
                string temporary = file + "." + Guid.NewGuid().ToString("N") + ".tmp"; // two plays at once must not share it
                Wav.Write(temporary, Prepare(samples, volumeStep / 20f, pitchStep / 20.0));
                File.Move(temporary, file, overwrite: true);
            }

            lock (_lock)
            {
                _playing.RemoveAll(p =>
                {
                    if (!p.HasExited)
                    {
                        return false;
                    }

                    p.Dispose();
                    return true;
                });
                if (_playing.Count >= MaxPlaying)
                {
                    return;
                }

                var start = new ProcessStartInfo(player.Path) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardError = false };
                foreach (var argument in player.Arguments)
                {
                    start.ArgumentList.Add(argument);
                }

                start.ArgumentList.Add(file);
                if (Process.Start(start) is { } process)
                {
                    _playing.Add(process);
                }
            }
        }
        catch (System.ComponentModel.Win32Exception e)
        {
            Trace.WriteLine(e);
            _broken = true; // the player cannot be started at all
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            Trace.WriteLine(e);
        }
    }

    public void Dispose()
    {
        lock (_lock)
        {
            foreach (var process in _playing)
            {
                try
                {
                    if (!process.HasExited)
                    {
                        process.Kill();
                    }
                }
                catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception or NotSupportedException)
                {
                }

                process.Dispose();
            }

            _playing.Clear();
        }
    }

    /// <summary>The samples at <paramref name="gain"/>, sped up or slowed down by <paramref name="pitch"/> (linear interpolation).</summary>
    private static float[] Prepare(float[] samples, float gain, double pitch)
    {
        int length = Math.Max(1, (int)((samples.Length - 1) / pitch));
        var result = new float[length];
        for (int i = 0; i < length; i++)
        {
            double position = i * pitch;
            int index = (int)position;
            float fraction = (float)(position - index), next = index + 1 < samples.Length ? samples[index + 1] : 0;
            result[i] = Math.Clamp(gain * (samples[index] + (next - samples[index]) * fraction), -1f, 1f);
        }

        return result;
    }

    /// <summary>The first player on the PATH, or null.</summary>
    private static (string Path, string[] Arguments)? Find()
    {
        var folders = (Environment.GetEnvironmentVariable("PATH") ?? string.Empty).Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries);
        foreach (var (name, arguments) in Candidates)
        {
            foreach (var folder in folders)
            {
                try
                {
                    string path = Path.Combine(folder, name);
                    if (File.Exists(path))
                    {
                        return (path, arguments);
                    }
                }
                catch (ArgumentException)
                {
                    // A PATH entry with characters a path cannot have.
                }
            }
        }

        return null;
    }

    private static string SafeName(string name)
    {
        string safe = string.Concat(name.Where(char.IsAsciiLetterOrDigit));
        return safe.Length > 0 ? safe : "user";
    }
}
