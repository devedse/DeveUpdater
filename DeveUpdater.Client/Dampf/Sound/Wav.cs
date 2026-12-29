using System.Buffers.Binary;

namespace DeveUpdater.Client.Dampf.Sound;

/// <summary>Mono 16-bit WAV files, for the players on Linux and macOS (and for listening to the sounds in tests).</summary>
internal static class Wav
{
    public static byte[] Encode(ReadOnlySpan<float> samples, int rate = SoundSynth.Rate)
    {
        int dataLength = samples.Length * 2;
        var file = new byte[44 + dataLength];
        var span = file.AsSpan();
        "RIFF"u8.CopyTo(span);
        BinaryPrimitives.WriteInt32LittleEndian(span[4..], 36 + dataLength);
        "WAVEfmt "u8.CopyTo(span[8..]);
        BinaryPrimitives.WriteInt32LittleEndian(span[16..], 16); // size of the format chunk
        BinaryPrimitives.WriteInt16LittleEndian(span[20..], 1); // PCM
        BinaryPrimitives.WriteInt16LittleEndian(span[22..], 1); // mono
        BinaryPrimitives.WriteInt32LittleEndian(span[24..], rate);
        BinaryPrimitives.WriteInt32LittleEndian(span[28..], rate * 2); // bytes per second
        BinaryPrimitives.WriteInt16LittleEndian(span[32..], 2); // bytes per sample
        BinaryPrimitives.WriteInt16LittleEndian(span[34..], 16); // bits per sample
        "data"u8.CopyTo(span[36..]);
        BinaryPrimitives.WriteInt32LittleEndian(span[40..], dataLength);
        for (int i = 0; i < samples.Length; i++)
        {
            BinaryPrimitives.WriteInt16LittleEndian(span[(44 + 2 * i)..], ToPcm(samples[i]));
        }

        return file;
    }

    public static void Write(string path, ReadOnlySpan<float> samples) => File.WriteAllBytes(path, Encode(samples));

    public static short ToPcm(float sample) => (short)Math.Round(Math.Clamp(sample, -1f, 1f) * short.MaxValue);
}
