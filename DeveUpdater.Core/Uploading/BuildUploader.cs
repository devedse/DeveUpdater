using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using DeveUpdater.Core.Client;
using DeveUpdater.Core.Index;
using DeveUpdater.Core.Publishing;

namespace DeveUpdater.Core.Uploading;

/// <summary>The steps of an upload, in order.</summary>
public enum UploadStage
{
    /// <summary>Reading every file of the build and hashing its blocks.</summary>
    Hashing,

    /// <summary>The server compares the list with what it has.</summary>
    Comparing,

    /// <summary>Sending the blocks the server does not have.</summary>
    Uploading,

    /// <summary>The server puts the build together and publishes it.</summary>
    Finishing,
}

/// <param name="Done">Bytes so far (of the build while hashing, of what is sent while uploading, of what the server copies while finishing).</param>
public readonly record struct UploadProgress(UploadStage Stage, long Done, long Total, string Text)
{
    public double Fraction => Total > 0 ? Math.Clamp((double)Done / Total, 0, 1) : 0;
}

public sealed record UploadOptions
{
    public required Uri Server { get; init; }

    public required string App { get; init; }

    /// <summary>The system this is the build of (see <see cref="Platforms"/>): win-x64, win-arm64, linux-x64 or linux-arm64.</summary>
    public required string Platform { get; init; }

    /// <summary>The server's UPLOADER_PASSWORD (or its ADMIN_PASSWORD).</summary>
    public required string Password { get; init; }

    /// <summary>The build folder; the new build is exactly what is in it.</summary>
    public required string Folder { get; init; }

    /// <summary>Requests running at the same time.</summary>
    public int ParallelUploads { get; init; } = 4;

    /// <summary>Threads for hashing (default: all cores).</summary>
    public int Threads { get; init; }

    /// <summary>Compress the blocks of files that shrink noticeably (see <see cref="BlockCompression"/>).</summary>
    public bool Compress { get; init; } = true;

    public HttpMessageHandler? Handler { get; init; }

    /// <summary>The uploader's own program file, left out of the build when it is in the folder (default: this process).</summary>
    public string? Program { get; init; } = Environment.ProcessPath;

    /// <summary>The program that starts the game, as a path in the build (saved for this system's build); null: as set, or the guess.</summary>
    public string? Launch { get; init; }

    /// <summary>The name players see; null: as it is.</summary>
    public string? DisplayName { get; init; }

    /// <summary>
    /// Hide the game from players (true) or show it again (false, which takes the admin password), before the upload
    /// starts; null: as it is.
    /// </summary>
    public bool? Hidden { get; init; }

    /// <summary>The game's icon: an .ico, or a .png (see <see cref="IcoFile.From"/>); null: as it is.</summary>
    public byte[]? Icon { get; init; }

    /// <summary>The game's own sound, which Dampf plays after its toot when it is installed or updated: a .wav file; null: as it is.</summary>
    public byte[]? Sound { get; init; }

    /// <summary>Remove the game's own sound (just the toot again).</summary>
    public bool RemoveSound { get; init; }

    /// <summary>
    /// The game's ignore list (.dupignore rules: what the game writes while it runs, such as saves, settings and logs),
    /// saved with the upload. Null: the .dupignore at the top of the build folder, if there is one; else the list on the
    /// server stays as it is.
    /// </summary>
    public string? IgnoreText { get; init; }

    /// <summary>Stop before uploading when it is not clear which program starts the game (tests of other things turn it off).</summary>
    public bool CheckLaunch { get; init; } = true;
}

/// <summary>
/// Uploads a build folder to a DeveUpdater server, sending only what the server does not have yet (see
/// <see cref="UploadReceiver"/> for the server's side): hash the folder, send the file list, send the missing blocks
/// (compressed where it pays), and wait while the server puts the build together and publishes it. Running it again
/// after an interruption resumes the upload.
/// </summary>
public sealed class BuildUploader : IDisposable
{
    private readonly UploadOptions _options;
    private readonly HttpClient _http;

