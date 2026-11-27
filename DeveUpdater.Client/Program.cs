using Avalonia;

namespace DeveUpdater.Client;

internal static class Program
{
    /// <summary>Which app and server this downloader is for; null when it does not know (see <see cref="Problem"/>).</summary>
    public static ClientContext? Context { get; private set; }

    public static string? Problem { get; private set; }

    [STAThread]
    public static void Main(string[] args)
    {
        if (args is [SelfUpdate.FinishSwitch, var program, var processId])
        {
            SelfUpdate.Finish(program, processId);
            return;
        }

        SelfUpdate.RemoveLeftovers();
        Context = ClientContext.Create(args, out var problem);
        Problem = problem;
        BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);
    }

    public static AppBuilder BuildAvaloniaApp() => AppBuilder.Configure<App>().UsePlatformDetect().LogToTrace();
}
