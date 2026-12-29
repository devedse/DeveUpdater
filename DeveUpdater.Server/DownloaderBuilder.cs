using System.Collections.Concurrent;
using System.Diagnostics;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using DeveUpdater.Core;
using DeveUpdater.Core.Index;
using DeveUpdater.Core.Publishing;

namespace DeveUpdater.Server;

/// <summary>A downloader built for one app and one system, ready to hand out.</summary>
public sealed record BuiltDownloader(string Path, string FileName, string Version, long Size, string Sha256);

/// <summary>
/// What a downloader is built for: a game (its name, display name, icon and systems), or Dampf, the app with every
/// game (<see cref="DownloaderBuilder.Dampf"/>), which is the same program under the reserved name "dampf".
/// </summary>
public sealed record DownloaderTarget(string Name, string DisplayName, byte[] Icon, IReadOnlyList<string> Rids);

/// <summary>
/// Builds the branded downloader of an app: the DeveUpdater.Client project, published as one self-contained program
/// with the app's icon and with the app's name, the server's address and the server's public key inside it.
/// </summary>
/// <remarks>
/// <para>The container has the .NET SDK and the downloader's source (with its packages already restored), so this is
/// a <c>dotnet publish</c> per app and system:</para>
/// <code>
/// dotnet publish DeveUpdater.Client -r win-x64 --self-contained -p:PublishSingleFile=true -p:PublishTrimmed=true
///     -p:PublishReadyToRun=true -p:BrandingFile=branding.json -p:BrandingIcon=icon.ico
/// </code>
/// <para>That takes a minute or two, so results are kept in server/downloaders/{app}/{rid}/{key}, where the key is a
/// hash of everything that goes in (server version, system, name, address, public key, icon). A new icon or server
/// version gives a new key and so a new build; players' downloaders update themselves to it.</para>
/// </remarks>
public sealed class DownloaderBuilder(ServerOptions options, BuildSigner signer, ILogger<DownloaderBuilder> log, IHostApplicationLifetime? lifetime = null)
{
    private readonly SemaphoreSlim _one = new(1, 1);
    private readonly ConcurrentDictionary<string, Task<BuiltDownloader>> _jobs = new();
    private readonly ConcurrentDictionary<(string App, string Rid), string> _status = new();
    private readonly ConcurrentDictionary<(string App, string Rid), DateTimeOffset> _buildingSince = new();
    private readonly ConcurrentDictionary<string, TimeSpan> _lastBuildTook = new();

    /// <summary>The server's version, which is also the version of the downloaders it builds.</summary>
    public static string Version { get; } = typeof(DownloaderBuilder).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion.Split('+')[0] ?? "1.0.0";

    public bool Available => options.DownloaderProject != null && File.Exists(options.DownloaderProject);

    /// <summary>Dampf: built for every system, with its locomotive icon; the program turns into Dampf by its name.</summary>
    public static DownloaderTarget Dampf { get; } = new(Core.Dampf.Name, Core.Dampf.DisplayName, Icons.Dampf, Platforms.Known);

    /// <summary>What <paramref name="game"/>'s downloaders are built with.</summary>
    public DownloaderTarget TargetFor(GameView game) => new(game.Name, game.DisplayName, Icons.For(game).Ico, RidsFor(game));

    public IReadOnlyList<string> Rids => options.DownloaderRids;

    /// <summary>
    /// The systems to offer <paramref name="game"/>'s downloader for: DOWNLOADER_RIDS, plus every system the game has a
    /// build of its own for (a game with a Windows ARM build gets a Windows ARM downloader).
    /// </summary>
    public IReadOnlyList<string> RidsFor(GameView game)
        => Rids.Union(game.Published.Select(s => s.Platform).OfType<string>().Where(Platforms.Known.Contains).OrderBy(Platforms.Order)).ToList();

    /// <summary>"ready", "building", "failed: …" or "not built yet", for the dashboard.</summary>
    public string Status(string app, string rid) => !Available ? "not available on this server" : _status.GetValueOrDefault((app, rid), "not built yet");

