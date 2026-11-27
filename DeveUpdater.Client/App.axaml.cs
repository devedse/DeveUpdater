using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using DeveUpdater.Client.ViewModels;
using DeveUpdater.Client.Views;

namespace DeveUpdater.Client;

public sealed class App : Application
{
    public override void Initialize() => AvaloniaXamlLoader.Load(this);

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            // FluentAvalonia's system-theme detection shells out to gsettings on Linux (missing on many systems), so it
            // is only used on Windows and macOS (as in DeveParTools).
            if ((OperatingSystem.IsWindows() || OperatingSystem.IsMacOS()) && Styles.OfType<FluentAvalonia.Styling.FluentAvaloniaTheme>().FirstOrDefault() is { } fluent)
            {
                fluent.PreferSystemTheme = true;
            }

            var window = new MainWindow();
            if (Program.Context is { } context)
            {
                var model = new MainViewModel(context) { View = window };
                window.Content = model;
                window.Title = model.WindowTitle;
                window.Opened += async (_, _) => await model.StartAsync();
            }
            else
            {
                window.Content = new ProblemViewModel(Program.Problem ?? "Unknown problem.");
            }

            desktop.MainWindow = window;
        }

        base.OnFrameworkInitializationCompleted();
    }
}
