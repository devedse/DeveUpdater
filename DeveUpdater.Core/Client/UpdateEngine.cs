using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.ExceptionServices;
using DeveUpdater.Core.IO;
using DeveUpdater.Core.Index;
using Microsoft.Win32.SafeHandles;

namespace DeveUpdater.Core.Client;

/// <summary>How the install folder compares with the server's current build.</summary>
public enum InstallStatus
{
    /// <summary>Nothing installed yet.</summary>
    NotInstalled,

    /// <summary>The current build is installed and every file is as it was installed.</summary>
    UpToDate,

    /// <summary>The server has another build.</summary>
    UpdateAvailable,

    /// <summary>The current build is installed, but files were changed or deleted since.</summary>
    NeedsRepair,

    /// <summary>The server has no build of this app yet.</summary>
    NoBuild,
}

/// <param name="InstalledFingerprint">The installed build, or null.</param>
public sealed record UpdateCheck(InstallStatus Status, AppInfo App, string? InstalledFingerprint);

/// <summary>The steps of an update, in order.</summary>
public enum UpdateStage
{
    Checking,
    Scanning,
    Downloading,
    Building,
    Installing,
}

/// <summary>Progress of the current step: <paramref name="Done"/> of <paramref name="Total"/> (bytes, or files while installing).</summary>
/// <param name="Text">What is happening, in words: "Looking at your files", "Downloading Game.pak".</param>
public readonly record struct UpdateProgress(UpdateStage Stage, long Done, long Total, string Text)
{
    public double Fraction => Total > 0 ? Math.Clamp((double)Done / Total, 0, 1) : 0;

    /// <summary>
    /// While <see cref="UpdateStage.Downloading"/>: how far building the new files from the player's own files is, which
    /// runs at the same time (bytes; <see cref="BuildTotal"/> is 0 when nothing comes from the player's files).
    /// </summary>
    public long BuildDone { get; init; }

    public long BuildTotal { get; init; }

    public double BuildFraction => BuildTotal > 0 ? Math.Clamp((double)BuildDone / BuildTotal, 0, 1) : 1;

    /// <summary>Everything this report is about is done (the last report of a step is never left out).</summary>
    public bool Finished => Done >= Total && BuildDone >= BuildTotal;
}

/// <summary>What is wrong with an installed file.</summary>
public enum VerifyProblemKind
{
    Missing,
    WrongSize,

    /// <summary>The right size, other content.</summary>
    Damaged,
}

/// <param name="Size">The size it should have.</param>
/// <param name="ActualSize">The size it has (0 when missing).</param>
public sealed record VerifyProblem(string Path, VerifyProblemKind Kind, long Size, long ActualSize);

/// <summary>The result of <see cref="UpdateEngine.VerifyAsync"/>.</summary>
/// <param name="Fingerprint">The installed build, or null when nothing is installed.</param>
/// <param name="Extra">Files in the folder the downloader did not install (saves, logs, mods, or leftovers); never deleted.</param>
public sealed record VerifyResult(string? Fingerprint, int FilesChecked, long BytesChecked, IReadOnlyList<VerifyProblem> Problems, IReadOnlyList<string> Extra)
{
    public bool AllGood => Fingerprint != null && Problems.Count == 0;

    /// <summary>Extra files that Unreal would load as content (.pak, .ucas, .utoc): an old one brings old content back.</summary>
    public IEnumerable<string> ExtraContainers => Extra.Where(p => p.EndsWith(".pak", StringComparison.OrdinalIgnoreCase) || p.EndsWith(".ucas", StringComparison.OrdinalIgnoreCase) || p.EndsWith(".utoc", StringComparison.OrdinalIgnoreCase));
}

/// <summary>A file the update has to replace or delete is open in another program (usually the game itself).</summary>
public sealed class FileInUseException(string path, Exception inner)
    : UpdateException($"{path} is in use, probably because the game is still running. Close it and try again; everything downloaded so far is kept.", inner)
{
    public string Path { get; } = path;
}

public sealed record UpdateEngineOptions
{
    /// <summary>The server's address, e.g. https://updates.example.com/.</summary>
    public required Uri Server { get; init; }

    public required string App { get; init; }

    /// <summary>The server's public key (SubjectPublicKeyInfo): only builds signed with it are installed.</summary>
    public required byte[] PublicKey { get; init; }

    public required string InstallDirectory { get; init; }

    public string ClientVersion { get; init; } = "1.0.0";

    /// <summary>
    /// The system to install the app's build for (see <see cref="Platforms"/>): this PC's by default. The server gives
    /// the build for it, or the closest one that runs on it.
    /// </summary>
    public string? Platform { get; init; } = Platforms.Current;

    /// <summary>Threads for looking at files and copying blocks (default: all cores).</summary>
    public int Threads { get; init; }

    /// <summary>Downloads running at the same time.</summary>
    public int ParallelDownloads { get; init; } = 8;

    /// <summary>The largest part of a file asked for in one request.</summary>
    public int MaxRangeBytes { get; init; } = 16 << 20;

    /// <summary>The HTTP handler (tests use the test server's); default: a normal one.</summary>
    public HttpMessageHandler? Handler { get; init; }

    /// <summary>Dampf's ticket, sent with every request (the server shows nothing about a game without it).</summary>
    public string? Ticket { get; init; }

    /// <summary>Let the server send files that shrink noticeably (an .exe, DLLs) compressed.</summary>
    public bool Compression { get; init; } = true;

    /// <summary>
    /// When <see cref="UpdateEngine.CheckAsync"/> finds that an update (or repair) is needed, start fetching the build's
    /// file list right away, for the update that follows on the same engine.
    /// </summary>
    public bool PrefetchIndex { get; init; }
}

