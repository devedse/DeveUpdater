using System.Diagnostics;
using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Avalonia.Threading;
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

            // Dampf: the same program, built for every game at once.
            if (Program.Context is { IsDampf: true } dampf)
            {
                bool minimized = dampf.Arguments.Contains(Dampf.StartWithSystem.Switch);
                var dampfModel = new Dampf.DampfViewModel(dampf) { SkipStation = minimized };
                var dampfWindow = new Dampf.Views.DampfWindow(dampfModel, minimized);
                Dispatcher.UIThread.UnhandledException += (_, e) =>
                {
                    e.Handled = true;
                    Trace.WriteLine(e.Exception);
                    dampfModel.ShowError(e.Exception);
                };
                TaskScheduler.UnobservedTaskException += (_, e) =>
                {
                    Trace.WriteLine(e.Exception);
                    e.SetObserved();
                };
                desktop.MainWindow = dampfWindow;
                if (Program.OneDampfName is { } name)
                {
                    Dampf.OneDampf.Listen(name, () => Dispatcher.UIThread.Post(dampfWindow.ShowAgain));
                }

                base.OnFrameworkInitializationCompleted();
                return;
            }

            var window = new MainWindow();
            MainViewModel? model = null;
            if (Program.Context is { } context)
            {
                model = new MainViewModel(context) { View = window };
                window.Content = model;
                window.Title = model.WindowTitle;
                window.Opened += async (_, _) => await model.StartAsync();
            }
            else
            {
                window.Content = new ProblemViewModel(Program.Problem ?? "Unknown problem.");
            }

            // The last resort: an error nobody expected (in a button's command, or anything else on the window's thread)
            // is shown in the window instead of closing the downloader without a word.
            Dispatcher.UIThread.UnhandledException += (_, e) =>
            {
                e.Handled = true;
                Trace.WriteLine(e.Exception);
                if (model != null)
                {
                    model.ShowError(e.Exception);
                }
                else
                {
                    window.Content = new ProblemViewModel("Something went wrong: " + MainViewModel.Message(e.Exception));
                }
            };

            // Background work that failed without anyone waiting for it (such as cleaning up after a self-update) has
            // nothing to show: noted, and never allowed to end the program.
            TaskScheduler.UnobservedTaskException += (_, e) =>
            {
                Trace.WriteLine(e.Exception);
                e.SetObserved();
            };

            desktop.MainWindow = window;
        }

        base.OnFrameworkInitializationCompleted();
    }
}
