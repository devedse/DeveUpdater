using System.Globalization;
using Avalonia.Data.Converters;

namespace DeveUpdater.Client.Dampf;

/// <summary>
/// Shows a text with a folder in it so that it goes on on the next line after a "\" or "/", not right after "C:" or in the
/// middle of a name; and a server's address after a ".".
/// </summary>
public sealed class FolderText(Func<string?, string?> shown) : IValueConverter
{
    /// <summary>The line may end here (takes no room).</summary>
    private const string Break = "\u200b";

    /// <summary>The line may not end here (takes no room).</summary>
    private const string Join = "\u2060";

    public static FolderText Folder { get; } = new(Of);

    public static FolderText Address { get; } = new(address => address?.Replace(".", "." + Break));

    public static string? Of(string? text) => text?.Replace(":\\", ":" + Join + "\\").Replace("\\", "\\" + Break).Replace("/", "/" + Break);

    public object? Convert(object? value, Type targetType, object? parameter, CultureInfo culture) => shown(value as string);

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) => throw new NotSupportedException();
}
