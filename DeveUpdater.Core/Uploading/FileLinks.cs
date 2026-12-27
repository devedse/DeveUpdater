using System.Runtime.InteropServices;

namespace DeveUpdater.Core.Uploading;

/// <summary>
/// Hard links: a second name for the same file data. The server never changes a published build, so a file that is
/// the same in the new build can be a link to the old one: no copying, no extra disk space, and deleting the old
/// build later leaves the new one intact.
/// </summary>
public static partial class FileLinks
{
    /// <summary>Makes <paramref name="newPath"/> a hard link to <paramref name="existing"/>, or copies it where links are not possible (another disk, a file system without them).</summary>
    /// <returns>True when a link was made, false when the file was copied.</returns>
    public static bool LinkOrCopy(string existing, string newPath)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(newPath)!);
        if (TryLink(existing, newPath))
        {
            return true;
        }

        File.Copy(existing, newPath, overwrite: true);
        return false;
    }

    /// <summary>
    /// Puts a link to <paramref name="existing"/> in place of <paramref name="path"/> (or a copy where links are not
    /// possible, with <paramref name="orCopy"/>). The file at <paramref name="path"/> is only replaced once that
    /// worked: false, and nothing changed, when <paramref name="existing"/> is gone or cannot be linked.
    /// </summary>
    public static bool TryReplaceWithLink(string existing, string path, bool orCopy)
    {
        string temp = path + ".link-" + Guid.NewGuid().ToString("N")[..8];
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            if (!TryLink(existing, temp))
            {
                if (!orCopy)
                {
                    return false;
                }

                File.Copy(existing, temp);
            }

            File.Move(temp, path, overwrite: true);
            return true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            try
            {
                File.Delete(temp);
            }
            catch (Exception again) when (again is IOException or UnauthorizedAccessException)
            {
            }

            return false;
        }
    }

    /// <summary>
    /// Which file data <paramref name="path"/> is: two paths with the same identity are links to the same data (stored
    /// once). Null where it cannot be told (another operating system, or the file is gone).
    /// </summary>
    public static FileIdentity? IdentityOf(string path)
    {
        try
        {
            if (OperatingSystem.IsLinux())
            {
                return Statx(AtCurrentDirectory, path, 0, StatxNlink | StatxIno | StatxSize, out var stat) == 0 && (stat.Mask & StatxIno) != 0
                    ? new FileIdentity(((ulong)stat.DevMajor << 32) | stat.DevMinor, stat.Ino, (long)stat.Size, (int)stat.Nlink)
                    : null;
            }

            if (OperatingSystem.IsWindows())
            {
                using var handle = File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                return GetFileInformationByHandle(handle, out var info)
                    ? new FileIdentity(info.VolumeSerialNumber, ((ulong)info.FileIndexHigh << 32) | info.FileIndexLow, ((long)info.FileSizeHigh << 32) | info.FileSizeLow, (int)info.NumberOfLinks)
                    : null;
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or DllNotFoundException or EntryPointNotFoundException)
        {
        }

        return null;
    }

    private static bool TryLink(string existing, string newPath)
    {
        try
        {
            if (File.Exists(newPath))
            {
                File.Delete(newPath);
            }

            return OperatingSystem.IsWindows() ? CreateHardLink(newPath, existing, IntPtr.Zero) : Link(existing, newPath) == 0;
        }
        catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException or IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    [LibraryImport("libc", EntryPoint = "link", StringMarshalling = StringMarshalling.Utf8)]
    private static partial int Link(string existing, string newPath);

    private const int AtCurrentDirectory = -100;
    private const uint StatxNlink = 0x4, StatxIno = 0x100, StatxSize = 0x200;

    /// <summary>The start of Linux's struct statx (the same on every processor; 256 bytes in all).</summary>
    [StructLayout(LayoutKind.Explicit, Size = 256)]
    private struct StatxBuffer
    {
        [FieldOffset(0)] public uint Mask;
        [FieldOffset(16)] public uint Nlink;
        [FieldOffset(32)] public ulong Ino;
        [FieldOffset(40)] public ulong Size;
        [FieldOffset(136)] public uint DevMajor;
        [FieldOffset(140)] public uint DevMinor;
    }

    [LibraryImport("libc", EntryPoint = "statx", StringMarshalling = StringMarshalling.Utf8)]
    private static partial int Statx(int directory, string path, int flags, uint mask, out StatxBuffer buffer);

    /// <summary>Windows' BY_HANDLE_FILE_INFORMATION (its FILETIMEs are 4-byte aligned, hence the explicit offsets).</summary>
    [StructLayout(LayoutKind.Explicit, Size = 52)]
    private struct FileInformation
    {
        [FieldOffset(28)] public uint VolumeSerialNumber;
        [FieldOffset(32)] public uint FileSizeHigh;
        [FieldOffset(36)] public uint FileSizeLow;
        [FieldOffset(40)] public uint NumberOfLinks;
        [FieldOffset(44)] public uint FileIndexHigh;
        [FieldOffset(48)] public uint FileIndexLow;
    }

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetFileInformationByHandle(Microsoft.Win32.SafeHandles.SafeFileHandle handle, out FileInformation information);

    [LibraryImport("kernel32.dll", EntryPoint = "CreateHardLinkW", StringMarshalling = StringMarshalling.Utf16, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CreateHardLink(string newPath, string existing, IntPtr securityAttributes);
}

/// <summary>Which stored data a file is (see <see cref="FileLinks.IdentityOf"/>): equal for the names of one hard-linked file.</summary>
/// <param name="Links">How many names the data has (on the whole disk, not only in the builds).</param>
public readonly record struct FileIdentity(ulong Device, ulong File, long Size, int Links)
{
    /// <summary>The same data (the size and number of names may be read at different moments).</summary>
    public bool SameAs(FileIdentity other) => Device == other.Device && File == other.File;
}
