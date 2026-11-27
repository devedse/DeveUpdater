using System.Globalization;

namespace DeveUpdater.Core;

/// <summary>Sizes and durations in plain words: "412 MB", "1.3 GB", "about 2 min".</summary>
public static class Format
{
    /// <summary>Bytes in KB/MB/GB (powers of 1000, as Windows Explorer shows sizes in words people know).</summary>
    public static string Bytes(long bytes) => bytes switch
    {
        < 1000 => $"{bytes} bytes",
        < 1_000_000 => string.Create(CultureInfo.InvariantCulture, $"{bytes / 1e3:0.#} KB"),
        < 1_000_000_000 => string.Create(CultureInfo.InvariantCulture, $"{bytes / 1e6:0.#} MB"),
        _ => string.Create(CultureInfo.InvariantCulture, $"{bytes / 1e9:0.##} GB"),
    };

    /// <summary>"45 s", "3 min", "1 h 20 min".</summary>
    public static string Duration(TimeSpan time) => time.TotalSeconds switch
    {
        < 1 => "less than a second",
        < 90 => $"{Math.Ceiling(time.TotalSeconds):0} s",
        < 5400 => $"{Math.Round(time.TotalMinutes):0} min",
        _ => $"{(int)time.TotalHours} h {time.Minutes} min",
    };
}
