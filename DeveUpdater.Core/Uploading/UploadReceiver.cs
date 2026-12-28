using DeveUpdater.Core.Client;
using DeveUpdater.Core.Index;
using DeveUpdater.Core.Publishing;

namespace DeveUpdater.Core.Uploading;

/// <summary>One upload of a new build: its file list, what the server still needs, and what has arrived.</summary>
public sealed class UploadSession
{
    private readonly bool[][] _needed;
    private readonly bool[][] _received;
    private long _receivedBytes;
    private long _finishDone;

    internal UploadSession(string id, AppState app, BuildIndex index, UpdatePlan plan, string directory, StagedFiles staged, PublishedBuild? baseBuild)
    {
        Id = id;
        App = app;
        Index = index;
        Plan = plan;
        Directory = directory;
        Staged = staged;
        Base = baseBuild;
        _needed = plan.Files.Select(f => f.Blocks.Select(b => b.Kind == BlockSourceKind.Download).ToArray()).ToArray();
        _received = plan.Files.Select(f => new bool[f.Blocks.Length]).ToArray();
        LastActivity = DateTimeOffset.UtcNow;
    }

    public string Id { get; }

    public AppState App { get; }

    /// <summary>The new build's files and block hashes, as the uploader sent them.</summary>
    public BuildIndex Index { get; }

    /// <summary>Which blocks the server has (in the current build) and which it needs.</summary>
    public UpdatePlan Plan { get; }

    /// <summary>apps/{app}/uploads/{id}: the new and changed files while they are put together (in files/).</summary>
    public string Directory { get; }

    /// <summary>
    /// The build the upload is compared with (blocks are taken from it; unchanged files are linked to it): the current
    /// build of the same system when the upload started, else another system's (see <see cref="GameView.BaseFor"/>).
    /// </summary>
    public PublishedBuild? Base { get; }

    internal StagedFiles Staged { get; }

    internal object Gate { get; } = new();

    public UploadState State { get; internal set; }

    public string? Message { get; internal set; }

    /// <summary>The published build's id, once published.</summary>
    public string? Fingerprint { get; internal set; }

    public DateTimeOffset LastActivity { get; internal set; }

    /// <summary>Set while the build is being put together (tests wait for it).</summary>
    internal Task? Finishing { get; set; }

    public long ReceivedBytes => Interlocked.Read(ref _receivedBytes);

    public long NeededBytes
    {
        get
        {
            lock (Gate)
            {
                return BlocksWhere((f, k) => _needed[f][k]).Sum(b => (long)Plan.Files[b.File].File.BlockLength(b.Block, Plan.Index.BlockSize));
            }
        }
    }

    internal long FinishTotal { get; set; }

    internal long FinishDone => Interlocked.Read(ref _finishDone);

    internal void AddFinishProgress(long bytes) => Interlocked.Add(ref _finishDone, bytes);

    /// <summary>Marks a block as arrived; returns its length when it was one the server was waiting for, else 0.</summary>
    internal long MarkReceived(int file, int block)
    {
        lock (Gate)
        {
            if (_received[file][block])
            {
                return 0;
            }

            _received[file][block] = true;
            long length = _needed[file][block] ? Plan.Files[file].File.BlockLength(block, Plan.Index.BlockSize) : 0;
            Interlocked.Add(ref _receivedBytes, length);
            return length;
        }
    }

    /// <summary>Blocks the server turned out not to have after all (its copy changed): they have to be uploaded.</summary>
    internal void NeedAgain(IEnumerable<(int File, int Block)> blocks)
    {
        lock (Gate)
        {
            foreach (var (file, block) in blocks)
            {
                if (_received[file][block] && _needed[file][block])
                {
                    Interlocked.Add(ref _receivedBytes, -Plan.Files[file].File.BlockLength(block, Plan.Index.BlockSize));
                }

                _needed[file][block] = true;
                _received[file][block] = false;
            }
        }
    }

    /// <summary>The blocks still needed, as runs for one request each.</summary>
    public List<UploadRange> Missing(int maxBytes = UploadReceiver.MaxRequestBytes)
    {
        List<(int File, int Block)> blocks;
        lock (Gate)
        {
            blocks = BlocksWhere((f, k) => _needed[f][k] && !_received[f][k]);
        }

        return BlockAssembly.Ranges(Plan, blocks, maxBytes).Select(r => new UploadRange(r.File, Plan.Files[r.File].File.Path, r.First, r.Count)).ToList();
    }

