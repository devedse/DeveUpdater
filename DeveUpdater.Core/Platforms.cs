using System.Runtime.InteropServices;

namespace DeveUpdater.Core;

/// <summary>
/// The systems a game has builds for, named like .NET runtime identifiers: "win-x64", "win-arm64", "linux-x64",
/// "linux-arm64". Every build is the build of one system.
/// </summary>
/// <remarks>
/// <para>Which build a PC gets (<see cref="TryChoose"/>): the build for its system; on Windows on ARM otherwise the x64
/// build (Windows 11 on ARM runs x64 programs). Otherwise none: the downloader says so and offers a build that can
/// still run there with some help (<see cref="Alternative"/>: the Windows build on Linux, with Proton or Wine).</para>
/// <para>On the server a game's builds are its "slots", called "{game}@{system}" (<see cref="SlotKey"/>), which is
/// also the name an upload of such a build uses.</para>
/// </remarks>
public static class Platforms
{
    /// <summary>The systems a build can be for (and the server builds downloaders for), in the order they are shown.</summary>
    public static IReadOnlyList<string> Known => KnownOrder;

    private static readonly string[] KnownOrder = ["win-x64", "win-arm64", "linux-x64", "linux-arm64"];

    /// <summary>
    /// The system of this PC: its operating system and its processor (also when this program is an x64 one running on
    /// Windows on ARM, so that it gets the ARM build of a game when there is one).
    /// </summary>
    public static string Current { get; } = Of(
        OperatingSystem.IsWindows() ? "win" : OperatingSystem.IsMacOS() ? "osx" : OperatingSystem.IsLinux() ? "linux" : "unknown",
        RuntimeInformation.OSArchitecture);

    private static string Of(string os, Architecture architecture) => os + "-" + architecture switch
    {
        Architecture.X64 => "x64",
        Architecture.Arm64 => "arm64",
        Architecture.X86 => "x86",
        Architecture.Arm => "arm",
        var other => other.ToString().ToLowerInvariant(),
    };

    /// <summary>One of the <see cref="Known"/> systems, exactly ("win-x64", not "windows").</summary>
    public static bool IsValid([System.Diagnostics.CodeAnalysis.NotNullWhen(true)] string? platform) => platform != null && KnownOrder.Contains(platform);

