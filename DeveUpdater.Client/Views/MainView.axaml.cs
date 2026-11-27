using Avalonia.Controls;
using Avalonia.Media.Imaging;

namespace DeveUpdater.Client.Views;

/// <summary>The downloader's content (bindings only; the icon comes from the program itself).</summary>
public sealed partial class MainView : UserControl
{
    public MainView()
    {
        InitializeComponent();
        using var icon = ClientContext.Icon();
        if (icon != null)
        {
            try
            {
                GameIcon.Source = new Bitmap(icon);
            }
            catch (Exception e) when (e is ArgumentException or InvalidOperationException or NotSupportedException)
            {
                // An icon Skia cannot read: no picture.
            }
        }
    }
}
