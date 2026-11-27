using System.Buffers.Binary;

namespace DeveUpdater.Core;

/// <summary>Reads .ico files: a 6-byte header, a 16-byte entry per image (size, bytes, offset), then the images.</summary>
public static class IcoFile
{
    private static ReadOnlySpan<byte> PngSignature => [0x89, (byte)'P', (byte)'N', (byte)'G', 0x0D, 0x0A, 0x1A, 0x0A];

    /// <summary>
    /// The largest image of an .ico file when it is stored as PNG (as modern icons' 256x256 image is), or null. Image
    /// libraries tend to pick a small image out of an .ico, which looks blurry when shown large.
    /// </summary>
    public static byte[]? LargestPng(byte[] ico)
    {
        if (ico.Length < 6 || BinaryPrimitives.ReadUInt16LittleEndian(ico.AsSpan(2)) != 1)
        {
            return null;
        }

        int count = BinaryPrimitives.ReadUInt16LittleEndian(ico.AsSpan(4));
        (int Size, int Offset, int Length) best = (-1, 0, 0);
        for (int i = 0; i < count && 6 + (16 * i) + 16 <= ico.Length; i++)
        {
            var e = ico.AsSpan(6 + (16 * i), 16);
            int size = e[0] == 0 ? 256 : e[0];
            int length = BinaryPrimitives.ReadInt32LittleEndian(e[8..]), offset = BinaryPrimitives.ReadInt32LittleEndian(e[12..]);
            if (offset >= 0 && length > 8 && offset + (long)length <= ico.Length && ico.AsSpan(offset, 8).SequenceEqual(PngSignature) && size > best.Size)
            {
                best = (size, offset, length);
            }
        }

        return best.Size < 0 ? null : ico.AsSpan(best.Offset, best.Length).ToArray();
    }
}
