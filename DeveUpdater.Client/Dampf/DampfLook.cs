using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.Immutable;

namespace DeveUpdater.Client.Dampf;

/// <summary>
/// Dampf's two looks: the normal one (a night-blue cab, brass and copper, a red locomotive) and the one for hidden mode,
/// when the hidden games are shown (K, F and C together): aubergine and amethyst, silver instead of brass and copper,
/// and a violet locomotive. The colours of the views are resources (<see cref="Apply"/> swaps them); what is drawn in
/// code (pipes, gauges, the locomotive, the smoke) asks <see cref="IsSecret"/>, which every control inside the view
/// inherits.
/// </summary>
public static class DampfLook
{
    /// <summary>Whether the control is in hidden mode's look: set on the view, inherited by everything in it.</summary>
    public static readonly AttachedProperty<bool> SecretProperty =
        AvaloniaProperty.RegisterAttached<StyledElement, bool>("Secret", typeof(DampfLook), inherits: true);

    public static bool IsSecret(AvaloniaObject element) => element.GetValue(SecretProperty);

    public static void SetSecret(AvaloniaObject element, bool value) => element.SetValue(SecretProperty, value);

    /// <summary>Puts <paramref name="view"/> (and everything in it) in hidden mode's look, or back in the normal one.</summary>
    public static void Apply(StyledElement view, bool secret)
    {
        foreach (var (key, normal, hidden) in Swatches)
        {
            if ((secret ? hidden : normal) is { } brush)
            {
                view.Resources[key] = brush;
            }
            else
            {
                view.Resources.Remove(key); // the theme's own
            }
        }

        SetSecret(view, secret);
    }

    /// <summary>The accent of a look: brass, or amethyst in hidden mode (for the steam and sparks of the switch).</summary>
    public static Color Accent(bool secret) => secret ? Color.Parse("#c6a8ff") : Color.Parse("#f0b85a");

    private static ImmutableSolidColorBrush Solid(string color) => new(Color.Parse(color));

    private static ImmutableLinearGradientBrush Down(params (string Color, double Offset)[] stops)
        => new(stops.Select(s => new ImmutableGradientStop(s.Offset, Color.Parse(s.Color))).ToArray(),
            startPoint: new RelativePoint(0, 0, RelativeUnit.Relative), endPoint: new RelativePoint(0, 1, RelativeUnit.Relative));

