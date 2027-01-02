using Avalonia;

namespace DeveUpdater.Client;

internal static class Program
{
    /// <summary>Which app and server this downloader is for; null when it does not know (see <see cref="Problem"/>).</summary>
    public static ClientContext? Context { get; private set; }

    public static string? Problem { get; private set; }

    /// <summary>The name this Dampf is known by to a second start (see <see cref="Dampf.OneDampf"/>).</summary>
    public static string? OneDampfName { get; private set; }

    [STAThread]
    public static void Main(string[] args)
    {
        if (args is [SelfUpdate.FinishSwitch, var program, var processId, .. var arguments])
        {
            SelfUpdate.Finish(program, processId, arguments);
            return;
        }

        // Started again by a new version of itself that could not take its place (see SelfUpdate).
        string? updateFailed = null;
        if (args is [SelfUpdate.FailedSwitch, var reason, .. var rest])
        {
            (updateFailed, args) = (reason, rest);
        }

        SelfUpdate.RemoveLeftovers();
        Context = ClientContext.Create(args, out var problem) is { } context ? context with { SelfUpdateFailed = updateFailed } : null;
        Problem = problem;

        // Only one Dampf: a second start shows the one that runs (out of the tray) and ends; started by the system at
        // login while one runs, it just ends.
        if (Context is { IsDampf: true } dampf)
        {
            OneDampfName = Dampf.OneDampf.NameFor(SelfUpdate.Program is { } self ? Path.GetDirectoryName(self) : null);
            if (!Dampf.OneDampf.Claim(OneDampfName, show: !dampf.Arguments.Contains(Dampf.StartWithSystem.Switch)))
            {
                return;
            }
        }

        try
        {
            BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);
        }
        finally
        {
            Dampf.DiskQueue.Finish(TimeSpan.FromSeconds(10)); // the last settings and log lines are on the disk
            Dampf.OneDampf.Release();
        }
    }

    public static AppBuilder BuildAvaloniaApp() => AppBuilder.Configure<App>().UsePlatformDetect().LogToTrace();
}
