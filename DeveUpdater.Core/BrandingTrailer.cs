using System.Buffers.Binary;
using System.Text.Json;

namespace DeveUpdater.Core;

/// <summary>
/// Dampf's <see cref="Branding"/> (the server's address and public key) at the very end of its program file. Dampf is
/// built once, together with the server's image, and each server adds its own details to it when it is downloaded,
/// instead of compiling Dampf itself. The end of the file: the branding as JSON (UTF-8), its length (4 bytes,
/// little-endian), and the marker "DAMPF:BRANDING:1". What starts a program never looks past the program itself, so
/// the bytes after it change nothing about how it runs.
/// </summary>
public static class BrandingTrailer
{
    /// <summary>The longest branding read back (a real one is a few hundred bytes).</summary>
    public const int MaxLength = 64 * 1024;

    private static readonly byte[] Marker = "DAMPF:BRANDING:1"u8.ToArray();

    /// <summary>The bytes to put after a program so that it has <paramref name="branding"/>.</summary>
    public static byte[] For(Branding branding)
    {
        byte[] json = JsonSerializer.SerializeToUtf8Bytes(branding, DeveUpdaterJson.Default.Branding);
        var trailer = new byte[json.Length + 4 + Marker.Length];
        json.CopyTo(trailer, 0);
        BinaryPrimitives.WriteInt32LittleEndian(trailer.AsSpan(json.Length), json.Length);
        Marker.CopyTo(trailer, json.Length + 4);
        return trailer;
    }

    /// <summary>The branding at the end of the file at <paramref name="path"/>; null when there is none (or it cannot be read).</summary>
    public static Branding? Read(string? path)
    {
        if (path == null)
        {
            return null;
        }

        try
        {
            using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            int tail = 4 + Marker.Length;
            if (file.Length < tail)
            {
                return null;
            }

            var end = new byte[tail];
            file.Seek(-tail, SeekOrigin.End);
            file.ReadExactly(end);
            if (!end.AsSpan(4).SequenceEqual(Marker))
            {
                return null;
            }

            int length = BinaryPrimitives.ReadInt32LittleEndian(end);
            if (length is <= 0 or > MaxLength || length > file.Length - tail)
            {
                return null;
            }

            var json = new byte[length];
            file.Seek(-tail - length, SeekOrigin.End);
            file.ReadExactly(json);
            return JsonSerializer.Deserialize(json, DeveUpdaterJson.Default.Branding);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException or NotSupportedException)
        {
            return null;
        }
    }
}