    public UploadStatus Status()
    {
        long needed = NeededBytes;
        return new UploadStatus
        {
            Id = Id,
            State = State,
            BuildBytes = Index.TotalSize,
            NeededBytes = needed,
            ReceivedBytes = ReceivedBytes,
            ReusedBytes = Index.TotalSize - needed,
            FinishDone = FinishDone,
            FinishTotal = FinishTotal,
            Fingerprint = Fingerprint,
            Missing = State == UploadState.Receiving ? Missing() : [],
            Message = Message,
        };
    }

    private List<(int File, int Block)> BlocksWhere(Func<int, int, bool> predicate)
    {
        var list = new List<(int File, int Block)>();
        for (int f = 0; f < _needed.Length; f++)
        {
            for (int k = 0; k < _needed[f].Length; k++)
            {
                if (predicate(f, k))
                {
                    list.Add((f, k));
                }
            }
        }

        return list;
    }
}

/// <summary>
/// Receives new builds by upload, sending as little as possible: the uploader sends the new build's file list (block
/// hashes); the server finds every block it already has in its current build and asks only for the rest.
/// </summary>
/// <remarks>
/// <para>It is the downloader's trick the other way round, with the same planner: the server's current build plays the
/// part of "the files you already have".</para>
/// <code>
/// uploader                                   server
/// hash the build (64 KiB blocks)  ── list ─► plan against the current build: unchanged files, moved files,
///                                            shifted blocks (rolling scan) → "I need these blocks"
/// send only those blocks          ── data ─► check each block's hash, write it into uploads/{id}/files
/// "finish"                        ─────────► copy the blocks it had, link unchanged files (hard links: no copy),
///                                            sign, switch the current build; delete the old one
/// </code>
/// <para>Files that are the same as a file of another of the game's builds (another system's: most of a game's data
/// is the same for x64 and ARM) are not sent at all and are stored once, as links to that build's file.</para>
/// <para>While an upload runs, the app reports <see cref="AppInfo.NewBuildComing"/>: downloaders that have not started
/// yet wait for the new build; running ones carry on and switch at the end without losing anything. The new build is
/// exactly the uploaded folder: files that are not in it are not in the new build. An upload that is interrupted is
/// resumed by starting it again with the same build (or used as a source of blocks for another one); one that is idle
/// for <see cref="IdleTimeout"/> is set aside.</para>
/// </remarks>
public sealed class UploadReceiver(AppCatalog catalog, BuildSigner signer, int threads = 0)
{
    /// <summary>The largest run of blocks the uploader is asked to send in one request (proxies and Cloudflare limit request sizes).</summary>
    public const int MaxRequestBytes = 8 << 20;

    private readonly System.Collections.Concurrent.ConcurrentDictionary<(string App, string Id), UploadSession> _sessions = new();

    private int Threads => threads > 0 ? threads : Environment.ProcessorCount;

    /// <summary>Raised after an uploaded build went live (the server builds the app's downloaders then).</summary>
    public event Action<AppState>? Published;

    /// <summary>How long an upload may go without a request before it is set aside.</summary>
    public TimeSpan IdleTimeout { get; init; } = TimeSpan.FromMinutes(30);

    /// <summary>
    /// Starts (or resumes) an upload of a new build of <paramref name="appName"/>, creating the app when it is new.
    /// </summary>
    /// <exception cref="InvalidDataException">The file list is not valid.</exception>
    /// <exception cref="InvalidOperationException">The app is busy (being published from incoming/, or another upload is finishing).</exception>
    public UploadSession Start(string appName, byte[] indexBytes)
    {
        var index = BuildIndex.Parse(indexBytes);
        var app = catalog.GetOrAdd(appName);
        (index, indexBytes, _) = WithoutIgnored(app, index, indexBytes);
        lock (app)
        {
            if (app.Activity == AppActivity.Publishing)
            {
                throw new InvalidOperationException($"{app.Name} is being published from incoming/ right now. Try again when that is done.");
            }

            if (app.Upload is { } existing)
            {
                if (existing.State == UploadState.Finishing)
                {
                    throw new InvalidOperationException($"Another upload of {app.Name} is being finished. Try again in a moment.");
                }

                if (existing.State == UploadState.Receiving && existing.Index.Fingerprint == index.Fingerprint)
                {
                    existing.LastActivity = DateTimeOffset.UtcNow;
                    existing.Message = "Resumed: only what has not arrived yet is needed.";
                    return existing;
                }

                SetAside(existing);
            }

            var game = catalog.FindGame(app.Game);
            var baseBuild = app.Store.Current ?? game?.BaseFor(app.Platform);
            var plan = PlanAgainst(app, baseBuild, index, indexBytes, game?.BuildFiles());
            string id = Guid.NewGuid().ToString("N")[..12];
            string directory = Path.Combine(app.Store.Directory, "uploads", id);
            System.IO.Directory.CreateDirectory(Path.Combine(directory, "files")); // also when nothing changed
            var staged = StagedFiles.Create(plan, Path.Combine(directory, "files"));
            var session = new UploadSession(id, app, index, plan, directory, staged, baseBuild);
            ForgetOld();
            _sessions[(app.Name, id)] = session;
            app.Upload = session;
            app.Activity = AppActivity.Uploading;
            app.ResetPublishProgress(session.NeededBytes);
            Describe(session);
            return session;
        }
    }