    /// <summary>
    /// What a person may type for a system: "windows", "win", "win-x64", "Windows-ARM64", "linux", "linux-aarch64",
    /// "linux-x86_64", … → "win-x64", "win-arm64", "linux-x64", "linux-arm64" (without a processor: x64). False when it
    /// is not one of the <see cref="Known"/> systems.
    /// </summary>
    public static bool TryParse(string? text, [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out string? platform)
    {
        platform = null;
        string t = (text ?? string.Empty).Trim().ToLowerInvariant().Replace('_', '-');
        int dash = t.IndexOf('-');
        string os = dash < 0 ? t : t[..dash], arch = dash < 0 ? "x64" : t[(dash + 1)..];
        os = os switch
        {
            "windows" or "win" or "win64" => "win",
            var other => other,
        };
        arch = arch switch
        {
            "x64" or "amd64" or "x86-64" => "x64",
            "arm64" or "aarch64" or "arm" => "arm64",
            var other => other,
        };
        string result = os + "-" + arch;
        if (!IsValid(result))
        {
            return false;
        }

        platform = result;
        return true;
    }

    /// <summary>"Windows x64", "Windows ARM64", "Linux x64", "Linux ARM64" (others as they are).</summary>
    public static string Label(string? platform) => platform switch
    {
        "win-x64" => "Windows x64",
        "win-arm64" => "Windows ARM64",
        "linux-x64" => "Linux x64",
        "linux-arm64" => "Linux ARM64",
        "osx-arm64" => "macOS ARM64",
        "osx-x64" => "macOS x64",
        null => "unknown",
        _ => platform,
    };

    /// <summary>"Windows", "Linux": the operating system alone.</summary>
    public static string OsLabel(string? platform) => platform?.Split('-')[0] switch
    {
        "win" => "Windows",
        "linux" => "Linux",
        "osx" => "macOS",
        var other => other ?? "unknown",
    };

    /// <summary>The server's name for a game's build of a system: "{game}@{system}".</summary>
    public static string SlotKey(string game, string platform) => $"{game}@{platform}";

    /// <summary>"holdthegap@win-arm64" → ("holdthegap", "win-arm64"); "holdthegap" → ("holdthegap", null).</summary>
    public static (string Game, string? Platform) SplitSlotKey(string key)
    {
        int at = key.IndexOf('@');
        return at < 0 ? (key, null) : (key[..at], key[(at + 1)..]);
    }

    /// <summary>
    /// Which of a game's builds (<paramref name="available"/>: their systems) a PC of <paramref name="wanted"/> gets: its
    /// own; on Windows on ARM otherwise the x64 one. Without a system (an older downloader that does not say): the
    /// Windows x64 build, else the first. False when there is none for it (see <see cref="Alternative"/>).
    /// </summary>
    public static bool TryChoose(string? wanted, IReadOnlyCollection<string> available, [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out string? chosen)
    {
        chosen = null;
        if (wanted != null && available.Contains(wanted))
        {
            chosen = wanted;
        }
        else if (wanted == "win-arm64" && available.Contains("win-x64"))
        {
            chosen = "win-x64";
        }
        else if (wanted == null && available.Count > 0)
        {
            chosen = available.Contains("win-x64") ? "win-x64" : available.OrderBy(Order).First();
        }

        return chosen != null;
    }

    /// <summary>
    /// When a game has no build for <paramref name="wanted"/>: a build of another system that can still run there with
    /// some help, and that help ("Proton or Wine"); null when there is none. The player is asked first.
    /// </summary>
    public static (string Platform, string With)? Alternative(string wanted, IReadOnlyCollection<string> available)
    {
        (string Platform, string With)[] options = wanted switch
        {
            "linux-x64" => [("win-x64", "Proton or Wine")],
            "linux-arm64" => [("linux-x64", "FEX or Box64"), ("win-x64", "FEX or Box64 with Wine")],
            "osx-arm64" or "osx-x64" => [("win-x64", "CrossOver or Wine")],
            _ => [],
        };
        return options.Where(o => available.Contains(o.Platform)).Select(o => ((string, string)?)o).FirstOrDefault();
    }

    /// <summary>Sort order of systems: <see cref="Known"/>, then the rest by name.</summary>
    public static (int, string) Order(string? platform)
        => Array.IndexOf(KnownOrder, platform) is >= 0 and var i ? (i, platform!) : (KnownOrder.Length, platform ?? string.Empty);

    /// <summary>
    /// The system a build folder is for, from the programs at its top (.exe files, and Linux programs that are not
    /// libraries; <paramref name="skip"/> is left out): the one system they are all for, not counting helpers such as
    /// UnityCrashHandler64.exe when there are others. Null when that cannot be told.
    /// </summary>
    public static string? OfBuild(string folder, Func<string, bool>? skip = null)
    {
        var programs = ProgramsOf(folder, skip);
        var main = programs.Where(p => !Publishing.LaunchDetector.IsHelper(p.Path)).ToList();
        return (main.Count > 0 ? main : programs).Select(p => p.System).Distinct().ToList() is [var only] ? only : null;
    }

    /// <summary>The programs at the top of a build folder with their systems (see <see cref="OfBuild"/>), the .exe files first.</summary>
    public static IReadOnlyList<(string Path, string System)> ProgramsOf(string folder, Func<string, bool>? skip = null)
    {
        if (!Directory.Exists(folder))
        {
            return [];
        }

        return Directory.EnumerateFiles(folder)
            .Where(f => skip?.Invoke(f) != true && !Path.GetFileName(f).Contains(".so", StringComparison.Ordinal) && !f.EndsWith(".dll", StringComparison.OrdinalIgnoreCase))
            .Select(f => (Path: f, System: OfProgram(f)))
            .Where(x => x.System != null)
            .OrderBy(x => x.Path.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? 0 : 1).ThenBy(x => x.Path, StringComparer.Ordinal)
            .Select(x => (x.Path, x.System!))
            .ToList();
    }

    /// <summary>
    /// The system a program file is for, from its header: a Windows .exe (PE) or a Linux program (ELF), x64 or ARM64.
    /// Null when it is neither or cannot be read.
    /// </summary>
    public static string? OfProgram(string path)
    {
        try
        {
            using var file = File.OpenRead(path);
            Span<byte> head = stackalloc byte[64];
            if (file.ReadAtLeast(head, head.Length, throwOnEndOfStream: false) < head.Length)
            {
                return null;
            }

            if (head[0] == 0x7F && head[1] == (byte)'E' && head[2] == (byte)'L' && head[3] == (byte)'F')
            {
                ushort machine = head[5] == 2 ? (ushort)(head[18] << 8 | head[19]) : (ushort)(head[18] | head[19] << 8);
                return machine switch { 0x3E => "linux-x64", 0xB7 => "linux-arm64", _ => null };
            }

            if (head[0] == (byte)'M' && head[1] == (byte)'Z')
            {
                int pe = BitConverter.ToInt32(head[0x3C..]);
                Span<byte> header = stackalloc byte[6];
                file.Position = pe;
                if (file.ReadAtLeast(header, 6, throwOnEndOfStream: false) < 6 || header[0] != (byte)'P' || header[1] != (byte)'E' || header[2] != 0 || header[3] != 0)
                {
                    return null;
                }

                return (header[4] | header[5] << 8) switch { 0x8664 => "win-x64", 0xAA64 => "win-arm64", _ => null };
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentOutOfRangeException)
        {
        }

        return null;
    }
}