    /// <summary>
    /// How far the build of a downloader is (0–0.95) while it is being built, estimated from how long the last build
    /// for that system took (45 s before the first); null when it is not being built.
    /// </summary>
    public double? Progress(string app, string rid)
        => _buildingSince.TryGetValue((app, rid), out var since)
            ? Math.Clamp((DateTimeOffset.UtcNow - since).TotalSeconds / _lastBuildTook.GetValueOrDefault(rid, TimeSpan.FromSeconds(45)).TotalSeconds, 0, 0.95)
            : null;

    /// <summary>
    /// <see cref="Status"/> for the public download page: "ready", "building", "waiting" (for another build),
    /// "failed", "not built yet" or "unavailable"; without the reason of a failure (that is for the dashboard).
    /// </summary>
    public static string PublicState(string status) => status switch
    {
        "ready" => "ready",
        "building" => "building",
        _ when status.StartsWith("waiting", StringComparison.Ordinal) => "waiting",
        _ when status.StartsWith("failed", StringComparison.Ordinal) => "failed",
        "not available on this server" => "unavailable",
        _ => "not built yet",
    };

    /// <summary>The downloader of <paramref name="app"/> for <paramref name="rid"/>, built first when needed.</summary>
    /// <param name="serverUrl">The address built into it.</param>
    public Task<BuiltDownloader> GetAsync(GameView app, string rid, Uri serverUrl, CancellationToken token)
        => GetAsync(TargetFor(app), rid, serverUrl, token);

    /// <summary>The downloader of <paramref name="target"/> (a game's, or <see cref="Dampf"/>) for <paramref name="rid"/>, built first when needed.</summary>
    /// <param name="serverUrl">The address built into it.</param>
    public Task<BuiltDownloader> GetAsync(DownloaderTarget target, string rid, Uri serverUrl, CancellationToken token)
    {
        if (!Available)
        {
            throw new InvalidOperationException("This server has no downloader source (DOWNLOADER_PROJECT), so it cannot build downloaders.");
        }

        if (!target.Rids.Contains(rid))
        {
            throw new ArgumentException($"There is no downloader for {rid}; this server builds {string.Join(", ", target.Rids)}.", nameof(rid));
        }

        byte[] ico = target.Icon;
        var branding = new Branding { App = target.Name, DisplayName = target.DisplayName, ServerUrl = serverUrl.AbsoluteUri, PublicKey = Convert.ToBase64String(signer.PublicKey) };
        byte[] brandingJson = JsonSerializer.SerializeToUtf8Bytes(branding, DeveUpdaterJson.Default.Branding);
        string key = Key(rid, brandingJson, ico);
        string folder = Path.Combine(options.DataDirectory, "server", "downloaders", target.Name, rid, key);
        if (TryLoad(folder) is { } done)
        {
            _status[(target.Name, rid)] = "ready";
            return Task.FromResult(done);
        }

        // A few builds queued at most: each takes a minute or two of the server's processor, and the address built in
        // comes from the request when PUBLIC_BASE_URL is not set, so every made-up host name would be another build.
        if (!_jobs.ContainsKey(folder) && _jobs.Count >= MaxQueued)
        {
            throw new InvalidOperationException("The server is busy building other downloaders. Try again in a few minutes.");
        }

        // The build runs for the server, not for the one request that started it: a visitor who closes the page (or a
        // proxy that gives up) must not stop it for everyone else waiting.
        var job = _jobs.GetOrAdd(folder, key => Task.Run(async () =>
        {
            try
            {
                return await BuildAsync(target, rid, folder, brandingJson, ico, lifetime?.ApplicationStopping ?? CancellationToken.None);
            }
            finally
            {
                _jobs.TryRemove(key, out var _);
            }
        }, CancellationToken.None));
        return job.WaitAsync(token);
    }

    private const int MaxQueued = 6;

