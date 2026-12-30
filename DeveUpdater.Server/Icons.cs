using System.Buffers.Binary;
using DeveUpdater.Core;
using DeveUpdater.Core.Index;
using DeveUpdater.Core.Publishing;

namespace DeveUpdater.Server;

/// <summary>
/// The icon of an app: apps/{app}/icon.ico when you put one there, otherwise the icon of the game's own .exe, otherwise
/// DeveUpdater's default icon.
/// </summary>
public static class Icons
{
    /// <summary>DeveUpdater's own icon (a download arrow).</summary>
    public static byte[] Default { get; } = ReadResource("Default.icon.ico");

    /// <summary>Dampf's icon (a steam locomotive with its smoke), built into Dampf.</summary>
    public static byte[] Dampf { get; } = ReadResource("Dampf.icon.ico");

    /// <summary>Dampf's icon as a 256 px PNG, for its page.</summary>
    public static byte[] DampfPng { get; } = ReadResource("Dampf.icon.png");

    /// <summary>The icon for <paramref name="app"/> as an .ico file, and where it came from ("icon.ico", "Game.exe", "default").</summary>
    /// <summary>
    /// The icon of a game: icon.ico in apps/{app}/, else the icon of the program of its builds (the default build's
    /// first, then the systems' in order), else the default.
    /// </summary>
    public static (byte[] Ico, string Source) For(GameView game)
    {
        foreach (var slot in game.Slots)
        {
            if (For(slot) is { Source: not "default" } found)
            {
                return found;
            }
        }

        return (Default, "default");
    }

    /// <summary>The icon of one build: icon.ico in apps/{app}/, else its program's, else the default.</summary>
    public static (byte[] Ico, string Source) For(AppState app)
    {
        if (File.Exists(app.Store.IconPath))
        {
            try
            {
                return (File.ReadAllBytes(app.Store.IconPath), "icon.ico");
            }
            catch (IOException)
            {
            }
        }

        if (app.Store.Current is { Index.Launch: { } launch } build && launch.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)
            && PeIcons.Extract(BuildPaths.Combine(build.FilesDirectory, launch)) is { } fromExe)
        {
            return (fromExe, launch);
        }

        return (Default, "default");
    }

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, (string Key, string Stamp)> s_stamps = new();

    /// <summary>
    /// A short fingerprint of <paramref name="game"/>'s icon (see <see cref="Core.AppInfo.Icon"/>). Worked out again only
    /// when what it comes from changes (icon.ico, or one of the game's builds), since Dampf asks every minute.
    /// </summary>
    public static string Stamp(GameView game)
    {
        string icon = game.Main.Store.IconPath;
        var file = new FileInfo(icon);
        string key = (file.Exists ? $"{file.Length}:{file.LastWriteTimeUtc.Ticks}" : "-") + "|" + string.Join(",", game.Slots.Select(s => s.Store.Current?.Fingerprint));
        if (s_stamps.TryGetValue(game.Name, out var known) && known.Key == key)
        {
            return known.Stamp;
        }

        string stamp = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(For(game).Ico))[..12];
        s_stamps[game.Name] = (key, stamp);
        return stamp;
    }

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, (string Key, string? Stamp)> s_sounds = new();

    /// <summary>A game's own sound (see <see cref="Core.AppInfo.Sound"/>): apps/{game}/sound.wav.</summary>
    public static string SoundPath(GameView game) => Path.Combine(Path.GetDirectoryName(game.Main.Store.IconPath)!, "sound.wav");

    /// <summary>A short fingerprint of <paramref name="game"/>'s sound, or null without one (worked out again only when the file changed).</summary>
    public static string? SoundStamp(GameView game)
    {
        var file = new FileInfo(SoundPath(game));
        string key = file.Exists ? $"{file.Length}:{file.LastWriteTimeUtc.Ticks}" : "-";
        if (s_sounds.TryGetValue(game.Name, out var known) && known.Key == key)
        {
            return known.Stamp;
        }

        string? stamp = null;
        try
        {
            stamp = file.Exists ? Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(file.FullName)))[..12] : null;
        }
        catch (IOException)
        {
        }

        s_sounds[game.Name] = (key, stamp);
        return stamp;
    }

    /// <summary>The largest image of an .ico file when it is a PNG (as modern icons are), for the dashboard; otherwise null.</summary>
    public static byte[]? LargestPng(byte[] ico) => IcoFile.LargestPng(ico);

    internal static byte[] ReadResource(string name)
    {
        using var stream = typeof(Icons).Assembly.GetManifestResourceStream(name) ?? throw new InvalidOperationException($"Missing resource {name}.");
        using var memory = new MemoryStream();
        stream.CopyTo(memory);
        return memory.ToArray();
    }
}

/// <summary>Reads the icon out of a Windows program (.exe), so a game's downloader gets the game's icon without any setup.</summary>
/// <remarks>
/// <para>A Windows program keeps its icons as resources. An icon is a "group" (RT_GROUP_ICON) that lists images of
/// several sizes, each stored as a separate RT_ICON resource. An .ico file is the same list with the images appended:</para>
/// <code>
/// .exe resources                          .ico file
/// RT_GROUP_ICON 1:  header, entries ──┐   header (6 bytes)
///   entry: 256x256, 32 bpp, id 1      │   entry: 256x256, 32 bpp, size, OFFSET   (16 bytes each)
///   entry:  32x32,  32 bpp, id 2      │   entry:  32x32 …
/// RT_ICON 1: PNG or bitmap bytes      └─→ image bytes …
/// RT_ICON 2: …
/// </code>
/// <para>The group entries are 14 bytes (they end with the RT_ICON id), the .ico entries 16 (they end with the image's
/// offset in the file). The first group in the program is the one Explorer shows.</para>
/// </remarks>
public static class PeIcons
{
    private const int RtIcon = 3, RtGroupIcon = 14, MaxResource = 16 << 20;