/// <summary>
/// Installs and updates one app in one folder: checks the server, plans the update from what the player already has,
/// downloads only the missing blocks, builds the new files next to the old ones, and swaps them in.
/// </summary>
/// <remarks>
/// <para><b>Folders.</b> Everything the downloader keeps is in the install folder, in .deveupdater:</para>
/// <code>
/// {install}/
///   Game.exe, Game/…          the build
///   .deveupdater/
///     installed.json          what was installed (see InstallState)
///     staging/                the new and changed files while they are being built
///     interrupted/            staged files of an interrupted update that the next build has no use for as they are
///                             (another size): searched for blocks, then deleted
///     target.index            the build being installed, and swap.json while files are being moved
///     lock                    held while a downloader changes the folder, so that two cannot do so at once
/// </code>
/// <para><b>Steps.</b> <see cref="CheckAsync"/> (one small request) → <see cref="PrepareAsync"/> (file list, look at
/// the player's files, plan) → <see cref="ApplyAsync"/>: download, build, check, install. Every block is checked
/// against its hash as it is written, whether it was downloaded or copied from the player's own files; a copied block
/// that does not match (the file changed meanwhile) is downloaded instead.</para>
/// <para><b>Installing</b> only starts when every new file is complete and written through to the disk. Files of the
/// old build that the new one no longer has are deleted (first, so that none is in the way of a new folder), the new
/// files are renamed into place (the same disk, so it is instant), and the new state is written. A list of these steps
/// is written first, so an install that is interrupted is finished at the next start.</para>
/// <para><b>Stopped and started again</b>, an update finishes the staged files where they are: the blocks they already
/// have are kept, so trying again downloads nothing twice and needs no more disk space. A new build on the server
/// during the download makes the server answer "gone": <see cref="UpdateAsync"/> then starts over against the new build
/// in the same way.</para>
/// </remarks>
public sealed class UpdateEngine : IDisposable
{
    private readonly UpdateEngineOptions _options;
    private readonly ServerClient _server;
    private UpdatePlan? _built;
    private FileStream? _lock;

    public UpdateEngine(UpdateEngineOptions options)
    {
        _options = options;
        InstallDirectory = Path.GetFullPath(options.InstallDirectory);
        _server = new ServerClient(options.Server, options.App, options.ClientVersion, options.Handler, options.Platform, options.Ticket);
    }

    public string InstallDirectory { get; }

    public string StateDirectory => Path.Combine(InstallDirectory, ".deveupdater");

    internal string InstalledPath => Path.Combine(StateDirectory, "installed.json");

    internal string StagingDirectory => Path.Combine(StateDirectory, "staging");

    internal string InterruptedDirectory => Path.Combine(StateDirectory, "interrupted");

    private string JournalPath => Path.Combine(StateDirectory, "swap.json");

    private string TargetIndexPath => Path.Combine(StateDirectory, "target.index");

    private string LockPath => Path.Combine(StateDirectory, "lock");

    private int Threads => _options.Threads > 0 ? _options.Threads : Environment.ProcessorCount;

    public ServerClient Server => _server;

    /// <summary>What is installed (empty when nothing is).</summary>
    public InstallState State => InstallState.Load(InstalledPath);

    /// <summary>Asks the server for the current build and compares it with what is installed (no file is read).</summary>
    public async Task<UpdateCheck> CheckAsync(CancellationToken token = default)
    {
        FinishInterruptedInstall();
        var app = await _server.GetAppAsync(token).ConfigureAwait(false);
        var state = State;
        if (app.Fingerprint == null)
        {
            return new UpdateCheck(InstallStatus.NoBuild, app, state.Fingerprint);
        }

        // A build that is about to be replaced (a new one is being uploaded) is not installed: nothing to fetch yet.
        if (state.Fingerprint == null)
        {
            if (!app.NewBuildComing)
            {
                Prefetch(app.Fingerprint);
            }

            return new UpdateCheck(InstallStatus.NotInstalled, app, null);
        }

        if (state.Fingerprint != app.Fingerprint)
        {
            if (!app.NewBuildComing)
            {
                Prefetch(app.Fingerprint);
            }

            return new UpdateCheck(InstallStatus.UpdateAvailable, app, state.Fingerprint);
        }

        var keep = IgnoreList.Parse(app.Ignore);
        bool intact = state.Files.Where(f => !keep.IsIgnored(f.Path)).All(f => UpdatePlanner.StillAsInstalled(f, BuildPaths.Combine(InstallDirectory, f.Path)));
        if (!intact && !app.NewBuildComing)
        {
            Prefetch(app.Fingerprint);
        }

        return new UpdateCheck(intact ? InstallStatus.UpToDate : InstallStatus.NeedsRepair, app, state.Fingerprint);
    }

    /// <summary>The build's file list, being fetched since a check found that an update (or repair) needs it.</summary>
    private (string Fingerprint, Task<(byte[] Index, byte[] Signature)> Download)? _prefetched;

    /// <summary>
    /// Starts fetching the file list of <paramref name="fingerprint"/> right after a check that needs it: the update
    /// that usually follows (on this engine) then does not wait for it. A failure only means it is fetched again.
    /// </summary>
    private void Prefetch(string fingerprint)
    {
        if (!_options.PrefetchIndex || _prefetched?.Fingerprint == fingerprint)
        {
            return;
        }

        var download = _server.GetIndexAsync(fingerprint, CancellationToken.None);
        _ = download.ContinueWith(t => t.Exception, CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);
        _prefetched = (fingerprint, download);
    }

    /// <summary>The file list of <paramref name="fingerprint"/>: the one a check already started fetching, or a new request.</summary>
    private async Task<(byte[] Index, byte[] Signature)> GetIndexAsync(string fingerprint, CancellationToken token)
    {
        if (_prefetched is { } early && early.Fingerprint == fingerprint)
        {
            _prefetched = null;
            try
            {
                return await early.Download.WaitAsync(token).ConfigureAwait(false);
            }
            catch (Exception e) when (e is not OperationCanceledException || !token.IsCancellationRequested)
            {
                // Fetched again below.
            }
        }

        return await _server.GetIndexAsync(fingerprint, token).ConfigureAwait(false);
    }

