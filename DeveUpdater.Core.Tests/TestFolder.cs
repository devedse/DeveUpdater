namespace DeveUpdater.Tests;

/// <summary>A scratch folder that is deleted afterwards, with helpers to write files into it.</summary>
internal sealed class TestFolder : IDisposable
{
    public TestFolder()
    {
        Path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "deveupdater-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path);
    }

    public string Path { get; }

    public string this[string relative] => System.IO.Path.Combine([Path, .. relative.Split('/')]);

    public string Sub(string relative)
    {
        string dir = this[relative];
        Directory.CreateDirectory(dir);
        return dir;
    }

    public string Write(string relative, byte[] data)
    {
        string full = this[relative];
        Directory.CreateDirectory(System.IO.Path.GetDirectoryName(full)!);
        File.WriteAllBytes(full, data);
        return full;
    }

    public string Write(string relative, string text) => Write(relative, System.Text.Encoding.UTF8.GetBytes(text));

    public static byte[] Random(int length, int seed)
    {
        var data = new byte[length];
        new Random(seed).NextBytes(data);
        return data;
    }

    public void Dispose()
    {
        try
        {
            if (!OperatingSystem.IsWindows())
            {
                foreach (var d in Directory.EnumerateDirectories(Path, "*", SearchOption.AllDirectories).Prepend(Path))
                {
                    File.SetUnixFileMode(d, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
                }
            }

            Directory.Delete(Path, recursive: true);
        }
        catch (IOException)
        {
        }
    }
}

/// <summary>.wav files for tests (a game's own sound): a tone, in the format asked for.</summary>
internal static class TestWav
{
    /// <param name="bits">8, 16, 24 or 32 (PCM), or 32 with <paramref name="floats"/>.</param>
    public static byte[] Make(double seconds = 0.5, int rate = 22050, int channels = 1, int bits = 16, bool floats = false, bool extensible = false)
    {
        int frames = (int)(seconds * rate), bytes = bits / 8;
        using var memory = new MemoryStream();
        using var w = new BinaryWriter(memory);
        int fmtSize = extensible ? 40 : 16;
        w.Write("RIFF"u8);
        w.Write(4 + 8 + fmtSize + 8 + (frames * channels * bytes));
        w.Write("WAVE"u8);
        w.Write("fmt "u8);
        w.Write(fmtSize);
        w.Write((short)(extensible ? 0xFFFE : floats ? 3 : 1));
        w.Write((short)channels);
        w.Write(rate);
        w.Write(rate * channels * bytes);
        w.Write((short)(channels * bytes));
        w.Write((short)bits);
        if (extensible)
        {
            w.Write((short)22);
            w.Write((short)bits);
            w.Write(0);
            w.Write((short)(floats ? 3 : 1)); // the sub-format GUID starts with the format
            w.Write(new byte[14]);
        }

        w.Write("data"u8);
        w.Write(frames * channels * bytes);
        for (int i = 0; i < frames; i++)
        {
            double v = 0.5 * Math.Sin(2 * Math.PI * 440 * i / rate);
            for (int c = 0; c < channels; c++)
            {
                switch (floats, bits)
                {
                    case (true, _):
                        w.Write((float)v);
                        break;
                    case (_, 8):
                        w.Write((byte)(128 + (v * 127)));
                        break;
                    case (_, 16):
                        w.Write((short)(v * 32767));
                        break;
                    case (_, 24):
                        int s24 = (int)(v * 8388607);
                        w.Write((byte)s24);
                        w.Write((byte)(s24 >> 8));
                        w.Write((byte)(s24 >> 16));
                        break;
                    default:
                        w.Write((int)(v * int.MaxValue));
                        break;
                }
            }
        }

        w.Flush();
        return memory.ToArray();
    }
}
