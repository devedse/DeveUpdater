using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using DeveUpdater.Core;
using DeveUpdater.Core.Client;
using DeveUpdater.Core.Index;

namespace DeveUpdater.Client;

/// <summary>
/// The downloader updating itself, when the server has a newer one (a new server version, or a new icon).
/// </summary>
/// <remarks>
/// <para>A single-file .NET program reads parts of itself from its own file while it runs, so it must never replace its
/// own file and carry on (DeveParTools learned that the hard way). Instead it hands over:</para>
/// <code>
/// old downloader:  download → .{name}.new next to itself, check size, SHA-256 and the server's signature
///                  start .{name}.new --finish-update {program} {pid}    (off the UI thread: Windows scans new programs)
///                  exit, without touching its own file
/// new copy:        wait until {pid} has exited (at most 30 s)
///                  rename {program} → {program}.old, copy itself → {program} (put back on failure)
///                  start {program}, exit
/// new downloader:  delete {program}.old and .{name}.new (retrying while the copy is still closing)
/// </code>
/// </remarks>
public static class SelfUpdate
{
    public const string FinishSwitch = "--finish-update";

    /// <summary>This program's file, when it is a released single-file downloader (not a development build).</summary>
    public static string? Program
    {
        get
        {
            string? path = Environment.ProcessPath;
            if (path == null || Path.GetFileNameWithoutExtension(path).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
            {
                return null;
            }

            string withoutExe = path.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? path[..^4] : path;
            return File.Exists(withoutExe + ".dll") ? null : path; // a build folder, not the single program
        }
    }

    private static string NewCopy(string program) => Path.Combine(Path.GetDirectoryName(program)!, "." + Path.GetFileName(program) + ".new");

    /// <summary>
    /// Downloads and starts a newer downloader when the server has one; returns true when this process should exit
    /// now. Problems (no newer one, no permission, offline) only mean "carry on with this one".
    /// </summary>
    public static async Task<bool> TryUpdateAsync(ClientContext context, ServerClient server, CancellationToken token)
    {
        if (!context.Branded || Program is not { } program || context.PublicKey is not { } key)
        {
            return false;
        }

        string rid = RuntimeInformation.RuntimeIdentifier;
        var info = await server.GetDownloaderInfoAsync(rid, token).ConfigureAwait(false);
        if (info == null || !System.Version.TryParse(info.Version, out var offered) || !System.Version.TryParse(ClientContext.Version, out var mine) || offered <= mine)
        {
            return false;
        }

        if (!BuildSigner.Verify(key, Encoding.UTF8.GetBytes(DownloaderInfo.SignedText(context.App, rid, info.Version, info.Size, info.Sha256)), Convert.FromBase64String(info.Signature)))
        {
            return false;
        }

        string copy = NewCopy(program);
        try
        {
            await using (var file = File.Create(copy))
            {
                await server.DownloadDownloaderAsync(rid, file, token).ConfigureAwait(false);
            }

            byte[] sha;
            await using (var file = File.OpenRead(copy))
            {
                sha = await SHA256.HashDataAsync(file, token).ConfigureAwait(false);
            }

            if (new FileInfo(copy).Length != info.Size || Convert.ToHexStringLower(sha) != info.Sha256)
            {
                File.Delete(copy);
                return false;
            }

            if (!OperatingSystem.IsWindows())
            {
                File.SetUnixFileMode(copy, File.GetUnixFileMode(program) | UnixFileMode.UserExecute);
            }

            var start = new ProcessStartInfo(copy) { UseShellExecute = false };
            start.ArgumentList.Add(FinishSwitch);
            start.ArgumentList.Add(program);
            start.ArgumentList.Add(Environment.ProcessId.ToString(CultureInfo.InvariantCulture));
            await Task.Run(() => Process.Start(start), token).ConfigureAwait(false);
            return true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or UpdateException or HttpRequestException or System.ComponentModel.Win32Exception)
        {
            try
            {
                File.Delete(copy);
            }
            catch (Exception d) when (d is IOException or UnauthorizedAccessException)
            {
            }

            return false;
        }
    }

    /// <summary>The second half, run by the new copy: put itself in place of <paramref name="program"/> and start it.</summary>
    public static void Finish(string program, string processId)
    {
        if (int.TryParse(processId, CultureInfo.InvariantCulture, out int pid))
        {
            try
            {
                using var old = Process.GetProcessById(pid);
                old.WaitForExit(TimeSpan.FromSeconds(30));
            }
            catch (ArgumentException)
            {
                // Already gone.
            }
        }

        string backup = program + ".old";
        try
        {
            File.Move(program, backup, overwrite: true);
            try
            {
                File.Copy(Environment.ProcessPath!, program);
            }
            catch
            {
                File.Move(backup, program, overwrite: true);
                throw;
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // Not replaced: the old downloader starts again (and offers the update again next time).
        }

        Process.Start(new ProcessStartInfo(program) { UseShellExecute = false });
    }

    /// <summary>Deletes what a self-update left next to this program (the old copy may still be closing for a few seconds).</summary>
    public static void RemoveLeftovers()
    {
        if (Program is not { } program)
        {
            return;
        }

        _ = Task.Run(async () =>
        {
            for (int attempt = 0; attempt < 20; attempt++)
            {
                bool done = true;
                foreach (var path in new[] { program + ".old", NewCopy(program) })
                {
                    try
                    {
                        File.Delete(path);
                    }
                    catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                    {
                        done = false;
                    }
                }

                if (done)
                {
                    return;
                }

                await Task.Delay(500).ConfigureAwait(false);
            }
        });
    }
}