    /// <summary>
    /// Gets the current build's file list (checking its signature), looks at the player's files, and plans the update.
    /// </summary>
    /// <param name="checkAllFiles">Read every file instead of trusting files whose size and time are unchanged.</param>
    /// <exception cref="UpdateException">The server could not be asked, or its file list is not signed by its key.</exception>
    /// <param name="dryRun">
    /// Only work out what an update would do: nothing in the install folder is touched (an interrupted install is not
    /// finished, nothing is moved), and the plan cannot be applied. See <see cref="Differences(UpdatePlan)"/>.
    /// </param>
    public async Task<UpdatePlan> PrepareAsync(bool checkAllFiles = false, IProgress<UpdateProgress>? progress = null, CancellationToken token = default, bool dryRun = false)
    {
        if (!dryRun)
        {
            FinishInterruptedInstall();
        }

        progress?.Report(new UpdateProgress(UpdateStage.Checking, 0, 0, "Asking the server for the newest build"));
        var app = await _server.GetAppAsync(token).ConfigureAwait(false);
        if (app.Fingerprint == null)
        {
            throw new UpdateException($"The server has no build of {app.DisplayName} yet.");
        }

        var (bytes, signature) = await GetIndexAsync(app.Fingerprint, token).ConfigureAwait(false);
        if (!BuildSigner.Verify(_options.PublicKey, bytes, signature))
        {
            throw new UpdateException("The file list from the server is not signed by the server this downloader belongs to, so it was not used. Nothing was changed.");
        }

        BuildIndex index;
        try
        {
            index = BuildIndex.Parse(bytes);
        }
        catch (InvalidDataException e)
        {
            throw new UpdateException("The file list from the server could not be read: " + e.Message, e);
        }

        if (index.Fingerprint != app.Fingerprint)
        {
            throw new UpdateException("The file list from the server does not belong to the build it announced. Try again.");
        }

        // What an earlier, interrupted run had built is used: staged files the build has with the same size are
        // finished in place, the others are searched for blocks like the player's other files.
        if (!dryRun)
        {
            TakeLock();
            if (OperatingSystem.IsWindows())
            {
                File.SetAttributes(StateDirectory, File.GetAttributes(StateDirectory) | FileAttributes.Hidden);
            }

            string aside = Path.Combine(InterruptedDirectory, DateTime.UtcNow.Ticks.ToString(System.Globalization.CultureInfo.InvariantCulture));
            foreach (var file in StagedFilesToSetAside(index))
            {
                string to = Path.Combine(aside, Path.GetRelativePath(StagingDirectory, file));
                Directory.CreateDirectory(Path.GetDirectoryName(to)!);
                File.Move(file, to);
            }

            _built = null;
        }

        // A dry run moves nothing: the staged files a real run would set aside are searched where they are.
        var extra = FilesIn(InterruptedDirectory).Concat(dryRun ? StagedFilesToSetAside(index) : []).ToList();
        var state = State;
        var scanProgress = Throttle(progress);
        var keep = IgnoreList.Parse(app.Ignore);
        var plan = await Task.Run(
            () => UpdatePlanner.Plan(index, bytes, signature, InstallDirectory, state, extra, checkAllFiles, Threads, (done, total) => scanProgress(new UpdateProgress(UpdateStage.Scanning, done, total, "Looking at the files you already have")), token, keep.IsIgnored, staging: StagingDirectory),
            token).ConfigureAwait(false);
        plan.IsDryRun = dryRun;
        return plan;
    }

    /// <summary>
    /// The staged files of an interrupted run that cannot be finished in place for <paramref name="index"/>: files the
    /// build does not have, or has with another size. They are moved to the interrupted folder and searched for blocks.
    /// </summary>
    private List<string> StagedFilesToSetAside(BuildIndex index)
    {
        bool FitsInPlace(string file)
        {
            string path = BuildPaths.Relative(StagingDirectory, file);
            return BuildPaths.IsValid(path, out _) && index.Find(path) is { } wanted && wanted.Size == new FileInfo(file).Length;
        }

        return FilesIn(StagingDirectory).Where(file => !FitsInPlace(file)).ToList();
    }