    /// <summary>Signed facts about a built downloader, for the self-update of downloaders that are already out there.</summary>
    public DownloaderInfo Describe(string app, string rid, BuiltDownloader built) => new()
    {
        Version = built.Version,
        Size = built.Size,
        Sha256 = built.Sha256,
        Signature = Convert.ToBase64String(signer.Sign(Encoding.UTF8.GetBytes(DownloaderInfo.SignedText(app, rid, built.Version, built.Size, built.Sha256)))),
    };

    private static string Key(string rid, byte[] branding, byte[] ico)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        hash.AppendData(Encoding.UTF8.GetBytes(Version + "\n" + rid + "\n"));
        hash.AppendData(branding);
        hash.AppendData(ico);
        return Convert.ToHexStringLower(hash.GetHashAndReset())[..16];
    }

    private static BuiltDownloader? TryLoad(string folder)
    {
        string meta = Path.Combine(folder, "downloader.json");
        if (!File.Exists(meta))
        {
            return null;
        }

        try
        {
            var built = JsonSerializer.Deserialize(File.ReadAllText(meta), ServerJson.Default.BuiltDownloader);
            return built != null && File.Exists(built.Path) ? built : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private async Task<BuiltDownloader> BuildAsync(DownloaderTarget app, string rid, string folder, byte[] branding, byte[] ico, CancellationToken token)
    {
        _status[(app.Name, rid)] = "waiting for another build";
        try
        {
            await _one.WaitAsync(token);
        }
        catch (OperationCanceledException)
        {
            _status.TryRemove((app.Name, rid), out _);
            throw;
        }

        try
        {
            _status[(app.Name, rid)] = "building";
            _buildingSince[(app.Name, rid)] = DateTimeOffset.UtcNow;
            string work = folder + ".work";
            if (Directory.Exists(work))
            {
                Directory.Delete(work, recursive: true);
            }

            Directory.CreateDirectory(work);
            string brandingPath = Path.Combine(work, "branding.json"), iconPath = Path.Combine(work, "icon.ico");
            await File.WriteAllBytesAsync(brandingPath, branding, token);
            await File.WriteAllBytesAsync(iconPath, ico, token);
            string output = Path.Combine(work, "publish");
            var start = new ProcessStartInfo(DotnetExecutable) { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
            foreach (var arg in new[]
            {
                "publish", options.DownloaderProject!, "-c", "Release", "-r", rid, "--self-contained", "--nologo",
                "-p:PublishSingleFile=true", "-p:PublishTrimmed=true", "-p:PublishReadyToRun=true", "-p:IncludeNativeLibrariesForSelfExtract=true", "-p:EnableCompressionInSingleFile=true",
                "-p:DebugType=none", "-p:NuGetAudit=false", "-p:TreatWarningsAsErrors=false", $"-p:Version={Version}", $"-p:BrandingFile={brandingPath}", $"-p:BrandingIcon={iconPath}", "-o", output,
            })
            {
                start.ArgumentList.Add(arg);
            }

            start.Environment["DOTNET_CLI_TELEMETRY_OPTOUT"] = "1";
            start.Environment["DOTNET_NOLOGO"] = "1";
            log.LogInformation("Building the {Rid} downloader of {App}", rid, app.Name);
            var clock = Stopwatch.StartNew();
            using var process = Process.Start(start)!;
            var stdout = process.StandardOutput.ReadToEndAsync(token);
            var stderr = process.StandardError.ReadToEndAsync(token);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(TimeSpan.FromMinutes(20));
            try
            {
                await process.WaitForExitAsync(timeout.Token);
            }
            catch (OperationCanceledException)
            {
                process.Kill(entireProcessTree: true);
                throw;
            }

            string text = await stdout + await stderr;
            await File.WriteAllTextAsync(Path.Combine(work, "build.log"), text, CancellationToken.None);
            string exe = Path.Combine(output, rid.StartsWith("win", StringComparison.Ordinal) ? "DeveUpdater.Client.exe" : "DeveUpdater.Client");
            if (process.ExitCode != 0 || !File.Exists(exe))
            {
                string tail = string.Join('\n', text.Split('\n').Where(l => l.Contains("error", StringComparison.OrdinalIgnoreCase)).TakeLast(5));
                throw new InvalidOperationException($"Building the {rid} downloader failed (exit code {process.ExitCode}). {tail}".Trim());
            }

            Directory.CreateDirectory(folder);
            string target = Path.Combine(folder, Path.GetFileName(exe));
            File.Move(exe, target, overwrite: true);
            byte[] sha;
            await using (var stream = File.OpenRead(target))
            {
                sha = await SHA256.HashDataAsync(stream, token);
            }

            var built = new BuiltDownloader(target, FileNameFor(app, rid), Version, new FileInfo(target).Length, Convert.ToHexStringLower(sha));
            await File.WriteAllTextAsync(Path.Combine(folder, "downloader.json"), JsonSerializer.Serialize(built, ServerJson.Default.BuiltDownloader), CancellationToken.None);
            Directory.Delete(work, recursive: true);
            DeleteOlder(folder);
            _status[(app.Name, rid)] = "ready";
            _lastBuildTook[rid] = clock.Elapsed;
            log.LogInformation("Built the {Rid} downloader of {App} in {Seconds:0} s", rid, app.Name, clock.Elapsed.TotalSeconds);
            return built;
        }
        catch (OperationCanceledException)
        {
            _status.TryRemove((app.Name, rid), out _); // the server is stopping
            throw;
        }
        catch (Exception e)
        {
            _status[(app.Name, rid)] = "failed: " + e.Message;
            log.LogError(e, "Building the {Rid} downloader of {App} failed", rid, app.Name);
            throw;
        }
        finally
        {
            _buildingSince.TryRemove((app.Name, rid), out _);
            _one.Release();
        }
    }

    /// <summary>The file name of <paramref name="target"/>'s downloader: <see cref="FileNameFor(string, string)"/>, or "Dampf.exe" / "Dampf" for Dampf.</summary>
    public static string FileNameFor(DownloaderTarget target, string rid)
        => target.Name == Core.Dampf.Name ? (rid.StartsWith("win", StringComparison.Ordinal) ? "Dampf.exe" : "Dampf") : FileNameFor(target.DisplayName, rid);

    /// <summary>"Unreal Game 1 Downloader.exe" (Windows) or "Unreal-Game-1-downloader" (Linux).</summary>
    public static string FileNameFor(string displayName, string rid)
    {
        var invalid = Path.GetInvalidFileNameChars().Concat(['<', '>', ':', '"', '/', '\\', '|', '?', '*']).ToHashSet();
        string name = new string(displayName.Select(c => invalid.Contains(c) || char.IsControl(c) ? '_' : c).ToArray()).Trim(' ', '.');
        name = name.Length == 0 ? "Game" : name;
        return rid.StartsWith("win", StringComparison.Ordinal) ? $"{name} Downloader.exe" : $"{name.Replace(' ', '-')}-downloader";
    }

    /// <summary>Removes builds of the same app and system with another key (an old icon or server version).</summary>
    private static void DeleteOlder(string keep)
    {
        foreach (var dir in Directory.EnumerateDirectories(Path.GetDirectoryName(keep)!).Where(d => d != keep))
        {
            try
            {
                Directory.Delete(dir, recursive: true);
            }
            catch (IOException)
            {
            }
        }
    }

    /// <summary>
    /// The dotnet that runs this server (it has the SDK in the container), the one that started it (DOTNET_HOST_PATH, set
    /// by "dotnet test" and "dotnet run"), or "dotnet" from PATH.
    /// </summary>
    private static string DotnetExecutable
        => Environment.ProcessPath is { } p && Path.GetFileNameWithoutExtension(p) == "dotnet" ? p
            : Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") is { Length: > 0 } host && File.Exists(host) ? host
            : "dotnet";
}
