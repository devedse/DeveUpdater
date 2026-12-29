using System.Runtime.Versioning;

namespace DeveUpdater.Client.Dampf;

/// <summary>
/// Starting Dampf when the player logs in: on Windows a value under HKCU\Software\Microsoft\Windows\CurrentVersion\Run,
/// on Linux ~/.config/autostart/dampf.desktop. Dampf is then started with <see cref="Switch"/> (to the tray, or minimised).
/// </summary>
public static class StartWithSystem
{
    /// <summary>The command-line switch Dampf gets when the system starts it.</summary>
    public const string Switch = "--minimized";

    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string ValueName = "Dampf";

    /// <summary>"Start with Windows" or "Start when you log in".</summary>
    public static string Label => OperatingSystem.IsWindows() ? "Start with Windows" : "Start when you log in";

    /// <summary>Whether this system can do it (Windows and Linux).</summary>
    public static bool Supported => OperatingSystem.IsWindows() || OperatingSystem.IsLinux();

    private static string DesktopFile => Path.Combine(Environment.GetEnvironmentVariable("XDG_CONFIG_HOME") is { Length: > 0 } config ? config : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".config"), "autostart", "dampf.desktop");

    /// <summary>Turns it on (for <paramref name="program"/>) or off; returns a reason when that did not work.</summary>
    public static string? Set(bool on, string? program)
    {
        try
        {
            if (on && program == null)
            {
                return "Only a released Dampf can start with the system.";
            }

            if (OperatingSystem.IsWindows())
            {
                SetWindows(on, program);
            }
            else if (OperatingSystem.IsLinux())
            {
                if (on)
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(DesktopFile)!);
                    File.WriteAllText(DesktopFile, $"[Desktop Entry]\nType=Application\nName=Dampf\nComment=Installs and updates the games\nExec=\"{program}\" {Switch}\nX-GNOME-Autostart-enabled=true\nTerminal=false\n");
                }
                else if (File.Exists(DesktopFile))
                {
                    File.Delete(DesktopFile);
                }
            }

            return null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            return e.Message;
        }
    }

    [SupportedOSPlatform("windows")]
    private static void SetWindows(bool on, string? program)
    {
        using var key = Microsoft.Win32.Registry.CurrentUser.CreateSubKey(RunKey, writable: true);
        if (on)
        {
            key.SetValue(ValueName, $"\"{program}\" {Switch}");
        }
        else if (key.GetValue(ValueName) != null)
        {
            key.DeleteValue(ValueName, throwOnMissingValue: false);
        }
    }
}
