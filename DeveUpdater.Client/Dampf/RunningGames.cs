using System.Diagnostics;
using System.Runtime.InteropServices;

namespace DeveUpdater.Client.Dampf;

/// <summary>
/// Which games are running: any program running from a game's folder, however it was started (from Dampf, a shortcut,
/// the folder itself). On Linux also a Windows build run through Proton or Wine: Wine's command line names it.
/// </summary>
public static class RunningGames
{
    /// <summary>Of <paramref name="folders"/> (games' folders), the ones a running program comes from.</summary>
    public static ISet<string> Among(IReadOnlyCollection<string> folders)
    {
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        var found = new HashSet<string>(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        var inside = folders.Where(Directory.Exists).Select(f => (Folder: f, Prefix: Path.TrimEndingDirectorySeparator(Path.GetFullPath(f)) + Path.DirectorySeparatorChar)).ToList();
        if (inside.Count == 0)
        {
            return found;
        }

        foreach (string where in Programs())
        {
            foreach (var (folder, prefix) in inside)
            {
                if (where.Contains(prefix, comparison))
                {
                    found.Add(folder);
                }
            }
        }

        return found;
    }

    /// <summary>Where each running program comes from: its file, and on Linux also its command line.</summary>
    private static IEnumerable<string> Programs()
    {
        if (OperatingSystem.IsWindows())
        {
            foreach (var process in Process.GetProcesses())
            {
                using (process)
                {
                    if (ImageOf(process.Id) is { } image)
                    {
                        yield return image;
                    }
                }
            }

            yield break;
        }

        if (!Directory.Exists("/proc"))
        {
            yield break;
        }

        foreach (string dir in Directory.EnumerateDirectories("/proc"))
        {
            if (!int.TryParse(Path.GetFileName(dir), out _))
            {
                continue;
            }

            string? exe = null, command = null;
            try
            {
                exe = new FileInfo(Path.Combine(dir, "exe")).LinkTarget;
                command = File.ReadAllText(Path.Combine(dir, "cmdline")).Replace('\0', ' ');
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                // Gone meanwhile, or not ours to look at.
            }

            if (exe != null)
            {
                yield return exe;
            }

            // A Windows game through Wine or Proton: the program is Wine, the game is in its command line, written the
            // Windows way (Z:\home\…). Only for those: a file manager showing the game's folder does not run the game.
            if (!string.IsNullOrEmpty(command) && exe != null && Path.GetFileName(exe).Contains("wine", StringComparison.OrdinalIgnoreCase))
            {
                yield return command.Replace('\\', '/').Replace("Z:/", "/", StringComparison.OrdinalIgnoreCase);
            }
        }
    }

    /// <summary>The program file of process <paramref name="id"/> (Windows), or null when it cannot be asked.</summary>
    private static string? ImageOf(int id)
    {
        IntPtr handle = Native.OpenProcess(Native.QueryLimitedInformation, false, id);
        if (handle == IntPtr.Zero)
        {
            return null;
        }

        try
        {
            var buffer = new char[1024];
            uint size = (uint)buffer.Length;
            return Native.QueryFullProcessImageNameW(handle, 0, buffer, ref size) ? new string(buffer, 0, (int)size) : null;
        }
        finally
        {
            Native.CloseHandle(handle);
        }
    }

    private static class Native
    {
        public const uint QueryLimitedInformation = 0x1000;

        [DllImport("kernel32.dll", SetLastError = true)]
        public static extern IntPtr OpenProcess(uint access, bool inherit, int processId);

        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool QueryFullProcessImageNameW(IntPtr process, uint flags, [Out] char[] name, ref uint size);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        public static extern bool CloseHandle(IntPtr handle);
    }
}
