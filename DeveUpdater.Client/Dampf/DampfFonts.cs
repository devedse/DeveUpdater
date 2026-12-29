using Avalonia.Media;

namespace DeveUpdater.Client.Dampf;

/// <summary>Dampf's two typefaces (in Dampf/Fonts, under the SIL Open Font License): a slab serif like a locomotive's nameplate, and a plain one for everything else.</summary>
public static class DampfFonts
{
    /// <summary>Alfa Slab One: game names, the Dampf name, headings.</summary>
    public static FontFamily Slab { get; } = new("avares://DeveUpdater.Client/Dampf/Fonts#Alfa Slab One");

    /// <summary>Figtree: everything else.</summary>
    public static FontFamily Ui { get; } = new("avares://DeveUpdater.Client/Dampf/Fonts#Figtree");
}
