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

    /// <summary>Let the server send files that shrink noticeably (an .exe, DLLs) compressed.</summary>
    public bool Compression { get; init; } = true;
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
///     interrupted/            what an interrupted update had built (searched for blocks, then deleted)
///     target.index/.sig       the build being installed, and swap.json while files are being moved
/// </code>
/// <para><b>Steps.</b> <see cref="CheckAsync"/> (one small request) → <see cref="PrepareAsync"/> (file list, look at
/// the player's files, plan) → <see cref="ApplyAsync"/>: download, build, check, install. Every block is checked
/// against its hash as it is written, whether it was downloaded or copied from the player's own files; a copied block
/// that does not match (the file changed meanwhile) is downloaded instead.</para>
/// <para><b>Installing</b> only starts when every new file is complete. Files are then renamed into place (the same
/// disk, so it is instant), files of the old build that the new one no longer has are deleted, and the new state is
/// written. A list of these moves is written first, so an install that is interrupted is finished at the next start.</para>
/// <para><b>A new build on the server</b> during the download makes the server answer "gone": <see cref="UpdateAsync"/>
/// then starts over against the new build. What was already downloaded is searched like the player's other files, so
/// none of it is downloaded again.</para>
/// </remarks>
public sealed class UpdateEngine : IDisposable
{
    private readonly UpdateEngineOptions _options;
    private readonly ServerClient _server;
    private UpdatePlan? _built;

    public UpdateEngine(UpdateEngineOptions options)
    {
        _options = options;
        InstallDirectory = Path.GetFullPath(options.InstallDirectory);
        _server = new ServerClient(options.Server, options.App, options.ClientVersion, options.Handler, options.Platform);
    }

    public string InstallDirectory { get; }

    public string StateDirectory => Path.Combine(InstallDirectory, ".deveupdater");

    internal string InstalledPath => Path.Combine(StateDirectory, "installed.json");

    internal string StagingDirectory => Path.Combine(StateDirectory, "staging");

    internal string InterruptedDirectory => Path.Combine(StateDirectory, "interrupted");

    private string JournalPath => Path.Combine(StateDirectory, "swap.json");

    private string TargetIndexPath => Path.Combine(StateDirectory, "target.index");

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

        if (state.Fingerprint == null)
        {
            return new UpdateCheck(InstallStatus.NotInstalled, app, null);
        }

        if (state.Fingerprint != app.Fingerprint)
        {
            return new UpdateCheck(InstallStatus.UpdateAvailable, app, state.Fingerprint);
        }

        var keep = IgnoreList.Parse(app.Ignore);
        bool intact = state.Files.Where(f => !keep.IsIgnored(f.Path)).All(f => UpdatePlanner.StillAsInstalled(f, BuildPaths.Combine(InstallDirectory, f.Path)));
        return new UpdateCheck(intact ? InstallStatus.UpToDate : InstallStatus.NeedsRepair, app, state.Fingerprint);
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

        var (bytes, signature) = await _server.GetIndexAsync(app.Fingerprint, token).ConfigureAwait(false);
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

        // What an earlier, interrupted run had built is searched for blocks like the player's other files.
        if (!dryRun)
        {
            Directory.CreateDirectory(StateDirectory);
            if (OperatingSystem.IsWindows())
            {
                File.SetAttributes(StateDirectory, File.GetAttributes(StateDirectory) | FileAttributes.Hidden);
            }

            if (Directory.Exists(StagingDirectory))
            {
                Directory.CreateDirectory(InterruptedDirectory);
                Directory.Move(StagingDirectory, Path.Combine(InterruptedDirectory, DateTime.UtcNow.Ticks.ToString(System.Globalization.CultureInfo.InvariantCulture)));
            }

            _built = null;
        }

