using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using DeveUpdater.Client.Dampf.Sound;

namespace DeveUpdater.Client.Dampf.Views;

/// <summary>Dampf's settings: updates, the tray, starting with the system, sound and smoke, the games folder, signing out.</summary>
public sealed partial class SettingsView : UserControl
{
    public SettingsView()
    {
        InitializeComponent();

        // Letting go of the volume: a toot at the new volume.
        VolumeSlider.AddHandler(PointerReleasedEvent, (_, _) => SoundBoard.Play(Sfx.Toot, 0.8), RoutingStrategies.Tunnel | RoutingStrategies.Bubble, handledEventsToo: true);
    }
}
