using System.Buffers.Binary;

namespace DeveUpdater.Core;

/// <summary>
/// Reads .wav files (a game's own sound, which Dampf plays after its toot): PCM of 8, 16, 24 or 32 bits, or 32-bit
/// float, any number of channels and any sample rate; made into mono at the rate asked for.
/// </summary>
public static class WavFile
{
    /// <summary>The longest sound a game may have.</summary>
    public static readonly TimeSpan MaxLength = TimeSpan.FromSeconds(15);

    /// <summary>The largest .wav file a game may have.</summary>
    public const int MaxBytes = 8 << 20;

    /// <summary>
    /// The sound in <paramref name="data"/> as mono samples (-1 to 1) at <paramref name="rate"/> samples per second;
    /// null with the reason when it is not a .wav file this can play, or longer than <see cref="MaxLength"/>.
    /// </summary>
    public static float[]? Decode(byte[] data, int rate, out string? problem)
    {
        problem = null;
        if (data.Length > MaxBytes)
        {
            problem = $"The sound is larger than {MaxBytes >> 20} MB.";
            return null;
        }

        if (data.Length < 12 || !data.AsSpan(0, 4).SequenceEqual("RIFF"u8) || !data.AsSpan(8, 4).SequenceEqual("WAVE"u8))
        {
            problem = "That is not a .wav file (save or export the sound as WAV).";
            return null;
        }

        int format = 0, channels = 0, sampleRate = 0, bits = 0;
        ReadOnlySpan<byte> pcm = default;
        for (int at = 12; at + 8 <= data.Length;)
        {
            var id = data.AsSpan(at, 4);
            int size = BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(at + 4));
            if (size < 0 || at + 8 + (long)size > data.Length)
            {
                size = data.Length - at - 8; // a data chunk whose size was never filled in: up to the end
            }

            var body = data.AsSpan(at + 8, size);
            if (id.SequenceEqual("fmt "u8) && size >= 16)
            {
                format = BinaryPrimitives.ReadUInt16LittleEndian(body);
                channels = BinaryPrimitives.ReadUInt16LittleEndian(body[2..]);
                sampleRate = BinaryPrimitives.ReadInt32LittleEndian(body[4..]);
                bits = BinaryPrimitives.ReadUInt16LittleEndian(body[14..]);
                if (format == 0xFFFE && size >= 26)
                {
                    format = BinaryPrimitives.ReadUInt16LittleEndian(body[24..]); // WAVE_FORMAT_EXTENSIBLE: the real one
                }
            }
            else if (id.SequenceEqual("data"u8))
            {
                pcm = body;
            }

            at += 8 + size + (size & 1);
        }

        bool supported = (format == 1 && bits is 8 or 16 or 24 or 32) || (format == 3 && bits == 32);
        if (!supported || channels is < 1 or > 8 || sampleRate is < 4000 or > 384_000 || pcm.IsEmpty)
        {
            problem = format == 0 || pcm.IsEmpty
                ? "The .wav file has no sound in it."
                : "This kind of .wav file is not supported: save it as PCM (16-bit is fine).";
            return null;
        }

        int frameBytes = channels * (bits / 8);
        int frames = pcm.Length / frameBytes;
        if (frames > MaxLength.TotalSeconds * sampleRate)
        {
            problem = $"The sound is {frames / (double)sampleRate:0.0} s long; it may be {MaxLength.TotalSeconds:0} s at most.";
            return null;
        }

        var mono = new float[frames];
        for (int i = 0; i < frames; i++)
        {
            float sum = 0;
            for (int c = 0; c < channels; c++)
            {
                var s = pcm.Slice((i * frameBytes) + (c * (bits / 8)), bits / 8);
                sum += (format, bits) switch
                {
                    (3, _) => BinaryPrimitives.ReadSingleLittleEndian(s),
                    (_, 8) => (s[0] - 128) / 128f,
                    (_, 16) => BinaryPrimitives.ReadInt16LittleEndian(s) / 32768f,
                    (_, 24) => ((s[2] << 24) | (s[1] << 16) | (s[0] << 8)) / 2147483648f,
                    _ => BinaryPrimitives.ReadInt32LittleEndian(s) / 2147483648f,
                };
            }

            mono[i] = Math.Clamp(sum / channels, -1f, 1f);
        }

        return sampleRate == rate ? mono : Resample(mono, sampleRate, rate);
    }

    /// <summary><paramref name="samples"/> at another rate (linear, which is fine for a short jingle).</summary>
    private static float[] Resample(float[] samples, int from, int to)
    {
        var result = new float[(int)((long)samples.Length * to / from)];
        double step = (double)from / to;
        for (int i = 0; i < result.Length; i++)
        {
            double at = i * step;
            int k = (int)at;
            float a = samples[Math.Min(k, samples.Length - 1)], b = samples[Math.Min(k + 1, samples.Length - 1)];
            result[i] = (float)(a + ((b - a) * (at - k)));
        }

        return result;
    }
}
