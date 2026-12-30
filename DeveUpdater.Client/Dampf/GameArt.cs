using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Media.Imaging;
using Avalonia.Platform;

namespace DeveUpdater.Client.Dampf;

/// <summary>
/// A game's pictures: its icon (from the server, kept next to Dampf's settings for when the server cannot be
/// reached) and its haze: the icon shrunk, blurred and made more colourful, drawn huge behind the game as its steam.
/// </summary>
public static class GameArt
{
    /// <summary>The icon of <paramref name="game"/>: from the server, else the copy from last time, else null.</summary>
    /// <param name="folder">Where the copies are kept.</param>
    /// <param name="ticket">Dampf's ticket: the server shows a game's icon only to Dampf.</param>
    public static async Task<Bitmap?> LoadIconAsync(Uri server, string game, string folder, HttpMessageHandler? handler, string? ticket, CancellationToken token)
    {
        string cached = Path.Combine(folder, game + ".img");
        try
        {
            using var http = handler == null ? new HttpClient() : new HttpClient(handler, disposeHandler: false);
            http.Timeout = TimeSpan.FromSeconds(20);
            if (ticket != null)
            {
                http.DefaultRequestHeaders.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", ticket);
            }

            byte[] bytes = await http.GetByteArrayAsync(new Uri(server, "icon/" + Uri.EscapeDataString(game)), token).ConfigureAwait(false);
            var bitmap = Decode(bytes);
            if (bitmap != null)
            {
                try
                {
                    Directory.CreateDirectory(folder);
                    await File.WriteAllBytesAsync(cached, bytes, token).ConfigureAwait(false);
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                {
                }

                return bitmap;
            }
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException or IOException)
        {
        }

        try
        {
            return File.Exists(cached) ? Decode(await File.ReadAllBytesAsync(cached, CancellationToken.None).ConfigureAwait(false)) : null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>
    /// The game's own sound (played after the toot when it is installed or updated), as mono 44.1 kHz samples: from the
    /// server, else the copy from last time; null when it has none.
    /// </summary>
    /// <param name="folder">Where the copies are kept.</param>
    /// <param name="ticket">Dampf's ticket: the server gives a game's sound only to Dampf.</param>
    public static async Task<float[]?> LoadSoundAsync(Uri server, string game, string folder, HttpMessageHandler? handler, string? ticket, CancellationToken token)
    {
        string cached = Path.Combine(folder, game + ".wav");
        try
        {
            using var http = handler == null ? new HttpClient() : new HttpClient(handler, disposeHandler: false);
            http.Timeout = TimeSpan.FromSeconds(30);
            if (ticket != null)
            {
                http.DefaultRequestHeaders.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", ticket);
            }

            using var response = await http.GetAsync(new Uri(server, $"api/apps/{Uri.EscapeDataString(game)}/sound"), token).ConfigureAwait(false);
            if (response.StatusCode == System.Net.HttpStatusCode.NotFound)
            {
                if (File.Exists(cached))
                {
                    File.Delete(cached); // it has none (any more)
                }

                return null;
            }

            response.EnsureSuccessStatusCode();
            byte[] bytes = await response.Content.ReadAsByteArrayAsync(token).ConfigureAwait(false);
            if (Core.WavFile.Decode(bytes, Sound.SoundSynth.Rate, out _) is { } samples)
            {
                Directory.CreateDirectory(folder);
                await File.WriteAllBytesAsync(cached, bytes, token).ConfigureAwait(false);
                return samples;
            }
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException or IOException or UnauthorizedAccessException)
        {
        }

        try
        {
            return File.Exists(cached) ? Core.WavFile.Decode(await File.ReadAllBytesAsync(cached, CancellationToken.None).ConfigureAwait(false), Sound.SoundSynth.Rate, out _) : null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static Bitmap? Decode(byte[] bytes)
    {
        try
        {
            using var stream = new MemoryStream(bytes);
            return new Bitmap(stream);
        }
        catch (Exception)
        {
            return null; // not a picture Avalonia can read: the game goes without
        }
    }

    /// <summary>
    /// The haze of <paramref name="icon"/>: 40 × 40 pixels, blurred and more saturated. Drawn stretched over a big area
    /// (smoothly), it is a soft cloud in the game's own colours.
    /// </summary>
    public static WriteableBitmap Haze(Bitmap icon)
    {
        const int size = 40;
        using var small = icon.CreateScaledBitmap(new PixelSize(size, size), BitmapInterpolationMode.HighQuality);
        var haze = new WriteableBitmap(new PixelSize(size, size), new Vector(96, 96), PixelFormat.Bgra8888, AlphaFormat.Premul);
        using var frame = haze.Lock();
        small.CopyPixels(frame);
        var pixels = new byte[frame.RowBytes * size];
        Marshal.Copy(frame.Address, pixels, 0, pixels.Length);
        for (int pass = 0; pass < 3; pass++)
        {
            Blur(pixels, size, frame.RowBytes, radius: 4);
        }

        Saturate(pixels, 1.45);
        Marshal.Copy(pixels, 0, frame.Address, pixels.Length);
        return haze;
    }

    /// <summary>A box blur across and then down (three of them look like a Gaussian blur), with the edges repeated.</summary>
    private static void Blur(byte[] pixels, int size, int stride, int radius)
    {
        var copy = (byte[])pixels.Clone();
        for (int pass = 0; pass < 2; pass++)
        {
            bool across = pass == 0;
            for (int line = 0; line < size; line++)
            {
                for (int i = 0; i < size; i++)
                {
                    for (int channel = 0; channel < 4; channel++)
                    {
                        int sum = 0;
                        for (int k = -radius; k <= radius; k++)
                        {
                            int j = Math.Clamp(i + k, 0, size - 1);
                            sum += across ? copy[(line * stride) + (j * 4) + channel] : copy[(j * stride) + (line * 4) + channel];
                        }

                        int at = across ? (line * stride) + (i * 4) + channel : (i * stride) + (line * 4) + channel;
                        pixels[at] = (byte)(sum / ((2 * radius) + 1));
                    }
                }
            }

            Array.Copy(pixels, copy, pixels.Length);
        }
    }

    private static void Saturate(byte[] pixels, double amount)
    {
        for (int i = 0; i + 3 < pixels.Length; i += 4)
        {
            double b = pixels[i], g = pixels[i + 1], r = pixels[i + 2], a = pixels[i + 3];
            double grey = (0.299 * r) + (0.587 * g) + (0.114 * b);
            pixels[i] = (byte)Math.Clamp(grey + ((b - grey) * amount), 0, a);
            pixels[i + 1] = (byte)Math.Clamp(grey + ((g - grey) * amount), 0, a);
            pixels[i + 2] = (byte)Math.Clamp(grey + ((r - grey) * amount), 0, a);
        }
    }
}
