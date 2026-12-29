using System.ComponentModel;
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
/// The downloader updating itself, when the server has a newer one (a new server version) or a rebuilt one (a new icon
/// or name: the same version, another file); and, when the player agrees, replacing itself with the version made for
/// the PC's processor (an x64 downloader on Windows on ARM, when the server has an ARM one for the game).
/// </summary>
/// <remarks>
/// <para>A single-file .NET program reads parts of itself from its own file while it runs, so it must never replace its
/// own file and carry on (DeveParTools learned that the hard way). Instead it hands over:</para>
/// <code>
/// old downloader:  download → .{name}.new next to itself (giving up when nothing arrives for 30 s), check size,
///                  SHA-256 and the server's signature
///                  start .{name}.new --finish-update {program} {pid} {its own arguments}
///                  (off the UI thread: Windows scans new programs), exit without touching its own file
/// new copy:        wait until {pid} has exited (at most 30 s)
///                  delete {program}.old (an earlier update's), copy itself → .{name}.incoming,
///                  rename {program} → {program}.old and .{name}.incoming → {program} (put back on failure)
///                  start {program} {arguments}, exit
///                  when any of that failed: put the old one back, start it with --update-failed {reason} {arguments}
/// new downloader:  delete {program}.old, .{name}.new and .{name}.incoming (retrying while the copy is still closing)
/// </code>
/// <para>The old downloader started with --update-failed does not update itself in that run, and says why: a downloader
/// whose new version cannot take its place would otherwise download and restart forever.</para>
/// </remarks>
public static class SelfUpdate
{
    public const string FinishSwitch = "--finish-update";

    /// <summary>
    /// Given (with the reason) to the old downloader when its new version could not take its place: it then does not
    /// update itself in that run (see <see cref="ClientContext.SelfUpdateFailed"/>).
    /// </summary>
    public const string FailedSwitch = "--update-failed";

    /// <summary>How long the download of a new downloader may go without receiving a byte before this one carries on.</summary>
    public static readonly TimeSpan StallTimeout = TimeSpan.FromSeconds(30);

    /// <summary>A downloader made for this PC's processor, which the server offers for this game (see <see cref="FindNativeAsync"/>).</summary>
    /// <param name="Rid">Its system, e.g. "win-arm64".</param>
    public sealed record NativeDownloader(string Rid, DownloaderInfo Info);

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

    /// <summary>Where the new copy puts itself first, so a power cut while copying never leaves a broken program.</summary>
    internal static string Incoming(string program) => Path.Combine(Path.GetDirectoryName(program)!, "." + Path.GetFileName(program) + ".incoming");

    /// <summary>
    /// Downloads and starts a newer downloader when the server has one; returns true when this process should exit
    /// now. Problems (no newer one, no permission, a download that stops) only mean "carry on with this one".
    /// </summary>
    /// <param name="progress">Reports the download once it starts (not while only asking whether there is one).</param>
    public static async Task<bool> TryUpdateAsync(ClientContext context, ServerClient server, IProgress<UpdateProgress>? progress, CancellationToken token)
        => await FindUpdateAsync(context, server, token).ConfigureAwait(false) is { } update
           && await InstallUpdateAsync(context, server, update, progress, token).ConfigureAwait(false);

    /// <summary>A newer version of this program on the server: the system it is for, and the server's signed facts about it.</summary>
    public sealed record Update(string Rid, DownloaderInfo Info);

    /// <summary>
    /// The newer version of this program the server has, or null (none, not a released program, or the server could
    /// not say). Changes nothing. Dampf prefers the version made for this PC's processor (an x64 Dampf on Windows on
    /// ARM takes the ARM one as its update).
    /// </summary>
    public static async Task<Update?> FindUpdateAsync(ClientContext context, ServerClient server, CancellationToken token)
    {
        if (!context.Branded || Program is not { } program || context.PublicKey is not { } key)
        {
            return null;
        }

        string own = RuntimeInformation.RuntimeIdentifier, rid = own;
        if (context.IsDampf && Platforms.Known.Contains(Platforms.Current))
        {
            rid = Platforms.Current;
        }

        var info = await server.GetDownloaderInfoAsync(rid, token).ConfigureAwait(false);

        // A Windows ARM downloader whose game no longer has an ARM build: the x64 one, which runs here, keeps it current.
        if (info == null && rid == "win-arm64" && await server.GetDownloaderInfoAsync("win-x64", token).ConfigureAwait(false) is { } x64)
        {
            (rid, info) = ("win-x64", x64);
        }

        // Only a rebuild of this very program is compared by its file; another system's is taken when at least as new
        // (Dampf moving to its native version) or newer (the x64 downloader above).
        string? Sha() => rid == own ? OwnSha256(program) : context.IsDampf ? "another system's program" : null;
        return info != null && Verified(context.App, key, rid, info)
            && await Task.Run(() => Wanted(info, ClientContext.Version, Sha), token).ConfigureAwait(false) ? new Update(rid, info) : null;
    }