    /// <summary>Every colour of the views, normal and hidden (normal null: the theme's own colour).</summary>
    private static readonly (string Key, IBrush? Normal, IBrush Hidden)[] Swatches =
    [
        ("DampfNight", Solid("#14181f"), Solid("#170f24")),
        ("DampfPanel", Solid("#181e27"), Solid("#1c1330")),
        ("DampfRaised", Solid("#222a35"), Solid("#271b3e")),
        ("DampfLine", Solid("#2f3a48"), Solid("#3b2c58")),
        ("DampfHeader", Solid("#0f1318"), Solid("#110a1c")),
        ("DampfSteam", Solid("#eef2f6"), Solid("#f5f0ff")),
        ("DampfFog", Solid("#9aa6b4"), Solid("#b4a7cf")),
        ("DampfDim", Solid("#66748a"), Solid("#7c6e9c")),
        ("DampfBrass", Solid("#d9a84e"), Solid("#c6a8ff")),
        ("DampfBrassLight", Solid("#f6d58b"), Solid("#e6dcff")),
        ("DampfMint", Solid("#7ed7a5"), Solid("#86e8c4")),
        ("DampfRed", Solid("#e0503f"), Solid("#e0503f")),
        ("DampfBrassFace", Down(("#f6d58b", 0), ("#d9a84e", 0.55), ("#a8772c", 1)), Down(("#fbfaff", 0), ("#d6d0ea", 0.55), ("#9b92bb", 1))),
        ("DampfBrassHover", Down(("#ffe3a3", 0), ("#e9ba5e", 0.55), ("#b8863a", 1)), Down(("#ffffff", 0), ("#e6e1f5", 0.55), ("#aca3cb", 1))),
        ("DampfBrassPressed", Down(("#a8772c", 0), ("#d9a84e", 1)), Down(("#9b92bb", 0), ("#d6d0ea", 1))),
        ("DampfBrassInk", Solid("#2a1a05"), Solid("#22143a")),
        ("DampfBrassEdge", Solid("#7a5418"), Solid("#6a5f92")),
        ("DampfDisabledFace", Solid("#4a4436"), Solid("#3b3452")),
        ("DampfDisabledInk", Solid("#8c826c"), Solid("#8a82a6")),
        ("DampfIron", Solid("#26303d"), Solid("#2c2044")),
        ("DampfIronEdge", Solid("#3a4757"), Solid("#46356b")),
        ("DampfIronHover", Solid("#303c4c"), Solid("#372950")),
        ("DampfIronHoverEdge", Solid("#4a5869"), Solid("#58447f")),
        ("DampfQuietHover", Solid("#222a35"), Solid("#2a1f3f")),
        ("DampfNavHover", Solid("#1b222c"), Solid("#211735")),
        ("DampfSelected", Solid("#26303d"), Solid("#30224b")),
        ("DampfSelectedHover", Solid("#2b3645"), Solid("#382a58")),
        ("DampfRowHover", Solid("#1f2731"), Solid("#241a38")),
        ("DampfWell", Solid("#0f141b"), Solid("#120b1f")),
        ("DampfPlate", Solid("#1d242e"), Solid("#211735")),
        ("DampfPlateEdge", Solid("#36414f"), Solid("#433262")),
        ("DampfHazeFade", Down(("#0014181f", 0), ("#5514181f", 0.22), ("#ff14181f", 0.5)), Down(("#00170f24", 0), ("#55170f24", 0.22), ("#ff170f24", 0.5))),
        ("ToggleSwitchFillOn", Solid("#d9a84e"), Solid("#c6a8ff")),
        ("ToggleSwitchFillOnPointerOver", Solid("#e9ba5e"), Solid("#d6c0ff")),
        ("ToggleSwitchFillOnPressed", Solid("#b8863a"), Solid("#a98be8")),
        ("ToggleSwitchStrokeOn", Solid("#d9a84e"), Solid("#c6a8ff")),
        ("ToggleSwitchStrokeOnPointerOver", Solid("#e9ba5e"), Solid("#d6c0ff")),
        ("ToggleSwitchStrokeOnPressed", Solid("#b8863a"), Solid("#a98be8")),
        ("ToggleSwitchKnobFillOn", Solid("#2a1a05"), Solid("#22143a")),
        ("ToggleSwitchKnobFillOnPointerOver", Solid("#2a1a05"), Solid("#22143a")),
        ("ToggleSwitchKnobFillOnPressed", Solid("#2a1a05"), Solid("#22143a")),
        ("SliderTrackValueFill", Solid("#d9a84e"), Solid("#c6a8ff")),
        ("SliderTrackValueFillPointerOver", Solid("#e9ba5e"), Solid("#d6c0ff")),
        ("SliderTrackValueFillPressed", Solid("#b8863a"), Solid("#a98be8")),
        ("SliderThumbBackground", Solid("#d9a84e"), Solid("#c6a8ff")),
        ("SliderThumbBackgroundPointerOver", Solid("#e9ba5e"), Solid("#d6c0ff")),
        ("SliderThumbBackgroundPressed", Solid("#b8863a"), Solid("#a98be8")),
        ("DampfSelectionBar", Solid("#0aa5b6"), Solid("#c6a8ff")),
        ("TextControlBorderBrushFocused", null, Solid("#b48cff")),
    ];

    /// <summary>The keys <see cref="Apply"/> sets (for the checks: each is used by the views or the theme).</summary>
    public static IEnumerable<string> Keys => Swatches.Select(s => s.Key);
}
