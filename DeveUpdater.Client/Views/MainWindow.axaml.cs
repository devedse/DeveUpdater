using Avalonia.Controls;
using Avalonia.Platform.Storage;
using DeveUpdater.Client.ViewModels;

namespace DeveUpdater.Client.Views;

/// <summary>The downloader's window: shows <see cref="MainView"/> and provides the folder picker.</summary>
public sealed partial class MainWindow : Window, IViewServices
{
    public MainWindow()
    {
        InitializeComponent();
        using var icon = ClientContext.Icon();
        if (icon != null)
        {
            try
            {
                Icon = new WindowIcon(icon);
            }
            catch (Exception e) when (e is ArgumentException or InvalidOperationException or NotSupportedException)
            {
                // A damaged icon only means the default one.
            }
        }
    }

    public async Task<string?> PickFolderAsync(string title, string start)
    {
        var options = new FolderPickerOpenOptions { Title = title, AllowMultiple = false };
        string? existing = start;
        while (existing != null && !Directory.Exists(existing))
        {
            existing = Path.GetDirectoryName(existing);
        }

        if (existing != null)
        {
            options.SuggestedStartLocation = await StorageProvider.TryGetFolderFromPathAsync(existing);
        }

        var folders = await StorageProvider.OpenFolderPickerAsync(options);
        return folders.Count > 0 ? folders[0].TryGetLocalPath() : null;
    }

    void IViewServices.Close() => Close();
}
