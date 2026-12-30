using System.Globalization;
using Avalonia.Data.Converters;

namespace DeveUpdater.Client.Dampf;

/// <summary>Converters for styling a game's line by its <see cref="GameMood"/>: true when the mood is the one asked about.</summary>
public sealed class MoodIs(GameMood mood) : IValueConverter
{
    public static MoodIs Ready { get; } = new(GameMood.Ready);

    public static MoodIs News { get; } = new(GameMood.News);

    public static MoodIs Busy { get; } = new(GameMood.Busy);

    public static MoodIs Trouble { get; } = new(GameMood.Trouble);

    public static MoodIs Fresh { get; } = new(GameMood.Fresh);

    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) => value is GameMood m && m == mood;

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) => throw new NotSupportedException();
}