        var extra = new[] { InterruptedDirectory, dryRun ? StagingDirectory : null }
            .Where(d => d != null && Directory.Exists(d))
            .SelectMany(d => Directory.EnumerateFiles(d!, "*", new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = 0 }))
            .ToList();
        var state = State;
        var scanProgress = Throttle(progress);
        var keep = IgnoreList.Parse(app.Ignore);
        var plan = await Task.Run(
            () => UpdatePlanner.Plan(index, bytes, signature, InstallDirectory, state, extra, checkAllFiles, Threads, (done, total) => scanProgress(new UpdateProgress(UpdateStage.Scanning, done, total, "Looking at the files you already have")), token, keep.IsIgnored),
            token).ConfigureAwait(false);
        plan.IsDryRun = dryRun;
        return plan;
    }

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

        var installed = state.Files.Select(f => f.Path).ToHashSet(OperatingSystem.IsLinux() ? StringComparer.Ordinal : StringComparer.OrdinalIgnoreCase);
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
    public async Task ApplyAsync(UpdatePlan plan, IProgress<UpdateProgress>? progress = null, CancellationToken token = default)
    {
        if (plan.IsDryRun)
        {
            throw new InvalidOperationException("A dry-run plan only shows what would happen; prepare again without dryRun to update.");
        }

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
            Install(plan);
            _built = null;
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
        int blockSize = plan.Index.BlockSize;
        Directory.CreateDirectory(StagingDirectory);
        CheckFreeSpace(plan.Files.Sum(f => f.File.Size));
        using var handles = StagedFiles.Create(plan, StagingDirectory);

        // 1. Download what nobody has.
        session.Set("downloading");
        long downloadTotal = plan.DownloadBytes, downloaded = 0;
        progress(new UpdateProgress(UpdateStage.Downloading, 0, downloadTotal, $"Downloading {Format.Bytes(downloadTotal)}"));
        await DownloadAsync(plan, BlockAssembly.Ranges(plan, BlockAssembly.BlocksOf(plan, BlockSourceKind.Download), _options.MaxRangeBytes), handles, n =>
        {
            session.AddDownloaded(n);
            progress(new UpdateProgress(UpdateStage.Downloading, Interlocked.Add(ref downloaded, n), downloadTotal, "Downloading the parts you do not have yet"));
        }, token).ConfigureAwait(false);

        // 2. Copy what the player already has; a block that no longer matches is downloaded after all.
        session.Set("building");
        long buildTotal = plan.LocalBytes, built = 0;
        var failed = await Task.Run(
            () => BlockAssembly.CopyLocalBlocks(plan, handles, Threads, n => progress(new UpdateProgress(UpdateStage.Building, Interlocked.Add(ref built, n), buildTotal, "Building the new files from the ones you have")), token),
            token).ConfigureAwait(false);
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
                await DownloadRangeAsync(plan, range, handles[range.File], progress, ct).ConfigureAwait(false)).ConfigureAwait(false);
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
    private async Task DownloadRangeAsync(UpdatePlan plan, (int File, int First, int Count) range, SafeFileHandle target, Action<long> progress, CancellationToken token)
    {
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

    private void Install(UpdatePlan plan)
    {
        // Nothing is changed while the game still has one of the files open (Windows refuses to replace those).
        foreach (var path in plan.Files.Select(f => f.File.Path).Concat(plan.Deletes))
        {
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

        Directory.CreateDirectory(StateDirectory);
        File.WriteAllBytes(TargetIndexPath, plan.IndexBytes);
        var journal = new SwapJournal { Fingerprint = plan.Fingerprint, Moves = plan.Files.Select(f => f.File.Path).ToList(), Deletes = plan.Deletes.ToList() };
        WriteAtomically(JournalPath, System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(journal, DeveUpdaterJson.Default.SwapJournal));
        FinishSwap(journal, plan.Index);
    }

    /// <summary>Finishes an install that was interrupted while files were being moved (see <see cref="SwapJournal"/>).</summary>
    public void FinishInterruptedInstall()
    {
        if (!File.Exists(JournalPath))
        {
            return;
        }

        try
        {
            var journal = System.Text.Json.JsonSerializer.Deserialize(File.ReadAllBytes(JournalPath), DeveUpdaterJson.Default.SwapJournal);
            var index = BuildIndex.Parse(File.ReadAllBytes(TargetIndexPath));
            if (journal != null && index.Fingerprint == journal.Fingerprint)
            {
                FinishSwap(journal, index);
                return;
            }
        }
        catch (Exception e) when (e is System.Text.Json.JsonException or InvalidDataException or IOException)
        {
        }

        File.Delete(JournalPath); // unreadable: the next update simply checks the files
    }

    /// <summary>Called before each file is moved into place (tests use it to interrupt an install half-way).</summary>
    internal Action<string>? BeforeMove { get; set; }

    private void FinishSwap(SwapJournal journal, BuildIndex index)
    {
        foreach (var path in journal.Moves)
        {
            BeforeMove?.Invoke(path);
            string from = BuildPaths.Combine(StagingDirectory, path), to = BuildPaths.Combine(InstallDirectory, path);
            if (File.Exists(from))
            {
                Directory.CreateDirectory(Path.GetDirectoryName(to)!);
                File.Move(from, to, overwrite: true);
            }
        }

        foreach (var path in journal.Deletes)
        {
            string full = BuildPaths.Combine(InstallDirectory, path);
            File.Delete(full);
            RemoveEmptyParents(Path.GetDirectoryName(full)!);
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

        var files = new List<InstalledFile>();
        foreach (var file in index.Files)
        {
            var info = new FileInfo(BuildPaths.Combine(InstallDirectory, file.Path));
            if (info.Exists)
            {
                files.Add(new InstalledFile(file.Path, info.Length, info.LastWriteTimeUtc.Ticks, file.HashHex));
            }
        }

        new InstallState { Fingerprint = journal.Fingerprint, Files = files, Launch = index.Launch, Arguments = index.Arguments, BlockSize = index.BlockSize }.Save(InstalledPath);
        File.Delete(JournalPath);
        File.Delete(TargetIndexPath);
        DeleteQuietly(StagingDirectory);
        DeleteQuietly(InterruptedDirectory);
    }

    private void RemoveEmptyParents(string directory)
    {
        string root = InstallDirectory.TrimEnd(Path.DirectorySeparatorChar);
        while (directory.Length > root.Length && directory.StartsWith(root, StringComparison.Ordinal) && Directory.Exists(directory) && !Directory.EnumerateFileSystemEntries(directory).Any())
        {
            Directory.Delete(directory);
            directory = Path.GetDirectoryName(directory)!;
        }
    }

    private static void WriteAtomically(string path, byte[] bytes)
    {
        string temp = path + ".tmp";
        File.WriteAllBytes(temp, bytes);
        File.Move(temp, path, overwrite: true);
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
        object gate = new();
        return p =>
        {
            lock (gate)
            {
                long now = clock.ElapsedMilliseconds;
                if (p.Stage == stage && now - last < 100 && p.Done < p.Total)
                {
                    return;
                }

                stage = p.Stage;
                last = now;
            }

            progress.Report(p);
        };
    }

    public void Dispose() => _server.Dispose();
}
