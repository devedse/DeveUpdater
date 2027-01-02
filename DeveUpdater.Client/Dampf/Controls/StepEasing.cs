using Avalonia.Animation.Easings;

namespace DeveUpdater.Client.Dampf.Controls;

/// <summary>
/// Goes from start to end in a number of small steps instead of a little at every refresh of the screen, for things that
/// pulse slowly for as long as they are shown (the hidden-mode badge, a game's light). The window is drawn again only
/// when something changed: with steps too small to see, a dozen or two times a second instead of up to 240.
/// </summary>
public sealed class StepEasing : Easing
{
    /// <summary>How many steps from one key frame to the next.</summary>
    public int Steps { get; set; } = 12;

    public override double Ease(double progress) => Math.Round(progress * Steps) / Steps;
}
