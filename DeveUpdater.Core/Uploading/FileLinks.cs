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

    [LibraryImport("kernel32.dll", EntryPoint = "CreateHardLinkW", StringMarshalling = StringMarshalling.Utf16, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CreateHardLink(string newPath, string existing, IntPtr securityAttributes);
}
