using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using DeveUpdater.Client.Dampf.Controls;
using DeveUpdater.Client.Dampf.Sound;

namespace DeveUpdater.Client.Dampf.Views;

/// <summary>
/// The selected game: big, in its own colours, with the brass button and (while it updates) the bars and gauges.
/// It arrives with a spring: the icon pops in, the name and the button slide up, its colours fade in, and the icon
/// lets off steam. When the game has been installed or updated: a golden shock wave and a bounce.
/// </summary>
public sealed partial class GameView : UserControl
{
    public GameView()
    {
        InitializeComponent();

        // Pressing the big button lets off steam on both sides of it.
        Primary.AddHandler(Button.ClickEvent, (_, _) =>
        {
            var size = Primary.Bounds.Size;
            SmokeLayer.Emit(Primary, new Point(4, size.Height * 0.7), PuffKind.Steam, 1.4, new Vector(-70, -30));
            SmokeLayer.Emit(Primary, new Point(size.Width - 4, size.Height * 0.7), PuffKind.Steam, 1.4, new Vector(70, -30));
        }, RoutingStrategies.Bubble, handledEventsToo: true);

        // Poking the icon makes it wobble and toot (we do not take ourselves too seriously).
        IconFrame.PointerPressed += (_, e) =>
        {
            if (e.GetCurrentPoint(IconFrame).Properties.IsLeftButtonPressed)
            {
                Juice.Wobble(IconFrame, 9, 0.7);
                Juice.Bounce(IconFrame, 14, 0.55);
                SoundBoard.Play(Sfx.Toot, 0.5, 1.1 + (Random.Shared.NextDouble() * 0.3));
                Puff(1.2);
            }
        };
    }

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        if (DataContext is GameViewModel)
        {
            Arrive();
        }
    }

    /// <summary>The entrance: pop, slide, fade, puff.</summary>
    public void Arrive()
    {
        Juice.Pop(IconFrame, from: 0.55, seconds: 0.55, tilt: -8);
        Juice.Rise(Title, 22, 0.42, delay: 0.06);
        Juice.Rise(FactsLine, 16, 0.42, delay: 0.12);
        Juice.Rise(Actions, 14, 0.42, delay: 0.17);
        Juice.Animate(HazeImage, "fade", 0.6, t => HazeImage.Opacity = 0.62 * Juice.CubicOut(t));
        Juice.Animate(IconFrame, "puff", 0.01, _ => { }, delay: 0.18, done: () => Puff(0.9));
    }

    /// <summary>The game arrived (installed or updated): a golden shock wave, a bounce, a lot of steam.</summary>
    public void Celebrate()
    {
        Juice.Ring(Ring, 0.45, 0.7);
        Juice.Bounce(IconFrame, 30, 0.75);
        Puff(3);
    }

    private void Puff(double strength)
    {
        var size = IconFrame.Bounds.Size;
        if (size.Width > 0)
        {
            SmokeLayer.Emit(IconFrame, new Point(10, size.Height - 10), PuffKind.Steam, strength, new Vector(-90, -40));
            SmokeLayer.Emit(IconFrame, new Point(size.Width - 10, size.Height - 10), PuffKind.Steam, strength, new Vector(90, -40));
        }
    }
}