    /// <summary>Downloads <paramref name="update"/> and starts it to take this program's place; true when this process should exit now.</summary>
    public static Task<bool> InstallUpdateAsync(ClientContext context, ServerClient server, Update update, IProgress<UpdateProgress>? progress, CancellationToken token)
        => Program is { } program ? InstallAsync(server, program, update.Rid, update.Info, context.Arguments, progress, token) : Task.FromResult(false);

    /// <summary>
    /// Whether to take the downloader <paramref name="offered"/>: a newer version, or the same version with another file
    /// (the server rebuilt it with a new icon or game name, keeping the version). Once taken, the running file is the
    /// offered one, so this cannot update again and again.
    /// </summary>
    /// <param name="ownSha256">The SHA-256 of the running file (lowercase hex); null when it cannot be compared.</param>
    internal static bool Wanted(DownloaderInfo offered, string version, Func<string?> ownSha256)
    {
        if (!System.Version.TryParse(offered.Version, out var theirs) || !System.Version.TryParse(version, out var mine))
        {
            return false;
        }

        return theirs > mine || (theirs == mine && ownSha256() is { } sha && !sha.Equals(offered.Sha256, StringComparison.OrdinalIgnoreCase));
    }

    private static string? s_ownSha256;

    /// <summary>The SHA-256 of this program's file (lowercase hex), worked out once; null when it cannot be read.</summary>
    private static string? OwnSha256(string program)
    {
        if (s_ownSha256 == null)
        {
            try
            {
                using var file = File.OpenRead(program);
                s_ownSha256 = Convert.ToHexStringLower(SHA256.HashData(file));
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                return null;
            }
        }

        return s_ownSha256;
    }

    /// <summary>
    /// The downloader made for this PC's processor, when this one is not (an x64 downloader on Windows on ARM) and the
    /// server has one for the game (it does once the game has a build for that system), at least as new as this one.
    /// Null otherwise. Asks the server; changes nothing.
    /// </summary>
    public static async Task<NativeDownloader?> FindNativeAsync(ClientContext context, ServerClient server, CancellationToken token)
    {
        string own = RuntimeInformation.RuntimeIdentifier, native = Platforms.Current;
        if (!context.Branded || Program == null || context.PublicKey is not { } key || native == own
            || native.Split('-')[0] != own.Split('-')[0] || !Platforms.Known.Contains(native))
        {
            return null;
        }

        var info = await server.GetDownloaderInfoAsync(native, token).ConfigureAwait(false);
        return info != null && System.Version.TryParse(info.Version, out var offered) && System.Version.TryParse(ClientContext.Version, out var mine) && offered >= mine
            && Verified(context.App, key, native, info) ? new NativeDownloader(native, info) : null;
    }

    /// <summary>Replaces this downloader with <paramref name="native"/> (like an update); true when this process should exit now.</summary>
    /// <exception cref="OperationCanceledException">The player stopped it (<paramref name="token"/>).</exception>
    public static Task<bool> SwitchAsync(ClientContext context, ServerClient server, NativeDownloader native, IProgress<UpdateProgress>? progress, CancellationToken token)
        => Program is { } program ? InstallAsync(server, program, native.Rid, native.Info, context.Arguments, progress, token) : Task.FromResult(false);

    private static bool Verified(string app, byte[] key, string rid, DownloaderInfo info)
    {
        try
        {
            return BuildSigner.Verify(key, Encoding.UTF8.GetBytes(DownloaderInfo.SignedText(app, rid, info.Version, info.Size, info.Sha256)), Convert.FromBase64String(info.Signature));
        }
        catch (FormatException)
        {
            return false;
        }
    }

