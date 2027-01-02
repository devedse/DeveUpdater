using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.TextFormatting;

namespace DeveUpdater.Client.Dampf.Controls;

/// <summary>
/// A text that always fits, such as a game's name on its page: as big as there is room for. A short name is
/// <see cref="Largest"/>; a longer one gets a little smaller to stay on one line, and one that would get too small for that
/// goes on on the next line, between two words, in at most <see cref="Room"/> high. Nothing is ever cut off: a name too
/// long for all of that takes more lines.
/// </summary>
public sealed class FittingText : TextBlock
{
    /// <summary>The size of a text with room to spare.</summary>
    public static readonly StyledProperty<double> LargestProperty = AvaloniaProperty.Register<FittingText, double>(nameof(Largest), 64);

    /// <summary>The smallest size on one line; a longer text takes more lines.</summary>
    public static readonly StyledProperty<double> SmallestOnOneLineProperty = AvaloniaProperty.Register<FittingText, double>(nameof(SmallestOnOneLine), 48);

    /// <summary>The smallest size at all.</summary>
    public static readonly StyledProperty<double> SmallestProperty = AvaloniaProperty.Register<FittingText, double>(nameof(Smallest), 26);

    /// <summary>How high it gets, as long as it can be made smaller.</summary>
    public static readonly StyledProperty<double> RoomProperty = AvaloniaProperty.Register<FittingText, double>(nameof(Room), 136);

    static FittingText() => AffectsMeasure<FittingText>(LargestProperty, SmallestOnOneLineProperty, SmallestProperty, RoomProperty);

    public FittingText() => TextWrapping = TextWrapping.Wrap;

    public double Largest
    {
        get => GetValue(LargestProperty);
        set => SetValue(LargestProperty, value);
    }

    public double SmallestOnOneLine
    {
        get => GetValue(SmallestOnOneLineProperty);
        set => SetValue(SmallestOnOneLineProperty, value);
    }

    public double Smallest
    {
        get => GetValue(SmallestProperty);
        set => SetValue(SmallestProperty, value);
    }

    public double Room
    {
        get => GetValue(RoomProperty);
        set => SetValue(RoomProperty, value);
    }

    /// <summary>Styled as any other text.</summary>
    protected override Type StyleKeyOverride => typeof(TextBlock);

    protected override Size MeasureOverride(Size availableSize)
    {
        FontSize = Fitting(availableSize.Width);
        return base.MeasureOverride(availableSize);
    }

    private double Fitting(double width)
    {
        if (string.IsNullOrEmpty(Text) || double.IsInfinity(width))
        {
            return Largest;
        }

        for (double size = Largest; size >= SmallestOnOneLine; size--)
        {
            if (Fits(size, width, oneLine: true))
            {
                return size;
            }
        }

        for (double size = Largest; size > Smallest; size--)
        {
            if (Fits(size, width, oneLine: false))
            {
                return size;
            }
        }

        return Smallest;
    }

    private bool Fits(double size, double width, bool oneLine)
    {
        // (a word that is too wide sticks out here, instead of being broken: then it is too big)
        using var layout = new TextLayout(Text, new Typeface(FontFamily, FontStyle, FontWeight, FontStretch), size, null,
            textWrapping: oneLine ? TextWrapping.NoWrap : TextWrapping.WrapWithOverflow, maxWidth: oneLine ? double.PositiveInfinity : width);
        return layout.Width <= width && (oneLine || layout.Height <= Room);
    }
}
