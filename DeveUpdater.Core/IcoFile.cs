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

    /// <summary>
    /// <paramref name="data"/> as an .ico file: an .ico as it is (when its images are where its header says), a .png
    /// wrapped into one (an .ico may hold PNG images); null for anything else.
    /// </summary>
    public static byte[]? From(byte[] data)
    {
        if (data.Length > 22 && BinaryPrimitives.ReadUInt16LittleEndian(data) == 0 && BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(2)) == 1)
        {
            int count = BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(4));
            if (count == 0 || 6 + (16 * count) > data.Length)
            {
                return null;
            }

            for (int i = 0; i < count; i++)
            {
                var e = data.AsSpan(6 + (16 * i), 16);
                int length = BinaryPrimitives.ReadInt32LittleEndian(e[8..]), offset = BinaryPrimitives.ReadInt32LittleEndian(e[12..]);
                if (length <= 0 || offset < 6 + (16 * count) || offset + (long)length > data.Length)
                {
                    return null;
                }
            }

            return data;
        }

        // A PNG: its size is in its IHDR chunk (right after the signature).
        if (data.Length > 33 && data.AsSpan(0, 8).SequenceEqual(PngSignature) && data.AsSpan(12, 4).SequenceEqual("IHDR"u8))
        {
            int width = BinaryPrimitives.ReadInt32BigEndian(data.AsSpan(16)), height = BinaryPrimitives.ReadInt32BigEndian(data.AsSpan(20));
            if (width is <= 0 or > 1024 || height is <= 0 or > 1024)
            {
                return null;
            }

            var ico = new byte[22 + data.Length];
            BinaryPrimitives.WriteUInt16LittleEndian(ico.AsSpan(2), 1); // an icon
            BinaryPrimitives.WriteUInt16LittleEndian(ico.AsSpan(4), 1); // one image
            ico[6] = (byte)(width >= 256 ? 0 : width); // 0 means 256 (or more)
            ico[7] = (byte)(height >= 256 ? 0 : height);
            BinaryPrimitives.WriteUInt16LittleEndian(ico.AsSpan(10), 1); // planes
            BinaryPrimitives.WriteUInt16LittleEndian(ico.AsSpan(12), 32); // bits per pixel
            BinaryPrimitives.WriteInt32LittleEndian(ico.AsSpan(14), data.Length);
            BinaryPrimitives.WriteInt32LittleEndian(ico.AsSpan(18), 22);
            data.CopyTo(ico, 22);
            return ico;
        }

        return null;
    }
}