    public BuildUploader(UploadOptions options)
    {
        _options = options;
        var server = options.Server.AbsoluteUri.EndsWith('/') ? options.Server : new Uri(options.Server.AbsoluteUri + "/");
        _http = options.Handler == null ? new HttpClient() : new HttpClient(options.Handler, disposeHandler: false);
        _http.BaseAddress = server;
        _http.Timeout = TimeSpan.FromMinutes(10);
        _http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Basic", Convert.ToBase64String(Encoding.UTF8.GetBytes("admin:" + options.Password)));
        _http.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("DeveUpdater-Uploader", typeof(BuildUploader).Assembly.GetName().Version?.ToString(3) ?? "1.0.0"));
    }

    private long _bytesSent;

    /// <summary>Bytes of blocks actually sent (after compression), over all requests.</summary>
    public long BytesSent => Interlocked.Read(ref _bytesSent);

    /// <summary>How long to wait between questions while the server finishes (tests make it short).</summary>
    public TimeSpan PollInterval { get; init; } = TimeSpan.FromSeconds(1);

    /// <summary>The build's name on the server: "{app}@{system}" (see <see cref="Platforms.SlotKey"/>).</summary>
    private string Slot => Platforms.SlotKey(_options.App, _options.Platform);

    private void CheckNames()
    {
        if (!AppCatalog.IsValidSlotKey(Slot))
        {
            throw new UpdateException(AppCatalog.InvalidSlotKeyMessage(Slot));
        }
    }

    private string AppPath => $"api/admin/apps/{Uri.EscapeDataString(Slot)}/uploads";

    /// <summary>
    /// The files in the folder that are not uploaded: the uploader itself (when it is in the folder) and the
    /// downloader's .deveupdater folder.
    /// </summary>
    public IReadOnlyList<string> LeftOut
    {
        get
        {
            string root = Path.GetFullPath(_options.Folder);
            var all = new DirectoryInfo(root).EnumerateFiles("*", new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = 0 })
                .Select(f => BuildPaths.Relative(root, f.FullName));
            return all.Where(p => BuildPaths.IsStateFolder(p) || IsSelf(p) || IsIgnoreFile(p)).OrderBy(p => p, BuildPaths.Comparer).ToList();
        }
    }

    /// <summary>The .dupignore at the top of the build folder: the game's ignore list, not part of the build.</summary>
    private static bool IsIgnoreFile(string path) => path.Equals(".dupignore", StringComparison.OrdinalIgnoreCase);

    /// <summary>The ignore list this upload brings (see <see cref="UploadOptions.IgnoreText"/>), or null.</summary>
    public string? IgnoreText
    {
        get
        {
            if (_options.IgnoreText != null)
            {
                return _options.IgnoreText;
            }

            string file = Path.Combine(_options.Folder, ".dupignore");
            return File.Exists(file) ? File.ReadAllText(file) : null;
        }
    }

    /// <summary>Whether <paramref name="path"/> (in the folder) is the uploader's own program.</summary>
    private bool IsSelf(string path)
    {
        if (_options.Program is not { } program)
        {
            return false;
        }

        string full = Path.GetFullPath(Path.Combine(_options.Folder, path));
        return string.Equals(full, Path.GetFullPath(program), OperatingSystem.IsLinux() ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>The program players' Dampf starts, as found before uploading (see <see cref="FindLaunchAsync"/>).</summary>
    public string? Launch { get; private set; }

    /// <summary>
    /// Which program will start the game: <see cref="UploadOptions.Launch"/>, else what the game's settings on the
    /// server say for this system, else the guess (see <see cref="LaunchDetector"/>); with the reason when it cannot tell.
    /// Looks at the names of the files only (and the first bytes of the ones at the top), so it is quick.
    /// </summary>
    public async Task<(string? Launch, string? Problem)> FindLaunchAsync(CancellationToken token = default)
    {
        string? configured = _options.Launch;
        if (configured == null)
        {
            using var response = await SendAsync(new HttpRequestMessage(HttpMethod.Get, $"api/admin/apps/{Uri.EscapeDataString(_options.App)}/settings"), token).ConfigureAwait(false);
            if (response.IsSuccessStatusCode)
            {
                configured = (await ReadJsonAsync(response, DeveUpdaterJson.Default.AppSettings, token).ConfigureAwait(false)).For(_options.Platform).Launch;
            }
            else if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden or HttpStatusCode.Conflict)
            {
                await EnsureSuccessAsync(response).ConfigureAwait(false); // the password, or a broken settings.json: say so now
            }
        }

        var files = BuildIndexer.ListFiles(_options.Folder, p => IsSelf(p) || BuildPaths.IsStateFolder(p) || IsIgnoreFile(p))
            .Select(f => (f.Path, Executable: f.Path.Count(c => c == '/') <= 1 && StartsLikeAProgram(f.FullPath)))
            .ToList();
        string? launch = LaunchDetector.Choose(files, configured, out string? problem);
        if (_options.Launch != null && launch != _options.Launch.Replace('\\', '/').TrimStart('/'))
        {
            var programs = LaunchDetector.Programs(files);
            return (null, $"--launch {_options.Launch} is not a file in the build." + (programs.Count > 0 ? $" Programs in the build: {string.Join(", ", programs.Take(6))}." : string.Empty));
        }

        return (launch, launch == null ? problem : null);
    }

    private static bool StartsLikeAProgram(string path)
    {
        try
        {
            Span<byte> start = stackalloc byte[4];
            using var file = File.OpenRead(path);
            int read = file.ReadAtLeast(start, start.Length, throwOnEndOfStream: false);
            return ExecutableDetector.LooksExecutable(start[..read]);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>Saves the name players see, the program to start (for this system's build) and the icon, as far as given.</summary>
    private async Task SaveSettingsAsync(CancellationToken token)
    {
        string game = Uri.EscapeDataString(_options.App);
        if (_options.DisplayName != null || _options.Launch != null || _options.Hidden != null)
        {
            var change = new AppSettingsChange { DisplayName = _options.DisplayName, Platform = _options.Launch == null ? null : _options.Platform, Launch = _options.Launch, Hidden = _options.Hidden };
            using var content = JsonContent.Create(change, DeveUpdaterJson.Default.AppSettingsChange);
            using var response = await SendAsync(new HttpRequestMessage(HttpMethod.Put, $"api/admin/apps/{game}/settings") { Content = content }, token).ConfigureAwait(false);
            await EnsureSettingsSavedAsync(response).ConfigureAwait(false);
        }

        if (IgnoreText is { } ignore)
        {
            using var content = new StringContent(ignore, Encoding.UTF8, "text/plain");
            using var response = await SendAsync(new HttpRequestMessage(HttpMethod.Put, $"api/admin/apps/{game}/ignore") { Content = content }, token).ConfigureAwait(false);
            await EnsureSettingsSavedAsync(response).ConfigureAwait(false);
        }

        if (_options.Sound is { } sound)
        {
            using var content = new ByteArrayContent(sound);
            content.Headers.ContentType = new MediaTypeHeaderValue("audio/wav");
            using var response = await SendAsync(new HttpRequestMessage(HttpMethod.Put, $"api/admin/apps/{game}/sound") { Content = content }, token).ConfigureAwait(false);
            await EnsureSettingsSavedAsync(response).ConfigureAwait(false);
        }
        else if (_options.RemoveSound)
        {
            using var response = await SendAsync(new HttpRequestMessage(HttpMethod.Delete, $"api/admin/apps/{game}/sound"), token).ConfigureAwait(false);
            await EnsureSettingsSavedAsync(response).ConfigureAwait(false);
        }

        if (_options.Icon is { } icon)
        {
            using var content = new ByteArrayContent(icon);
            content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
            using var response = await SendAsync(new HttpRequestMessage(HttpMethod.Put, $"api/admin/apps/{game}/icon") { Content = content }, token).ConfigureAwait(false);
            await EnsureSettingsSavedAsync(response).ConfigureAwait(false);
        }
    }

    private static Task EnsureSettingsSavedAsync(HttpResponseMessage response)
        => response.StatusCode == HttpStatusCode.NotFound
            ? throw new UpdateException("This server cannot save a game's name, program, icon or sound yet: update the server first (or leave out --launch, --icon, --name and --sound).")
            : EnsureSuccessAsync(response);

    /// <summary>
    /// Uploads the folder and returns the final status (published). First it checks which program will start the game
    /// (a game players cannot start is not uploaded), and saves the name, program and icon it was given.
    /// </summary>
    /// <exception cref="UpdateException">The server refused or could not be reached, or it is not clear which program starts the game; the message says why.</exception>
    public async Task<UploadStatus> UploadAsync(IProgress<UploadProgress>? progress = null, CancellationToken token = default)
    {
        CheckNames();
        var (launch, problem) = await FindLaunchAsync(token).ConfigureAwait(false);
        Launch = launch ?? (_options.CheckLaunch ? throw new UpdateException("Which program starts the game? " + problem) : null);
        await SaveSettingsAsync(token).ConfigureAwait(false);

        // 1. Hash the build.
        var (info, index) = await HashAsync(progress, token).ConfigureAwait(false);

        // 2. The server compares it with what it has.
        progress?.Report(new UploadProgress(UploadStage.Comparing, 0, 0, "The server compares the build with what it already has"));
        UploadStatus status;
        using (var content = new ByteArrayContent(index.ToBytes()))
        {
            content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
            status = await SendJsonAsync(HttpMethod.Post, AppPath, content, token).ConfigureAwait(false);
        }

        var judge = new BlockCompression.Judge(info.BlockSize, CompressionLevel.Optimal);
        while (true)
        {
            // 3. Send what is missing.
            long sent = status.ReceivedBytes;
            progress?.Report(new UploadProgress(UploadStage.Uploading, sent, status.NeededBytes, $"Sending {Format.Bytes(status.NeededBytes - status.ReceivedBytes)}; {Format.Bytes(status.ReusedBytes)} is already on the server"));
            await Parallel.ForEachAsync(status.Missing, new ParallelOptions { MaxDegreeOfParallelism = _options.ParallelUploads, CancellationToken = token }, async (range, ct) =>
            {
                var file = index.Find(range.Path) ?? throw new UpdateException($"The server asked for {range.Path}, which is not in the build.");
                byte[] data = BlockCompression.ReadBlocks(_options.Folder, file, info.BlockSize, range.First, range.Count);
                await SendBlocksAsync(status.Id, range, data, _options.Compress && judge.IsWorthIt(BuildPaths.Combine(_options.Folder, file.Path)), ct).ConfigureAwait(false);
                progress?.Report(new UploadProgress(UploadStage.Uploading, Interlocked.Add(ref sent, data.Length), status.NeededBytes, "Sending the parts the server does not have"));
            }).ConfigureAwait(false);

            // 4. Let the server finish, and wait for it.
            status = await SendJsonAsync(HttpMethod.Post, $"{AppPath}/{status.Id}/finish", null, token).ConfigureAwait(false);
            while (status.State == UploadState.Finishing)
            {
                progress?.Report(new UploadProgress(UploadStage.Finishing, status.FinishDone, status.FinishTotal, "The server puts the new build together"));
                await Task.Delay(PollInterval, token).ConfigureAwait(false);
                status = await GetJsonAsync($"{AppPath}/{status.Id}", DeveUpdaterJson.Default.UploadStatus, token).ConfigureAwait(false);
            }

            switch (status.State)
            {
                case UploadState.Published:
                    progress?.Report(new UploadProgress(UploadStage.Finishing, 1, 1, status.Message ?? "Published"));
                    return status;
                case UploadState.Failed:
                    throw new UpdateException(status.Message ?? "The upload failed on the server.");
                default:
                    continue; // still receiving: the server needs more blocks (its copy of some changed)
            }
        }
    }

    /// <summary>
    /// What uploading the folder would do, without doing it: hashes the build and asks the server to compare it with
    /// what it has. Nothing is sent but the file list, and nothing changes on the server.
    /// </summary>
    public async Task<UploadPreview> PreviewAsync(IProgress<UploadProgress>? progress = null, CancellationToken token = default)
    {
        CheckNames();
        var (launch, problem) = await FindLaunchAsync(token).ConfigureAwait(false);
        Launch = launch;
        var (_, index) = await HashAsync(progress, token).ConfigureAwait(false);
        progress?.Report(new UploadProgress(UploadStage.Comparing, 0, 0, "The server compares the build with what it already has"));
        using var content = new ByteArrayContent(index.ToBytes());
        content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
        using var response = await SendAsync(new HttpRequestMessage(HttpMethod.Post, $"{AppPath}/preview") { Content = content }, token).ConfigureAwait(false);
        await EnsureSuccessAsync(response).ConfigureAwait(false);
        var preview = await ReadJsonAsync(response, DeveUpdaterJson.Default.UploadPreview, token).ConfigureAwait(false);
        var known = preview.Files.Select(f => f.Path).ToHashSet(StringComparer.Ordinal);
        return preview with
        {
            Files = [.. preview.Files, .. Ignored.Where(i => !known.Contains(i.Path)).Select(i => new FileDifference(i.Path, FileChange.Ignored, i.Size, 0, 0))],
            Launch = launch, // with --launch, as it would be after the upload
            LaunchProblem = launch == null ? problem : null,
        };
    }

    /// <summary>The files the app's ignore list (.dupignore on the server) leaves out, with their sizes; known after hashing.</summary>
    public IReadOnlyList<(string Path, long Size)> Ignored { get; private set; } = [];

    /// <summary>
    /// Asks the server for its block size and the app's ignore list, then hashes the folder (leaving out the uploader
    /// itself and the ignored files, which are not even read).
    /// </summary>
    private async Task<(ServerInfo Info, BuildIndex Index)> HashAsync(IProgress<UploadProgress>? progress, CancellationToken token)
    {
        var info = await GetJsonAsync("api/admin/info", DeveUpdaterJson.Default.ServerInfo, token).ConfigureAwait(false);
        var ignore = IgnoreList.Empty;
        if (IgnoreText is { } text)
        {
            ignore = IgnoreList.Parse(text); // the one this upload brings (saved before, or only looked at in a dry run)
        }
        else
        {
            using var response = await SendAsync(new HttpRequestMessage(HttpMethod.Get, $"api/admin/apps/{Uri.EscapeDataString(_options.App)}/ignore"), token).ConfigureAwait(false);
            if (response.IsSuccessStatusCode)
            {
                ignore = IgnoreList.Parse(await response.Content.ReadAsStringAsync(token).ConfigureAwait(false)); // older servers have none
            }
        }

        bool LeaveOut(string path) => IsSelf(path) || IsIgnoreFile(path) || ignore.IsIgnored(path);
        Ignored = BuildIndexer.ListFiles(_options.Folder, IsSelf).Where(f => ignore.IsIgnored(f.Path)).Select(f => (f.Path, f.Size)).ToList();
        long total = BuildIndexer.ListFiles(_options.Folder, LeaveOut).Sum(f => f.Size), hashed = 0;
        progress?.Report(new UploadProgress(UploadStage.Hashing, 0, total, "Reading the build"));
        var files = await Task.Run(
            () => BuildIndexer.HashFolder(_options.Folder, null, info.BlockSize, _options.Threads, n => progress?.Report(new UploadProgress(UploadStage.Hashing, Interlocked.Add(ref hashed, n), total, "Reading the build")), token, LeaveOut),
            token).ConfigureAwait(false);
        return (info, new BuildIndex(info.BlockSize, files));
    }

    private async Task SendBlocksAsync(string id, UploadRange range, byte[] data, bool compress, CancellationToken token)
    {
        byte[] body = data;
        bool compressed = false;
        if (compress)
        {
            byte[] packed = BlockCompression.Compress(data, CompressionLevel.Optimal);
            if (packed.Length < data.Length)
            {
                body = packed;
                compressed = true;
            }
        }

        for (int attempt = 1; ; attempt++)
        {
            try
            {
                using var content = new ByteArrayContent(body);
                content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
                if (compressed)
                {
                    content.Headers.ContentEncoding.Add(BlockCompression.Brotli);
                }

                using var request = new HttpRequestMessage(HttpMethod.Put, $"{AppPath}/{id}/files/{range.File}/blocks/{range.First}") { Content = content };
                using var response = await _http.SendAsync(request, token).ConfigureAwait(false);
                await EnsureSuccessAsync(response).ConfigureAwait(false);
                Interlocked.Add(ref _bytesSent, body.Length);
                return;
            }
            catch (Exception e) when (attempt < 5 && (e is HttpRequestException or IOException || (e is TaskCanceledException && !token.IsCancellationRequested) || e is UpdateException { Message: var m } && m.StartsWith("The server answered 5", StringComparison.Ordinal)))
            {
                await Task.Delay(TimeSpan.FromSeconds(attempt), token).ConfigureAwait(false);
            }
        }
    }

    private async Task<T> GetJsonAsync<T>(string path, System.Text.Json.Serialization.Metadata.JsonTypeInfo<T> type, CancellationToken token)
    {
        using var response = await SendAsync(new HttpRequestMessage(HttpMethod.Get, path), token).ConfigureAwait(false);
        await EnsureSuccessAsync(response).ConfigureAwait(false);
        return await ReadJsonAsync(response, type, token).ConfigureAwait(false);
    }

    private async Task<UploadStatus> SendJsonAsync(HttpMethod method, string path, HttpContent? content, CancellationToken token)
    {
        using var response = await SendAsync(new HttpRequestMessage(method, path) { Content = content }, token).ConfigureAwait(false);
        await EnsureSuccessAsync(response).ConfigureAwait(false);
        return await ReadJsonAsync(response, DeveUpdaterJson.Default.UploadStatus, token).ConfigureAwait(false);
    }

    private async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
    {
        using (request)
        {
            try
            {
                return await _http.SendAsync(request, token).ConfigureAwait(false);
            }
            catch (Exception e) when (ServerClient.IsNetworkProblem(e, token))
            {
                throw new UpdateException($"Could not reach the server at {_http.BaseAddress}: {ServerClient.Reason(e)}", e);
            }
        }
    }

    private static async Task<T> ReadJsonAsync<T>(HttpResponseMessage response, System.Text.Json.Serialization.Metadata.JsonTypeInfo<T> type, CancellationToken token)
    {
        try
        {
            return await response.Content.ReadFromJsonAsync(type, token).ConfigureAwait(false) ?? throw new UpdateException("The server's answer was empty.");
        }
        catch (JsonException e)
        {
            throw new UpdateException("The server's answer could not be read (is this a DeveUpdater server?).", e);
        }
    }

    private static async Task EnsureSuccessAsync(HttpResponseMessage response)
    {
        if (response.IsSuccessStatusCode)
        {
            return;
        }

        string detail = (await response.Content.ReadAsStringAsync().ConfigureAwait(false)).Trim();
        throw new UpdateException(response.StatusCode switch
        {
            HttpStatusCode.Unauthorized => "The server did not accept the password (its UPLOADER_PASSWORD).",
            HttpStatusCode.Forbidden when detail.Length is > 0 and < 400 => detail, // switched off, or only for the admin (showing a hidden game again)
            HttpStatusCode.Forbidden => "Uploads are switched off on this server: set UPLOADER_PASSWORD there to allow them.",
            HttpStatusCode.RequestEntityTooLarge => "The reverse proxy in front of the server refuses requests this large. Allow request bodies of at least 16 MB (nginx: client_max_body_size).",
            HttpStatusCode.NotFound when detail.Length == 0 => "The server does not know this upload (it may have restarted). Start the upload again; what arrived is reused.",
            _ => $"The server answered {(int)response.StatusCode} ({response.ReasonPhrase})." + (detail.Length is > 0 and < 400 ? " " + detail : string.Empty),
        });
    }

    public void Dispose() => _http.Dispose();
}