    /// <summary>
    /// What uploading this file list would do, without starting an upload: nothing is created or changed (not even a
    /// new app), and downloaders do not start waiting.
    /// </summary>
    /// <exception cref="InvalidDataException">The file list is not valid.</exception>
    /// <exception cref="ArgumentException">The app name is not valid.</exception>
    public UploadPreview Preview(string appName, byte[] indexBytes)
    {
        if (!AppCatalog.IsValidSlotKey(appName))
        {
            throw new ArgumentException(AppCatalog.InvalidSlotKeyMessage(appName), nameof(appName));
        }

        var index = BuildIndex.Parse(indexBytes);
        var app = catalog.Find(appName);
        var (gameName, slotPlatform) = Platforms.SplitSlotKey(appName);
        string platform = slotPlatform!;
        var game = catalog.FindGame(gameName);
        List<IndexedFile> ignored;
        (index, indexBytes, ignored) = WithoutIgnored(app ?? game?.Main, index, indexBytes);
        var own = app?.Store.Current;
        var baseBuild = own ?? game?.BaseFor(platform);
        var plan = PlanAgainst(app, baseBuild, index, indexBytes, game?.BuildFiles());
        var before = own?.Index;
        var deleted = before == null ? [] : before.Files.Where(f => index.Find(f.Path) == null).Select(f => (f.Path, f.Size)).ToList();
        var settings = (app ?? game?.Main) is { } settingsOf ? AppSettings.Load(settingsOf.Store.SettingsPath, out _) : new AppSettings();
        var (configured, arguments) = settings.For(platform);
        string? launch = LaunchDetector.Choose(index.Files, configured, out var problem);
        var final = index.WithLaunch(launch, arguments ?? string.Empty);
        return new UploadPreview
        {
            App = appName,
            AppExists = own != null,
            CurrentFingerprint = own?.Fingerprint,
            ComparedWith = own == null && baseBuild != null ? Platforms.Label(game!.Published.First(s => s.Store.Current == baseBuild).Platform) : null,
            Identical = own?.Fingerprint == final.Fingerprint,
            BuildBytes = index.TotalSize,
            NeededBytes = plan.DownloadBytes,
            ReusedBytes = index.TotalSize - plan.DownloadBytes,
            Launch = launch,
            LaunchProblem = problem,
            Files = [.. Differences.Of(plan, p => before?.Find(p) != null, deleted), .. ignored.Select(f => new FileDifference(f.Path, FileChange.Ignored, f.Size, 0, 0))],
        };
    }

    /// <summary>
    /// The file list without the files the app's .dupignore ignores (an uploader normally leaves them out itself; an
    /// older one may not).
    /// </summary>
    private static (BuildIndex Index, byte[] Bytes, List<IndexedFile> Ignored) WithoutIgnored(AppState? app, BuildIndex index, byte[] bytes)
    {
        var ignore = app?.Store.Ignore ?? IgnoreList.Empty;
        var ignored = index.Files.Where(f => ignore.IsIgnored(f.Path)).ToList();
        if (ignored.Count == 0)
        {
            return (index, bytes, ignored);
        }

        var kept = new BuildIndex(index.BlockSize, index.Files.Where(f => !ignore.IsIgnored(f.Path)), index.Launch, index.Arguments);
        return (kept, kept.ToBytes(), ignored);
    }