    /// <summary>Downloads the downloader for <paramref name="rid"/>, checks it, and starts it to take this one's place.</summary>
    /// <param name="arguments">This downloader's command line, which the new one is started with too.</param>
    private static async Task<bool> InstallAsync(ServerClient server, string program, string rid, DownloaderInfo info, IReadOnlyList<string> arguments, IProgress<UpdateProgress>? progress, CancellationToken token)
    {
        string copy = NewCopy(program);
        try
        {
            if (!await DownloadAsync(server, rid, copy, info.Size, progress, StallTimeout, token).ConfigureAwait(false))
            {
                TryDelete(copy);
                return false;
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
            foreach (var argument in arguments)
            {
                start.ArgumentList.Add(argument);
            }

            (await Task.Run(() => Process.Start(start), token).ConfigureAwait(false))?.Dispose();
            return true;
        }
        catch (OperationCanceledException)
        {
            TryDelete(copy);
            throw;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or UpdateException or HttpRequestException or Win32Exception)
        {
            TryDelete(copy);
            return false;
        }
    }

    /// <summary>
    /// Downloads the downloader for <paramref name="rid"/> into <paramref name="path"/>, reporting how far it is; false
    /// when nothing arrived for <paramref name="stall"/> (a dropped connection must not keep the window waiting forever).
    /// </summary>
    /// <param name="size">The size the server announced (for the progress).</param>
    /// <exception cref="OperationCanceledException">The player stopped it (<paramref name="token"/>).</exception>
    internal static async Task<bool> DownloadAsync(ServerClient server, string rid, string path, long size, IProgress<UpdateProgress>? progress, TimeSpan stall, CancellationToken token)
    {
        using var watchdog = CancellationTokenSource.CreateLinkedTokenSource(token);
        watchdog.CancelAfter(stall);
        long done = 0, percent = 0;
        progress?.Report(new UpdateProgress(UpdateStage.Downloading, 0, size, "Updating the downloader"));
        try
        {
            await using var file = File.Create(path);
            var counting = new CountingStream(file, n =>
            {
                watchdog.CancelAfter(stall); // something arrived: the wait starts over
                done += n;
                if (size > 0 && done * 100 / size != percent)
                {
                    percent = done * 100 / size;
                    progress?.Report(new UpdateProgress(UpdateStage.Downloading, done, size, "Updating the downloader"));
                }
            });
            await server.DownloadDownloaderAsync(rid, counting, watchdog.Token).ConfigureAwait(false);
            return true;
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            return false;
        }
    }

    /// <summary>The second half, run by the new copy: put itself in place of <paramref name="program"/> and start it.</summary>
    /// <param name="arguments">The old downloader's command line, passed on (a first run with --dir E:\Game keeps that folder).</param>
    public static void Finish(string program, string processId, IReadOnlyList<string> arguments)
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

        string? problem = Replace(Environment.ProcessPath!, program);
        if (problem == null)
        {
            if (Start(program, arguments) is not { } notStarted)
            {
                return;
            }

            problem = "the new version did not start: " + notStarted;
            PutBack(program);
        }

        // The old downloader carries on, without trying to update itself again in this run.
        Start(program, [FailedSwitch, problem, .. arguments]);
    }

    /// <summary>
    /// Puts <paramref name="source"/> in place of <paramref name="program"/>, keeping the old one as {program}.old; null
    /// when done, otherwise why not (then <paramref name="program"/> is as it was).
    /// </summary>
    internal static string? Replace(string source, string program)
    {
        string backup = program + ".old", incoming = Incoming(program);
        try
        {
            // An earlier update's .old keeps the old program's attributes: a read-only one would make the rename below
            // fail every time.
            Delete(backup, attempts: 5);

            // Copied under another name first and renamed after: a power cut while copying leaves the old program as it was.
            File.Copy(source, incoming, overwrite: true);
            File.Move(program, backup);
            try
            {
                File.Move(incoming, program);
            }
            catch
            {
                File.Move(backup, program);
                throw;
            }

            return null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            TryDelete(incoming);
            return e.Message;
        }
    }

    /// <summary>Puts {program}.old back in place of <paramref name="program"/> (the new one did not start).</summary>
    private static void PutBack(string program)
    {
        try
        {
            File.Move(program + ".old", program, overwrite: true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // Nothing more to try: starting it below says whether it runs.
        }
    }

    /// <summary>Starts <paramref name="program"/>; null when it started, otherwise why not.</summary>
    private static string? Start(string program, IEnumerable<string> arguments)
    {
        var start = new ProcessStartInfo(program) { UseShellExecute = false };
        foreach (var argument in arguments)
        {
            start.ArgumentList.Add(argument);
        }

        try
        {
            using var process = Process.Start(start);
            return null;
        }
        catch (Exception e) when (e is Win32Exception or InvalidOperationException or IOException or UnauthorizedAccessException)
        {
            return e.Message;
        }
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
                foreach (var path in new[] { program + ".old", NewCopy(program), Incoming(program) })
                {
                    try
                    {
                        Delete(path, attempts: 1);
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

    /// <summary>
    /// Deletes <paramref name="path"/> when it is there, read-only or not, trying <paramref name="attempts"/> times
    /// (half a second apart) while it is still in use; throws when it stays.
    /// </summary>
    private static void Delete(string path, int attempts)
    {
        for (int attempt = 1; ; attempt++)
        {
            try
            {
                if (File.Exists(path))
                {
                    File.SetAttributes(path, FileAttributes.Normal);
                    File.Delete(path);
                }

                return;
            }
            catch (Exception e) when ((e is IOException or UnauthorizedAccessException) && attempt < attempts)
            {
                Thread.Sleep(500);
            }
        }
    }

    private static void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
        }
    }

    /// <summary>Passes writes on to <paramref name="inner"/>, telling how many bytes each one had (for progress and the stall timeout).</summary>
    private sealed class CountingStream(Stream inner, Action<int> written) : Stream
    {
        public override bool CanRead => false;

        public override bool CanSeek => false;

        public override bool CanWrite => true;

        public override long Length => inner.Length;

        public override long Position
        {
            get => inner.Position;
            set => throw new NotSupportedException();
        }

        public override void Flush() => inner.Flush();

        public override Task FlushAsync(CancellationToken cancellationToken) => inner.FlushAsync(cancellationToken);

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count)
        {
            inner.Write(buffer, offset, count);
            written(count);
        }

        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            await inner.WriteAsync(buffer, cancellationToken).ConfigureAwait(false);
            written(buffer.Length);
        }

        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
            => WriteAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();
    }
}
