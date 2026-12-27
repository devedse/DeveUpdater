using System.Runtime.InteropServices;
using System.Text.RegularExpressions;

namespace DeveUpdater.Core;

/// <summary>
/// The systems a game can have a build of its own for, named like .NET runtime identifiers: "win-x64", "win-arm64",
/// "linux-x64", "linux-arm64". A game's build without a system (null here) is its default build: for every system
/// that has no build of its own.
/// </summary>
/// <remarks>
/// <para>Which build a PC gets (<see cref="TryChoose"/>): the build for its system; on Windows on ARM otherwise the x64
/// build (Windows 11 on ARM runs x64 programs); otherwise the default build. A PC never gets a build of another
/// processor that it cannot run.</para>
/// <para>On the server a game's builds are its "slots": the default one is called like the game, the others
/// "{game}@{system}" (<see cref="SlotKey"/>), which is also the name an upload of such a build uses.</para>
/// </remarks>
public static partial class Platforms
{
    /// <summary>The systems the server builds downloaders for, in the order they are shown.</summary>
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

    /// <summary>A system name as the server keeps it: lowercase letters and digits, "{os}-{processor}".</summary>
    public static bool IsValid(string? platform) => platform is { Length: > 0 and <= 32 } && PlatformPattern().IsMatch(platform);

    /// <summary>
    /// What a person may type for a system: "windows", "win", "win-x64", "Windows-ARM64", "linux", "linux-aarch64",
    /// "linux-x86_64", … → "win-x64", "win-arm64", "linux-x64", "linux-arm64" (without a processor: x64). "default"
    /// (or empty) → null: the default build. Returns false when it is not a system name.
    /// </summary>
    public static bool TryParse(string? text, out string? platform)
    {
        platform = null;
        string t = (text ?? string.Empty).Trim().ToLowerInvariant().Replace('_', '-');
        if (t is "" or "default" or "any" or "all")
        {
            return true;
        }

        int dash = t.IndexOf('-');
        string os = dash < 0 ? t : t[..dash], arch = dash < 0 ? "x64" : t[(dash + 1)..];
        os = os switch
        {
            "windows" or "win" or "win64" => "win",
            "macos" or "mac" or "osx" => "osx",
            var other => other,
        };
        arch = arch switch
        {
            "x64" or "amd64" or "x86-64" => "x64",
            "arm64" or "aarch64" => "arm64",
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

    /// <summary>"Windows", "Windows (ARM)", "Linux", "Linux (ARM)", "macOS"; "Default" for the default build.</summary>
    public static string Label(string? platform) => platform switch
    {
        null => "Default",
        "win-x64" => "Windows",
        "win-arm64" => "Windows (ARM)",
        "linux-x64" => "Linux",
        "linux-arm64" => "Linux (ARM)",
        "osx-arm64" => "macOS",
        _ => platform,
    };

    /// <summary>The server's name for a game's build: the game for the default build, "{game}@{system}" for another.</summary>
    public static string SlotKey(string game, string? platform) => platform == null ? game : $"{game}@{platform}";

    /// <summary>"holdthegap@win-arm64" → ("holdthegap", "win-arm64"); "holdthegap" → ("holdthegap", null).</summary>
    public static (string Game, string? Platform) SplitSlotKey(string key)
    {
        int at = key.IndexOf('@');
        return at < 0 ? (key, null) : (key[..at], key[(at + 1)..]);
    }

    /// <summary>
    /// Which of a game's builds (<paramref name="available"/>: their systems, null for the default build) a PC of
    /// <paramref name="wanted"/> gets: its own; on Windows on ARM the x64 one; otherwise the default build. Without a
    /// system (an older downloader that does not say): the default build, else the Windows one, else the first. False
    /// when none of them runs on it.
    /// </summary>
    public static bool TryChoose(string? wanted, IReadOnlyCollection<string?> available, out string? chosen)
    {
        chosen = null;
        if (wanted != null && available.Contains(wanted))
        {
            chosen = wanted;
            return true;
        }

        if (wanted == "win-arm64" && available.Contains("win-x64"))
        {
            chosen = "win-x64";
            return true;
        }

        if (available.Contains(null))
        {
            return true;
        }

        if (wanted == null && available.Count > 0)
        {
            chosen = available.Contains("win-x64") ? "win-x64" : available.OrderBy(Order).First();
            return true;
        }

        return false;
    }

    /// <summary>Sort order of systems: the default build, then <see cref="Known"/>, then the rest by name.</summary>
    public static (int, string) Order(string? platform)
        => platform == null ? (-1, string.Empty) : Array.IndexOf(KnownOrder, platform) is >= 0 and var i ? (i, platform) : (KnownOrder.Length, platform);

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

    [GeneratedRegex("^[a-z][a-z0-9]*-[a-z0-9]+$")]
    private static partial Regex PlatformPattern();
}