    /// <summary>
    /// Plans a new build against the app's current build (and what interrupted uploads left): which blocks the server
    /// has and which it needs. A file that is the same as one in any of the game's builds (another system's) is taken
    /// from there whole. Only reads.
    /// </summary>
    private UpdatePlan PlanAgainst(AppState? app, PublishedBuild? baseBuild, BuildIndex index, byte[] indexBytes, SharedFiles? builds)
    {
        string interrupted = app == null ? string.Empty : Path.Combine(app.Store.Directory, "uploads", "interrupted");
        if (app != null && System.IO.Directory.Exists(interrupted))
        {
            // Uploads that were given up on: kept a week to resume or to take blocks from, then removed.
            foreach (var old in new DirectoryInfo(interrupted).EnumerateDirectories().Where(d => DateTime.UtcNow - d.LastWriteTimeUtc > TimeSpan.FromDays(7)))
            {
                DeleteQuietly(old.FullName);
            }
        }

        var extra = app != null && System.IO.Directory.Exists(interrupted)
            ? System.IO.Directory.EnumerateFiles(interrupted, "*", new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = 0 }).ToList()
            : [];
        string have = baseBuild?.FilesDirectory ?? Path.Combine(Path.GetTempPath(), "deveupdater-no-build-" + Guid.NewGuid().ToString("N")); // does not exist: nothing to reuse
        return UpdatePlanner.Plan(index, indexBytes, [], have, StateOf(baseBuild), extra, false, Threads, copies: builds?.ByHash);
    }

    /// <summary>The upload <paramref name="id"/> of <paramref name="appName"/> (also a finished one, for a while), or null.</summary>
    public UploadSession? Find(string appName, string id) => _sessions.GetValueOrDefault((appName, id));

    /// <summary>Forgets finished uploads after a day (their status is only asked right after they finish).</summary>
    private void ForgetOld()
    {
        foreach (var (key, session) in _sessions)
        {
            if (session.State is UploadState.Published or UploadState.Failed && DateTimeOffset.UtcNow - session.LastActivity > TimeSpan.FromDays(1))
            {
                _sessions.TryRemove(key, out _);
            }
        }
    }

    /// <summary>
    /// Takes in blocks <paramref name="first"/>, first+1, … of file <paramref name="file"/> from <paramref name="body"/>
    /// (raw block bytes back to back), checking each against its hash. Returns the number of blocks written.
    /// </summary>
    /// <exception cref="InvalidDataException">A block does not match its hash, or the body is not whole blocks.</exception>
    /// <exception cref="InvalidOperationException">The upload is not receiving (finishing, done, failed).</exception>
    public async Task<int> ReceiveAsync(UploadSession session, int file, int first, Stream body, CancellationToken token = default)
    {
        if (session.State != UploadState.Receiving)
        {
            throw new InvalidOperationException($"The upload is {session.State.ToString().ToLowerInvariant()}, not receiving.");
        }

        if (file < 0 || file >= session.Plan.Files.Count || first < 0 || first >= Math.Max(1, session.Plan.Files[file].Blocks.Length))
        {
            throw new InvalidDataException($"There is no block {first} of file {file} in this upload.");
        }

        var target = session.Plan.Files[file].File;
        int blockSize = session.Plan.Index.BlockSize;
        var buffer = new byte[blockSize];
        int written = 0;
        for (int k = first; k < target.Blocks.Count; k++)
        {
            int length = target.BlockLength(k, blockSize);
            int read = await body.ReadAtLeastAsync(buffer.AsMemory(0, length), length, throwOnEndOfStream: false, token).ConfigureAwait(false);
            if (read == 0)
            {
                break;
            }

            if (read < length)
            {
                throw new InvalidDataException($"Block {k} of {target.Path} ended early ({read} of {length} bytes).");
            }

            if (!BlockAssembly.WriteVerified(session.Plan, session.Staged, file, k, buffer.AsSpan(0, length)))
            {
                throw new InvalidDataException($"Block {k} of {target.Path} does not match its hash (damaged on the way?). Send it again.");
            }

            session.App.AddPublishProgress(session.MarkReceived(file, k));
            written++;
        }

        if (await body.ReadAsync(buffer.AsMemory(0, 1), token).ConfigureAwait(false) > 0)
        {
            throw new InvalidDataException($"More data than {target.Path} has blocks from block {first}.");
        }

        session.LastActivity = DateTimeOffset.UtcNow;
        Describe(session);
        return written;
    }

    /// <summary>
    /// Starts putting the build together and publishing it (in the background) once every needed block has arrived;
    /// returns the status (still <see cref="UploadState.Receiving"/>, with what is missing, when blocks are missing).
    /// </summary>
    public UploadStatus Finish(UploadSession session)
    {
        lock (session.Gate)
        {
            if (session.State != UploadState.Receiving)
            {
                return session.Status();
            }

            if (session.Missing().Count > 0)
            {
                session.Message = "Some blocks have not arrived yet.";
                return session.Status();
            }

            session.State = UploadState.Finishing;
            session.Message = "Putting the new build together.";
            session.FinishTotal = session.Plan.LocalBytes;
            session.App.ResetPublishProgress(session.FinishTotal);
            Describe(session);
            session.Finishing = Task.Run(() => FinishNow(session));
        }

        return session.Status();
    }

    private void FinishNow(UploadSession session)
    {
        var app = session.App;
        string? prepared = null;
        try
        {
            // Whole files that one of the game's builds has (moved, or the same as another system's): linked to it
            // below rather than copied, so that the data is stored once.
            var builds = catalog.FindGame(app.Game)?.BuildFiles() ?? new SharedFiles([]);
            var whole = new Dictionary<int, string>();
            for (int i = 0; i < session.Plan.Files.Count; i++)
            {
                var plan = session.Plan.Files[i];
                if (plan.CopyOf is int source && builds.CopiesOf(plan.File).Prepend(session.Plan.LocalSources[source]).FirstOrDefault(File.Exists) is { } from)
                {
                    whole[i] = from;
                    session.AddFinishProgress(plan.File.Size);
                    app.AddPublishProgress(plan.File.Size);
                }
            }

            // The blocks the server had: copied (and checked) from the current build and earlier uploads.
            var failed = BlockAssembly.CopyLocalBlocks(session.Plan, session.Staged, Threads, n =>
            {
                session.AddFinishProgress(n);
                app.AddPublishProgress(n);
            }, skip: whole.ContainsKey);
            if (failed.Count > 0)
            {
                session.NeedAgain(failed);
                session.Message = $"{failed.Count} blocks the server expected to have had changed; send them as well.";
                session.State = UploadState.Receiving;
                Describe(session);
                return;
            }

            BlockAssembly.CopyRepeatedBlocks(session.Plan, session.Staged);
            session.Staged.Dispose();

            // The new build: the changed files from the upload, the unchanged ones (and the whole files above) linked to
            // the build that has them (hard links: no copy).
            prepared = app.Store.NewPreparationFolder();
            System.IO.Directory.CreateDirectory(prepared);
            string files = Path.Combine(prepared, "files");
            System.IO.Directory.Move(Path.Combine(session.Directory, "files"), files);
            void Link(IndexedFile file, string? first)
            {
                string path = BuildPaths.Combine(files, file.Path);
                if (file.Size == 0)
                {
                    System.IO.Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                    File.WriteAllBytes(path, []);
                }
                else if (!builds.TryLink(file, path, orCopy: true, first))
                {
                    throw new IOException($"{file.Path} is no longer on the server (another build of {app.Game} went live meanwhile). Start the upload again.");
                }
            }

            foreach (var (i, from) in whole)
            {
                Link(session.Plan.Files[i].File, from);
            }

            var changed = session.Plan.Files.Select(f => f.File.Path).ToHashSet(StringComparer.Ordinal);
            foreach (var file in session.Index.Files.Where(f => !changed.Contains(f.Path)))
            {
                Link(file, BuildPaths.Combine(session.Base!.FilesDirectory, file.Path));
            }

            // incoming/ as it is now stands for this build, so the watcher does not publish an older copy over it.
            var ignore = app.Store.Ignore;
            var incoming = SourceSnapshot.Take(app.IncomingDirectory, ignore.IsIgnored);
            var others = catalog.FindGame(app.Game)?.BuildFiles(except: app);
            var outcome = app.Store.PublishPrepared(prepared, session.Index.Files, session.Index.BlockSize, signer, incoming.IsEmpty ? null : incoming.Hash, ignore.Text, others);
            session.Fingerprint = app.Store.Current?.Fingerprint;
            session.Message = outcome == PublishOutcome.Unchanged ? "The upload is identical to the current build; nothing changed." : "The new build is live.";
            session.State = UploadState.Published;
            session.LastActivity = DateTimeOffset.UtcNow;
            DeleteQuietly(session.Directory);
            DeleteQuietly(Path.Combine(app.Store.Directory, "uploads", "interrupted"));
            Release(session);
            if (outcome == PublishOutcome.Published)
            {
                Published?.Invoke(app);
            }
        }
        catch (Exception e)
        {
            // What arrived goes back to the upload's folder, so that it is kept (uploads/interrupted) for the next try.
            try
            {
                if (prepared != null && System.IO.Directory.Exists(Path.Combine(prepared, "files")) && !System.IO.Directory.Exists(Path.Combine(session.Directory, "files")))
                {
                    System.IO.Directory.Move(Path.Combine(prepared, "files"), Path.Combine(session.Directory, "files"));
                }
            }
            catch (Exception again) when (again is IOException or UnauthorizedAccessException)
            {
            }

            if (prepared != null)
            {
                DeleteQuietly(prepared);
            }

            session.Message = "Putting the build together failed: " + e.Message;
            session.State = UploadState.Failed;
            SetAside(session);
        }
    }

    /// <summary>Stops an upload; what arrived is kept as a source of blocks for the next upload of the app.</summary>
    public void Cancel(UploadSession session)
    {
        lock (session.Gate)
        {
            if (session.State == UploadState.Finishing)
            {
                throw new InvalidOperationException("The upload is being finished and can no longer be cancelled.");
            }

            session.Message = "Cancelled.";
            session.State = UploadState.Failed;
            SetAside(session);
        }
    }

    /// <summary>Sets aside uploads that have been idle for <see cref="IdleTimeout"/> (the uploader stopped).</summary>
    public void ExpireIdle(DateTimeOffset now)
    {
        foreach (var app in catalog.Apps)
        {
            if (app.Upload is { State: UploadState.Receiving } session && now - session.LastActivity > IdleTimeout)
            {
                session.Message = $"Nothing arrived for {Format.Duration(IdleTimeout)}; set aside (starting the upload again resumes it).";
                session.State = UploadState.Failed;
                SetAside(session);
            }
        }
    }

    /// <summary>What the planner needs to know about the current build: its files are exactly as published.</summary>
    private static InstallState StateOf(PublishedBuild? build)
    {
        if (build == null)
        {
            return new InstallState();
        }

        var files = new List<InstalledFile>();
        foreach (var file in build.Index.Files)
        {
            var info = new FileInfo(BuildPaths.Combine(build.FilesDirectory, file.Path));
            if (info.Exists)
            {
                files.Add(new InstalledFile(file.Path, info.Length, info.LastWriteTimeUtc.Ticks, file.HashHex));
            }
        }

        return new InstallState { Fingerprint = build.Fingerprint, Files = files };
    }

    /// <summary>Moves an upload's files to uploads/interrupted (searched for blocks by the next upload) and frees the app.</summary>
    private static void SetAside(UploadSession session)
    {
        session.Staged.Dispose();
        string interrupted = Path.Combine(session.App.Store.Directory, "uploads", "interrupted", session.Id);
        try
        {
            if (System.IO.Directory.Exists(session.Directory))
            {
                System.IO.Directory.CreateDirectory(Path.GetDirectoryName(interrupted)!);
                System.IO.Directory.Move(session.Directory, interrupted);
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            DeleteQuietly(session.Directory);
        }

        Release(session);
    }

    private static void Release(UploadSession session)
    {
        var app = session.App;
        lock (app)
        {
            if (ReferenceEquals(app.Upload, session))
            {
                app.Upload = null;
                app.Activity = AppActivity.Idle;
                app.ActivityText = session.State == UploadState.Failed ? "The last upload did not finish: " + session.Message : null;
            }
        }
    }

    private static void Describe(UploadSession session)
    {
        long needed = session.NeededBytes, received = session.ReceivedBytes, reused = session.Index.TotalSize - needed;
        string from = session.Base == null || ReferenceEquals(session.Base, session.App.Store.Current) ? "the current build" : "the builds already on the server";
        session.App.ActivityText = session.State == UploadState.Finishing
            ? $"Putting the uploaded build together ({Format.Bytes(reused)} taken from {from}). Downloaders wait for it."
            : $"Receiving a new build by upload: {Format.Bytes(received)} of {Format.Bytes(needed)}" + (needed > 0 ? $" ({100.0 * received / needed:0}%)" : string.Empty)
              + $"; {Format.Bytes(reused)} is taken from {from}. Downloaders wait for it.";
    }

    private static void DeleteQuietly(string directory)
    {
        try
        {
            if (System.IO.Directory.Exists(directory))
            {
                System.IO.Directory.Delete(directory, recursive: true);
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
        }
    }
}
