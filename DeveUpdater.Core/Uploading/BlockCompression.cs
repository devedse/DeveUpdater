using System.IO.Compression;
using DeveUpdater.Core.Index;

namespace DeveUpdater.Core.Uploading;

/// <summary>
/// Compression where it pays: Brotli (built into .NET) for files that shrink noticeably, nothing for the rest.
/// </summary>
/// <remarks>
/// <para>Measured on an Unreal build: the IoStore container (.ucas, 94% of the build, already compressed by Unreal)
/// shrinks by 7%, the game's .exe and the DLLs by 63–69%. Compressing everything would mostly burn processor time, so
/// each file is judged by compressing a few sample blocks: when they shrink by at least 15% the file is sent
/// compressed. The exe is what changes completely with every code change, so that is where it saves the most.</para>
/// </remarks>
public static class BlockCompression
{
    /// <summary>The name of the encoding in headers.</summary>
    public const string Brotli = "br";

    /// <summary>A file is sent compressed when its samples shrink to at most this fraction.</summary>
    public const double WorthIt = 0.85;

    private const int Samples = 8;

    public static byte[] Compress(ReadOnlySpan<byte> data, CompressionLevel level)
    {
        using var memory = new MemoryStream(data.Length / 2 + 64);
        using (var brotli = new BrotliStream(memory, level, leaveOpen: true))
        {
            brotli.Write(data);
        }

        return memory.ToArray();
    }

    public static Stream Decompress(Stream compressed) => new BrotliStream(compressed, CompressionMode.Decompress);

    /// <summary>Whether <paramref name="path"/> is worth sending compressed (samples a few blocks spread over the file).</summary>
    public static bool IsWorthCompressing(string path, int blockSize, CompressionLevel level)
    {
        try
        {
            using var handle = File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            long size = RandomAccess.GetLength(handle);
            if (size < 4096)
            {
                return false;
            }

            long blocks = (size + blockSize - 1) / blockSize, raw = 0, packed = 0;
            var buffer = new byte[blockSize];
            for (long i = 0; i < Math.Min(Samples, blocks); i++)
            {
                long block = blocks <= Samples ? i : i * (blocks - 1) / (Samples - 1);
                int n = RandomAccess.Read(handle, buffer, block * blockSize);
                raw += n;
                packed += Compress(buffer.AsSpan(0, n), level).Length;
            }

            return raw > 0 && packed <= raw * WorthIt;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>Remembers per file whether it is worth compressing (judged once).</summary>
    public sealed class Judge(int blockSize, CompressionLevel level)
    {
        private readonly System.Collections.Concurrent.ConcurrentDictionary<string, bool> _worth = new(StringComparer.Ordinal);

        public bool IsWorthIt(string path) => _worth.GetOrAdd(path, p => IsWorthCompressing(p, blockSize, level));
    }

    /// <summary>The bytes of blocks [first, first+count) of a file of <paramref name="file"/> (from <paramref name="root"/>).</summary>
    public static byte[] ReadBlocks(string root, IndexedFile file, int blockSize, int first, int count)
    {
        long from = (long)first * blockSize;
        int length = (int)(Math.Min(file.Size, (long)(first + count) * blockSize) - from);
        var data = new byte[length];
        using var handle = File.OpenHandle(BuildPaths.Combine(root, file.Path), FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        int total = 0;
        while (total < length)
        {
            int n = RandomAccess.Read(handle, data.AsSpan(total), from + total);
            if (n <= 0)
            {
                throw new IOException($"{file.Path} is shorter than it was when it was hashed.");
            }

            total += n;
        }

        return data;
    }
}