    private static IEnumerable<string> FilesIn(string directory)
        => Directory.Exists(directory) ? Directory.EnumerateFiles(directory, "*", new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = 0 }) : [];

    /// <summary>The plan as a per-file report: what is new, changed, unchanged or deleted, and how much each needs to download.</summary>
    public List<FileDifference> Differences(UpdatePlan plan)
        => Core.Differences.Of(
            plan,
            path => File.Exists(BuildPaths.Combine(InstallDirectory, path)),
            plan.Deletes.Select(path => (path, new FileInfo(BuildPaths.Combine(InstallDirectory, path)) is { Exists: true } f ? f.Length : 0L)));

    /// <summary>
    /// Reads every installed file and compares it with the installed build, without changing anything and without
    /// the server (the hashes are in the install state). Also lists the files in the folder that the downloader did
    /// not install, pointing out Unreal containers among them (Unreal loads every .pak it finds, so a stray one brings
    /// old content back).
    /// </summary>
    public async Task<VerifyResult> VerifyAsync(IProgress<UpdateProgress>? progress = null, CancellationToken token = default)
    {
        var state = State;
        int blockSize = state.BlockSize > 0 ? state.BlockSize : BuildIndex.DefaultBlockSize;
        long total = state.Files.Sum(f => f.Size), done = 0;
        var report = Throttle(progress);
        var problems = new System.Collections.Concurrent.ConcurrentBag<VerifyProblem>();
        await Task.Run(
            () => Parallel.ForEach(state.Files.OrderByDescending(f => f.Size), new ParallelOptions { MaxDegreeOfParallelism = Threads, CancellationToken = token }, file =>
            {
                string full = BuildPaths.Combine(InstallDirectory, file.Path);
                var info = new FileInfo(full);
                if (!info.Exists)
                {
                    problems.Add(new VerifyProblem(file.Path, VerifyProblemKind.Missing, file.Size, 0));
                }
                else if (info.Length != file.Size)
                {
                    problems.Add(new VerifyProblem(file.Path, VerifyProblemKind.WrongSize, file.Size, info.Length));
                }
                else if (HashOfFile(full, file.Size, blockSize, n => report(new UpdateProgress(UpdateStage.Scanning, Interlocked.Add(ref done, n), total, "Checking every installed file")), token) != file.Hash)
                {
                    problems.Add(new VerifyProblem(file.Path, VerifyProblemKind.Damaged, file.Size, info.Length));
                }
                else
                {
                    return;
                }

                // A missing file or one of the wrong size is not read; a damaged one was counted while it was read.
                if (!info.Exists || info.Length != file.Size)
                {
                    Interlocked.Add(ref done, file.Size);
                }
            }),
            token).ConfigureAwait(false);

        var installed = state.Files.Select(f => f.Path).ToHashSet(UpdatePlanner.IgnoresCase(InstallDirectory) ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        var extra = Directory.Exists(InstallDirectory)
            ? Directory.EnumerateFiles(InstallDirectory, "*", new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = 0 })
                .Select(f => BuildPaths.Relative(InstallDirectory, f))
                .Where(p => !BuildPaths.IsStateFolder(p) && !installed.Contains(p))
                .OrderBy(p => p, BuildPaths.Comparer)
                .ToList()
            : [];
        return new VerifyResult(state.Fingerprint, state.Files.Count, total, problems.OrderBy(p => p.Path, BuildPaths.Comparer).ToList(), extra);
    }

    /// <summary>A file's hash as the build index defines it (BLAKE3 of its size and the strong hash of every block).</summary>
    private static string HashOfFile(string path, long size, int blockSize, Action<long> progress, CancellationToken token)
    {
        int chunk = Math.Max(1, (4 << 20) / blockSize) * blockSize;
        var blocks = new List<BlockHash>((int)((size + blockSize - 1) / blockSize));
        var buffer = new byte[chunk];
        using var handle = File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        for (long offset = 0; offset < size; offset += chunk)
        {
            token.ThrowIfCancellationRequested();
            int length = (int)Math.Min(chunk, size - offset);
            int read = 0;
            while (read < length)
            {
                int n = RandomAccess.Read(handle, buffer.AsSpan(read, length - read), offset + read);
                if (n <= 0)
                {
                    return string.Empty; // shorter than it said: damaged
                }

                read += n;
            }

            for (int b = 0; b * blockSize < length; b++)
            {
                blocks.Add(new BlockHash(0, BlockHash.StrongOf(buffer.AsSpan(b * blockSize, Math.Min(blockSize, length - (b * blockSize))))));
            }

            progress(length);
        }

        return Convert.ToHexStringLower(IndexedFile.HashOf(size, blocks));
    }

    /// <summary>
    /// Carries out <paramref name="plan"/>: downloads and builds the new files, then installs them. When only the
    /// install failed (a file in use), calling it again with the same plan only retries the install.
    /// </summary>
    /// <exception cref="BuildChangedException">The server published a newer build meanwhile: prepare again.</exception>
    /// <exception cref="FileInUseException">A file to replace is in use (the game is running).</exception>
    /// <exception cref="UpdateException">Another downloader is updating the folder.</exception>
    public async Task ApplyAsync(UpdatePlan plan, IProgress<UpdateProgress>? progress = null, CancellationToken token = default)
    {
        if (plan.IsDryRun)
        {
            throw new InvalidOperationException("A dry-run plan only shows what would happen; prepare again without dryRun to update.");
        }

        TakeLock();
        var session = new SessionReporter(_server, plan, _options.ClientVersion, Platforms.Current);
        try
        {
            if (!ReferenceEquals(_built, plan))
            {
                await BuildAsync(plan, Throttle(progress), session, token).ConfigureAwait(false);
                _built = plan;
            }

            session.Set("installing");
            progress?.Report(new UpdateProgress(UpdateStage.Installing, 0, plan.Files.Count, "Putting the new files in place"));
            var installing = Throttle(progress);
            Install(plan, (done, total) => installing(new UpdateProgress(UpdateStage.Installing, done, total, "Putting the new files in place")), token);
            _built = null;
            ReleaseLock();
            progress?.Report(new UpdateProgress(UpdateStage.Installing, plan.Files.Count, plan.Files.Count, "Done"));
            await session.FinishAsync("done", null).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            await session.FinishAsync("cancelled", null).ConfigureAwait(false);
            throw;
        }
        catch (Exception e) when (e is UpdateException or IOException or UnauthorizedAccessException)
        {
            await session.FinishAsync("failed", e.Message).ConfigureAwait(false);
            throw;
        }
    }

    /// <summary>
    /// Prepares and applies an update, starting over (at most a few times) when the server publishes a newer build
    /// meanwhile. Returns the plan that was installed.
    /// </summary>
    public async Task<UpdatePlan> UpdateAsync(bool checkAllFiles = false, IProgress<UpdateProgress>? progress = null, CancellationToken token = default)
    {
        for (int attempt = 0; ; attempt++)
        {
            var plan = await PrepareAsync(checkAllFiles, progress, token).ConfigureAwait(false);
            try
            {
                await ApplyAsync(plan, progress, token).ConfigureAwait(false);
                return plan;
            }
            catch (BuildChangedException) when (attempt < 5)
            {
                progress?.Report(new UpdateProgress(UpdateStage.Checking, 0, 0, "A newer build was published meanwhile; starting over with it (nothing downloaded so far is lost)"));
            }
        }
    }

    /// <summary>
    /// Starts the installed program (see <see cref="BuildIndex.Launch"/>), or returns null when the build names none. A
    /// Windows build on Linux (installed because the game has no Linux build) is started with Wine when it is there.
    /// </summary>
    /// <exception cref="UpdateException">A Windows program on Linux without Wine (the message says what to do).</exception>
    public Process? Launch()
    {
        var state = State;
        if (state.Launch == null)
        {
            return null;
        }

        string program = BuildPaths.Combine(InstallDirectory, state.Launch);
        string folder = Path.GetDirectoryName(program)!, arguments = state.Arguments ?? string.Empty;
        if (!OperatingSystem.IsWindows() && program.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
        {
            string wine = FindProgram("wine") ?? FindProgram("wine64")
                ?? throw new UpdateException($"{Path.GetFileName(program)} is a Windows program. Install Wine to start it from here, or add it to Steam as a non-Steam game and choose Proton. It is in {folder}.");
            return Process.Start(new ProcessStartInfo(wine) { WorkingDirectory = folder, UseShellExecute = false, Arguments = $"\"{program}\" {arguments}".TrimEnd() });
        }

        return Process.Start(new ProcessStartInfo(program) { WorkingDirectory = folder, UseShellExecute = false, Arguments = arguments });
    }

    /// <summary>The full path of a program on the PATH, or null.</summary>
    private static string? FindProgram(string name)
        => (Environment.GetEnvironmentVariable("PATH") ?? string.Empty).Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)
            .Select(dir => Path.Combine(dir, name)).FirstOrDefault(File.Exists);

    // ---------------------------------------------------------------- building

    private async Task BuildAsync(UpdatePlan plan, Action<UpdateProgress> progress, SessionReporter session, CancellationToken token)
    {
        Directory.CreateDirectory(StagingDirectory);

        // Staged files left by an interrupted run (with the right size) are finished where they are: they take no more space.
        CheckFreeSpace(plan.Files.Where(f => new FileInfo(BuildPaths.Combine(StagingDirectory, f.File.Path)) is not { Exists: true } staged || staged.Length != f.File.Size).Sum(f => f.File.Size));
        using var handles = StagedFiles.Create(plan, StagingDirectory, keepExisting: true);

        // Each new file is written through to the disk as soon as it is complete, by one worker on the side, so that
        // little is left to wait for at the end (see StagedFiles.FlushToDisk).
        var flushed = new bool[plan.Files.Count];
        var complete = System.Threading.Channels.Channel.CreateUnbounded<int>();
        handles.WhenComplete(plan, file => complete.Writer.TryWrite(file));
        var flusher = Task.Run(async () =>
        {
            await foreach (int file in complete.Reader.ReadAllAsync().ConfigureAwait(false))
            {
                RandomAccess.FlushToDisk(handles[file]);
                flushed[file] = true;
            }
        });
        try
        {
            await BuildFilesAsync(plan, progress, session, handles, token).ConfigureAwait(false);
        }
        finally
        {
            complete.Writer.TryComplete();
            await flusher.ContinueWith(_ => { }, CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default).ConfigureAwait(false);
        }

        await flusher.ConfigureAwait(false); // its error, if writing to the disk failed
        handles.FlushToDisk(file => flushed[file]);
    }

    /// <summary>Downloads and copies the blocks of the new files into the staged files (see <see cref="BuildAsync"/>).</summary>
    private async Task BuildFilesAsync(UpdatePlan plan, Action<UpdateProgress> progress, SessionReporter session, StagedFiles handles, CancellationToken token)
    {
        int blockSize = plan.Index.BlockSize;

        // 1 and 2 at the same time: download what nobody has, and copy what the player already has into the new files.
        // They write different blocks, so neither waits for the other; the update takes as long as the slower one.
        long downloadTotal = plan.DownloadBytes, downloaded = 0, buildTotal = plan.LocalBytes, built = 0;
        bool downloading = downloadTotal > 0;
        string text = downloading && buildTotal > 0 ? $"Downloading {Format.Bytes(downloadTotal)} and building {Format.Bytes(buildTotal)} from the files you have"
            : downloading ? "Downloading the parts you do not have yet" : "Building the new files from the ones you have";
        void Report() => progress(downloading
            ? new UpdateProgress(UpdateStage.Downloading, Interlocked.Read(ref downloaded), downloadTotal, text) { BuildDone = Interlocked.Read(ref built), BuildTotal = buildTotal }
            : new UpdateProgress(UpdateStage.Building, Interlocked.Read(ref built), buildTotal, text));
        session.Set(downloading ? "downloading" : "building");
        Report();
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(token);
        var download = DownloadAsync(plan, BlockAssembly.Ranges(plan, BlockAssembly.BlocksOf(plan, BlockSourceKind.Download), _options.MaxRangeBytes), handles, n =>
        {
            session.AddDownloaded(n);
            Interlocked.Add(ref downloaded, n);
            Report();
        }, stop.Token);

        // A core is left for the downloads (checking and unpacking what arrives) while they run.
        int copyThreads = downloading ? Math.Max(1, Threads - 1) : Threads;
        var build = Task.Run(() => BlockAssembly.CopyLocalBlocks(plan, handles, copyThreads, n =>
        {
            Interlocked.Add(ref built, n);
            Report();
        }, stop.Token), stop.Token);

        // When one fails (a newer build on the server, the player cancels), the other is stopped too, and both are
        // waited for (they write into the staged files). The error is the one that started it, not the stop it caused.
        var first = await Task.WhenAny(download, build).ConfigureAwait(false);
        if (!first.IsCompletedSuccessfully)
        {
            await stop.CancelAsync().ConfigureAwait(false);
        }

        try
        {
            await Task.WhenAll(download, build).ConfigureAwait(false);
        }
        catch when (first.IsFaulted)
        {
            ExceptionDispatchInfo.Capture(first.Exception!.InnerExceptions[0]).Throw();
        }

        var failed = build.Result;
        session.Set("building");
        if (failed.Count > 0)
        {
            long extra = failed.Sum(f => (long)plan.Files[f.File].File.BlockLength(f.Block, blockSize));
            long again = 0;
            session.Set("downloading");
            await DownloadAsync(plan, BlockAssembly.Ranges(plan, failed, _options.MaxRangeBytes), handles, n =>
            {
                session.AddDownloaded(n);
                progress(new UpdateProgress(UpdateStage.Downloading, Interlocked.Add(ref again, n), extra, "Downloading parts that changed on your disk meanwhile"));
            }, token).ConfigureAwait(false);
        }

        // 3. Blocks that occur more than once: copy them from where they were downloaded.
        BlockAssembly.CopyRepeatedBlocks(plan, handles);
    }

    private async Task DownloadAsync(UpdatePlan plan, List<(int File, int First, int Count)> ranges, StagedFiles handles, Action<long> progress, CancellationToken token)
    {
        try
        {
            await Parallel.ForEachAsync(ranges, new ParallelOptions { MaxDegreeOfParallelism = _options.ParallelDownloads, CancellationToken = token }, async (range, ct) =>
                await DownloadRangeAsync(plan, range, handles, progress, ct).ConfigureAwait(false)).ConfigureAwait(false);
        }
        catch (AggregateException e) when (e.InnerExceptions.Count > 0)
        {
            ExceptionDispatchInfo.Capture(e.InnerExceptions.OfType<BuildChangedException>().FirstOrDefault() ?? e.InnerExceptions[0]).Throw();
        }
    }

    /// <summary>
    /// Downloads blocks <paramref name="range"/> of a file with one Range request, checks each block's hash and writes
    /// it to the staging file. A broken connection or a damaged block is retried (from the block where it stopped).
    /// </summary>
    private async Task DownloadRangeAsync(UpdatePlan plan, (int File, int First, int Count) range, StagedFiles handles, Action<long> progress, CancellationToken token)
    {
        var target = handles[range.File];
        var file = plan.Files[range.File].File;
        int blockSize = plan.Index.BlockSize;
        int next = range.First, end = range.First + range.Count;
        byte[] buffer = new byte[blockSize];
        for (int attempt = 1; next < end; attempt++)
        {
            try
            {
                long from = (long)next * blockSize, to = Math.Min(file.Size, (long)end * blockSize) - 1;
                using var response = await _server.GetRangeAsync(plan.Fingerprint, file.Path, from, to, token, _options.Compression).ConfigureAwait(false);
                var stream = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
                if (ServerClient.IsCompressed(response))
                {
                    stream = Uploading.BlockCompression.Decompress(stream);
                }

                await using var streamScope = stream.ConfigureAwait(false);
                using var stall = CancellationTokenSource.CreateLinkedTokenSource(token);
                while (next < end)
                {
                    int length = file.BlockLength(next, blockSize);
                    await ReadExactlyAsync(stream, buffer.AsMemory(0, length), stall, token).ConfigureAwait(false);
                    if (BlockHash.StrongOf(buffer.AsSpan(0, length)) != file.Blocks[next].Strong)
                    {
                        throw new UpdateException($"A part of {file.Path} arrived damaged.");
                    }

                    await RandomAccess.WriteAsync(target, buffer.AsMemory(0, length), (long)next * blockSize, token).ConfigureAwait(false);
                    handles.BlockReady(range.File, next);
                    progress(length);
                    next++;
                    attempt = 0;
                }
            }
            catch (Exception e) when (e is UpdateException and not BuildChangedException || e is InvalidDataException || ServerClient.IsNetworkProblem(e, token))
            {
                if (attempt >= 5)
                {
                    throw e as UpdateException ?? new UpdateException($"Downloading {file.Path} failed: {ServerClient.Reason(e)}", e);
                }

                await Task.Delay(TimeSpan.FromSeconds(attempt), token).ConfigureAwait(false);
            }
        }
    }

    private async Task ReadExactlyAsync(Stream stream, Memory<byte> buffer, CancellationTokenSource stall, CancellationToken token)
    {
        int total = 0;
        while (total < buffer.Length)
        {
            stall.CancelAfter(_server.StallTimeout);
            int n;
            try
            {
                n = await stream.ReadAsync(buffer[total..], stall.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!token.IsCancellationRequested)
            {
                throw new UpdateException($"The download stopped: nothing arrived for {Format.Duration(_server.StallTimeout)}.");
            }

            if (n == 0)
            {
                throw new UpdateException("The server closed the connection before the download was complete.");
            }

            total += n;
        }
    }

    private void CheckFreeSpace(long needed)
    {
        long free;
        try
        {
            free = new DriveInfo(StagingDirectory).AvailableFreeSpace;
        }
        catch (Exception e) when (e is IOException or ArgumentException or UnauthorizedAccessException)
        {
            return; // cannot tell: writing will say so if the disk is full
        }

        const long Margin = 64 << 20;
        if (free < needed + Margin)
        {
            throw new UpdateException($"Not enough free disk space in {InstallDirectory}: the new files need {Format.Bytes(needed)} while they are being built, and {Format.Bytes(free)} is free.");
        }
    }

    // ---------------------------------------------------------------- installing

    /// <param name="progress">How far it is: the first half is looking whether files are in use, the second moving the new ones.</param>
    /// <param name="token">Stops it while nothing was changed yet; once files are being moved, it is finished.</param>
    private void Install(UpdatePlan plan, Action<long, long> progress, CancellationToken token)
    {
        // Nothing is changed while the game still has one of the files open (Windows refuses to replace those).
        var touched = plan.Files.Select(f => f.File.Path).Concat(plan.Deletes).ToList();
        for (int i = 0; i < touched.Count; i++)
        {
            token.ThrowIfCancellationRequested();
            progress(i / 2, touched.Count);
            string path = touched[i];
            string full = BuildPaths.Combine(InstallDirectory, path);
            if (File.Exists(full))
            {
                try
                {
                    using var _ = File.Open(full, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
                }
                catch (IOException e)
                {
                    throw new FileInUseException(path, e);
                }
            }
        }

        // Tried again after a file was in use half-way: the install that was started is finished (its list knows which
        // files were moved already).
        if (ReadJournal() is { } started && started.Journal.Fingerprint == plan.Fingerprint)
        {
            FinishSwap(started.Journal, started.Index, Moved);
            return;
        }

        var moves = plan.Files.Select(f => f.File.Path).ToList();
        var journal = new SwapJournal
        {
            Fingerprint = plan.Fingerprint,
            Moves = moves,
            Times = moves.Select(path => new FileInfo(BuildPaths.Combine(StagingDirectory, path)) is { Exists: true } staged ? staged.LastWriteTimeUtc.Ticks : 0).ToList(),
            Deletes = plan.Deletes.ToList(),
        };
        AtomicFile.Write(TargetIndexPath, plan.IndexBytes);
        AtomicFile.Write(JournalPath, System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(journal, DeveUpdaterJson.Default.SwapJournal));
        FinishSwap(journal, plan.Index, Moved);

        void Moved(int done, int total) => progress((total + done) / 2, total);
    }

    /// <summary>
    /// Finishes an install that was interrupted while files were being moved (see <see cref="SwapJournal"/>). A list
    /// that cannot be read is dropped: the next update then simply looks at the files.
    /// </summary>
    /// <exception cref="FileInUseException">A file to replace is in use. The list stays, so the install is finished the next time.</exception>
    /// <exception cref="UpdateException">Another downloader is updating the folder.</exception>
    public void FinishInterruptedInstall()
    {
        if (!File.Exists(JournalPath))
        {
            return;
        }

        bool alreadyHeld = _lock != null;
        TakeLock();
        try
        {
            if (ReadJournal() is { } started)
            {
                FinishSwap(started.Journal, started.Index);
            }
            else
            {
                File.Delete(JournalPath);
            }
        }
        finally
        {
            if (!alreadyHeld)
            {
                ReleaseLock();
            }
        }
    }

    /// <summary>The install that was started, or null when there is none or its list or file list cannot be read.</summary>
    private (SwapJournal Journal, BuildIndex Index)? ReadJournal()
    {
        if (!File.Exists(JournalPath))
        {
            return null;
        }

        try
        {
            var journal = System.Text.Json.JsonSerializer.Deserialize(File.ReadAllBytes(JournalPath), DeveUpdaterJson.Default.SwapJournal);
            var index = BuildIndex.Parse(File.ReadAllBytes(TargetIndexPath));
            return journal is { Moves: { } moves, Deletes: { } deletes } && index.Fingerprint == journal.Fingerprint && moves.Concat(deletes).All(p => BuildPaths.IsValid(p, out _))
                ? (journal, index)
                : null;
        }
        catch (Exception e) when (e is System.Text.Json.JsonException or InvalidDataException or FileNotFoundException or DirectoryNotFoundException)
        {
            return null;
        }
    }

    /// <summary>Called before each file is moved into place (tests use it to interrupt an install half-way).</summary>
    internal Action<string>? BeforeMove { get; set; }

    /// <summary>
    /// Carries out the list of an install: deletes the old build's files, moves the new ones into place and writes the
    /// new state. Can be repeated from the start after an interruption at any point.
    /// </summary>
    /// <exception cref="FileInUseException">A file could not be replaced or deleted; the list stays, to finish it later.</exception>
    /// <param name="progress">Told how many of the list's files are done.</param>
    private void FinishSwap(SwapJournal journal, BuildIndex index, Action<int, int>? progress = null)
    {
        int total = journal.Deletes.Count + journal.Moves.Count, done = 0;
        bool ignoresCase = UpdatePlanner.IgnoresCase(InstallDirectory);
        var newPaths = index.Files.Select(f => f.Path).ToHashSet(ignoresCase ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);

        // 1. The old build's files first, so that none is in the way of a new folder (a file that became a folder). A
        // path the new build has is never deleted: where case does not count, the old "Foo.pak" is the new "foo.pak".
        foreach (var path in journal.Deletes.Where(p => !newPaths.Contains(p)))
        {
            string full = BuildPaths.Combine(InstallDirectory, path);
            if (File.Exists(full))
            {
                Change(path, () => File.Delete(full));
            }

            RemoveEmptyParents(Path.GetDirectoryName(full)!);
            progress?.Invoke(++done, total);
        }

        // 2. The new files. One that is no longer staged was either moved before an interruption (then it still has the
        // staged file's time) or is gone; in that case what is there now is not trusted.
        var unsure = new HashSet<string>(StringComparer.Ordinal);
        for (int m = 0; m < journal.Moves.Count; m++)
        {
            string path = journal.Moves[m];
            BeforeMove?.Invoke(path);
            string from = BuildPaths.Combine(StagingDirectory, path), to = BuildPaths.Combine(InstallDirectory, path);
            if (File.Exists(from))
            {
                Change(path, () => MoveIntoPlace(from, to, ignoresCase));
            }
            else if (!(journal.Times is { } times && m < times.Count && times[m] != 0 && new FileInfo(to) is { Exists: true } moved && moved.LastWriteTimeUtc.Ticks == times[m]))
            {
                unsure.Add(path);
            }

            progress?.Invoke(++done, total);
        }

        if (!OperatingSystem.IsWindows())
        {
            foreach (var file in index.Files.Where(f => f.Executable))
            {
                string full = BuildPaths.Combine(InstallDirectory, file.Path);
                if (File.Exists(full))
                {
                    File.SetUnixFileMode(full, File.GetUnixFileMode(full) | UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute);
                }
            }
        }

        // 3. The new state. A file that is missing, or not known to be the new one, gets time 0: the next check then
        // says the game needs repair, and the next update reads the file instead of trusting it.
        var files = new List<InstalledFile>();
        foreach (var file in index.Files)
        {
            var info = new FileInfo(BuildPaths.Combine(InstallDirectory, file.Path));
            files.Add(info.Exists && !unsure.Contains(file.Path)
                ? new InstalledFile(file.Path, info.Length, info.LastWriteTimeUtc.Ticks, file.HashHex)
                : new InstalledFile(file.Path, file.Size, 0, file.HashHex));
        }

        new InstallState { Fingerprint = journal.Fingerprint, Files = files, Launch = index.Launch, Arguments = index.Arguments, BlockSize = index.BlockSize }.Save(InstalledPath);
        File.Delete(JournalPath);
        File.Delete(TargetIndexPath);
        DeleteQuietly(StagingDirectory);
        DeleteQuietly(InterruptedDirectory);
    }

    /// <summary>
    /// Deletes or moves one file of an install. When that fails, the install's list stays (the next start finishes it)
    /// and the player is told what is in the way: usually the game, which is still running.
    /// </summary>
    private void Change(string path, Action change)
    {
        try
        {
            change();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            throw InTheWay(path) is { } what
                ? new UpdateException($"{what}. It is not one of the game's files: move it out of {InstallDirectory} and try again.", e)
                : new FileInUseException(path, e);
        }
    }

    /// <summary>Moves a new file into place, replacing what is there.</summary>
    private static void MoveIntoPlace(string from, string to, bool ignoresCase)
    {
        if (Directory.Exists(to) && !Directory.EnumerateFiles(to, "*", new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = 0 }).Any())
        {
            Directory.Delete(to, recursive: true); // only empty folders where the new build has a file (a folder that became a file)
        }
        else if (ignoresCase && File.Exists(to))
        {
            File.Delete(to); // moved onto, it would keep its old name when only the case changed (Foo.pak → foo.pak)
        }

        Directory.CreateDirectory(Path.GetDirectoryName(to)!);
        File.Move(from, to, overwrite: true);
    }

    /// <summary>
    /// What of the player's is where the new build needs <paramref name="path"/>: a folder with files in it where a file
    /// goes, or a file where a folder goes. Null when nothing is in the way.
    /// </summary>
    private string? InTheWay(string path)
    {
        string[] parts = path.Split('/');
        for (int n = 1; n < parts.Length; n++)
        {
            string folder = string.Join('/', parts[..n]);
            if (File.Exists(BuildPaths.Combine(InstallDirectory, folder)))
            {
                return $"{folder} is a file, but the new build has a folder there";
            }
        }

        return Directory.Exists(BuildPaths.Combine(InstallDirectory, path)) ? $"{path} is a folder, but the new build has a file there" : null;
    }

    private void RemoveEmptyParents(string directory)
    {
        string root = InstallDirectory.TrimEnd(Path.DirectorySeparatorChar);
        try
        {
            while (directory.Length > root.Length && directory.StartsWith(root, StringComparison.Ordinal) && Directory.Exists(directory) && !Directory.EnumerateFileSystemEntries(directory).Any())
            {
                Directory.Delete(directory);
                directory = Path.GetDirectoryName(directory)!;
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // A folder that cannot be removed just stays.
        }
    }

    /// <summary>
    /// Takes the install folder's lock. A second downloader (another window, the command line) working on the same
    /// folder would move or overwrite this one's staged files, and an install could then record new files that are not
    /// there. Held from the first change to the folder until the install is done, or until this engine is disposed.
    /// </summary>
    /// <exception cref="UpdateException">Another downloader has it.</exception>
    private void TakeLock()
    {
        if (_lock != null)
        {
            return;
        }

        Directory.CreateDirectory(StateDirectory);
        try
        {
            // On Linux and macOS the lock is the system's lock on the open file, and the file stays: deleting it could
            // let one downloader lock the old file while the next one creates and locks a new one.
            _lock = new FileStream(LockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None, 1, OperatingSystem.IsWindows() ? FileOptions.DeleteOnClose : FileOptions.None);
        }
        catch (IOException e)
        {
            throw new UpdateException($"Another downloader is updating {InstallDirectory} right now. Let it finish, or close it, and try again.", e);
        }
    }

    private void ReleaseLock()
    {
        _lock?.Dispose();
        _lock = null;
    }

    private static void DeleteQuietly(string directory)
    {
        try
        {
            if (Directory.Exists(directory))
            {
                Directory.Delete(directory, recursive: true);
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
        }
    }

    /// <summary>Passes on at most ~10 progress reports a second, plus every change of step and every finished step.</summary>
    private static Action<UpdateProgress> Throttle(IProgress<UpdateProgress>? progress)
    {
        if (progress == null)
        {
            return _ => { };
        }

        var clock = Stopwatch.StartNew();
        long last = long.MinValue;
        UpdateStage? stage = null;
        bool done = false, buildDone = false;
        object gate = new();
        return p =>
        {
            lock (gate)
            {
                long now = clock.ElapsedMilliseconds;
                if (p.Stage != stage)
                {
                    (done, buildDone) = (false, false);
                }

                // The report in which a part (the download, or the building alongside it) completes always gets through.
                bool completes = (!done && p.Total > 0 && p.Done >= p.Total) || (!buildDone && p.BuildTotal > 0 && p.BuildDone >= p.BuildTotal);
                if (p.Stage == stage && now - last < 100 && !p.Finished && !completes)
                {
                    return;
                }

                stage = p.Stage;
                last = now;
                done |= p.Total > 0 && p.Done >= p.Total;
                buildDone |= p.BuildTotal > 0 && p.BuildDone >= p.BuildTotal;
            }

            progress.Report(p);
        };
    }

    public void Dispose()
    {
        ReleaseLock();
        _server.Dispose();
    }
}