    /// <summary>The program's first icon as an .ico file, or null when it has none or is not a Windows program.</summary>
    public static byte[]? Extract(string path)
    {
        try
        {
            using var file = File.OpenRead(path);
            return new Reader(file).ExtractIcon();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException or ArgumentException or OverflowException)
        {
            return null;
        }
    }

    private sealed class Reader(Stream file)
    {
        private readonly List<(uint Va, uint Size, uint Raw)> _sections = [];
        private long _resources;

        public byte[]? ExtractIcon()
        {
            if (U16(0) != 0x5A4D)
            {
                return null; // no "MZ": not a program
            }

            long pe = U32(0x3C);
            if (U32(pe) != 0x00004550)
            {
                return null; // no "PE\0\0"
            }

            int sections = U16(pe + 6), optionalSize = U16(pe + 20);
            long optional = pe + 24;
            int magic = U16(optional);
            long directories = optional + (magic == 0x20B ? 112 : 96);
            uint count = U32(optional + (magic == 0x20B ? 108 : 92));
            if (count < 3)
            {
                return null;
            }

            uint resourceRva = U32(directories + 16);
            for (int i = 0; i < sections; i++)
            {
                long s = optional + optionalSize + (40L * i);
                _sections.Add((U32(s + 12), Math.Max(U32(s + 8), U32(s + 16)), U32(s + 20)));
            }

            if (resourceRva == 0 || Offset(resourceRva) is not { } resources)
            {
                return null;
            }

            _resources = resources;
            var types = Entries(0);
            if (types.FirstOrDefault(t => t.Id == RtGroupIcon) is not { IsDirectory: true } groupType
                || types.FirstOrDefault(t => t.Id == RtIcon) is not { IsDirectory: true } iconType)
            {
                return null;
            }

            var groups = Entries(groupType.Offset);
            if (groups.Count == 0 || FirstData(groups[0]) is not { } group || group.Length < 6)
            {
                return null;
            }

            var images = Entries(iconType.Offset).ToDictionary(e => e.Id, e => e);
            int n = BinaryPrimitives.ReadUInt16LittleEndian(group.AsSpan(4));
            var entries = new List<(byte[] Head, byte[] Data)>();
            for (int i = 0; i < n && 6 + (14 * i) + 14 <= group.Length; i++)
            {
                var e = group.AsSpan(6 + (14 * i), 14);
                int id = BinaryPrimitives.ReadUInt16LittleEndian(e[12..]);
                if (images.TryGetValue(id, out var image) && FirstData(image) is { } data)
                {
                    entries.Add((e[..8].ToArray(), data));
                }
            }

            if (entries.Count == 0)
            {
                return null;
            }

            using var ico = new MemoryStream();
            Span<byte> head = stackalloc byte[6];
            BinaryPrimitives.WriteUInt16LittleEndian(head[2..], 1);
            BinaryPrimitives.WriteUInt16LittleEndian(head[4..], (ushort)entries.Count);
            ico.Write(head);
            int offset = 6 + (16 * entries.Count);
            Span<byte> entry = stackalloc byte[16];
            foreach (var (h, data) in entries)
            {
                h.CopyTo(entry);
                BinaryPrimitives.WriteInt32LittleEndian(entry[8..], data.Length);
                BinaryPrimitives.WriteInt32LittleEndian(entry[12..], offset);
                ico.Write(entry);
                offset += data.Length;
            }

            foreach (var (_, data) in entries)
            {
                ico.Write(data);
            }

            return ico.ToArray();
        }

        /// <summary>The entries of the resource directory at <paramref name="offset"/> (relative to the resource section).</summary>
        private List<(int Id, bool IsDirectory, long Offset)> Entries(long offset)
        {
            long dir = _resources + offset;
            int named = U16(dir + 12), ids = U16(dir + 14);
            var list = new List<(int, bool, long)>();
            for (int i = 0; i < Math.Min(named + ids, 4096); i++)
            {
                long e = dir + 16 + (8L * i);
                uint name = U32(e), target = U32(e + 4);
                list.Add(((name & 0x80000000) != 0 ? -1 : (int)name, (target & 0x80000000) != 0, target & 0x7FFFFFFF));
            }

            return list;
        }

        /// <summary>The data of a resource: follows directories (name → language) to the first data entry.</summary>
        private byte[]? FirstData((int Id, bool IsDirectory, long Offset) entry)
        {
            for (int depth = 0; entry.IsDirectory; depth++)
            {
                var children = Entries(entry.Offset);
                if (children.Count == 0 || depth > 4)
                {
                    return null;
                }

                entry = children[0];
            }

            long dataEntry = _resources + entry.Offset;
            uint rva = U32(dataEntry), size = U32(dataEntry + 4);
            if (size == 0 || size > MaxResource || Offset(rva) is not { } at)
            {
                return null;
            }

            var data = new byte[size];
            file.Position = at;
            file.ReadExactly(data);
            return data;
        }

        private long? Offset(uint rva)
        {
            foreach (var (va, size, raw) in _sections)
            {
                if (rva >= va && rva < va + size)
                {
                    return raw + (long)(rva - va);
                }
            }

            return null;
        }

        private ushort U16(long at)
        {
            Span<byte> b = stackalloc byte[2];
            file.Position = at;
            file.ReadExactly(b);
            return BinaryPrimitives.ReadUInt16LittleEndian(b);
        }

        private uint U32(long at)
        {
            Span<byte> b = stackalloc byte[4];
            file.Position = at;
            file.ReadExactly(b);
            return BinaryPrimitives.ReadUInt32LittleEndian(b);
        }
    }
}
