using System.Collections.Concurrent;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using DeveUpdater.Core;
using DeveUpdater.Core.Index;
using DeveUpdater.Core.Publishing;

namespace DeveUpdater.Server;

/// <summary>Dampf for one system with this server's details, ready to hand out.</summary>
public sealed record BuiltDownloader(string Path, string FileName, string Version, long Size, string Sha256);

/// <summary>What a program is made for: Dampf, the app with every game (<see cref="DownloaderBuilder.Dampf"/>).</summary>
public sealed record DownloaderTarget(string Name, string DisplayName, byte[] Icon, IReadOnlyList<string> Rids);

/// <summary>
/// Hands out Dampf with this server's details. Dampf is built once for every system, together with the server's
/// image (DAMPF_DIR: {rid}/Dampf.exe or {rid}/Dampf, and version.txt), without any server's details; this copies the
/// one asked for and puts the server's address and public key at its end (<see cref="BrandingTrailer"/>), where Dampf
/// reads them. That takes a moment, not a compiler: the server's image needs no .NET SDK.
/// </summary>
/// <remarks>
/// The copies are kept in server/dampf/{rid}/{key}, where the key is a hash of what goes in (the prebuilt program and
/// the details), so a new server version (a new prebuilt Dampf) or another address gives a new copy, which players'
/// Dampfs update themselves to; the older copy of that system is removed.
/// </remarks>
public sealed class DownloaderBuilder(ServerOptions options, BuildSigner signer, ILogger<DownloaderBuilder> log)
{
    private readonly ConcurrentDictionary<string, Task<BuiltDownloader>> _jobs = new();
    private readonly ConcurrentDictionary<(string App, string Rid), string> _status = new();

    /// <summary>The server's version.</summary>
    public static string Version { get; } = typeof(DownloaderBuilder).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion.Split('+')[0] ?? "1.0.0";

    /// <summary>Whether this server has Dampf for any system (its image has; a server run from source has not).</summary>
    public bool Available => Dampf.Rids.Any(r => File.Exists(Prebuilt(r)));

    /// <summary>Dampf: for every system, with its locomotive icon; the program turns into Dampf by its name.</summary>
    public static DownloaderTarget Dampf { get; } = new(Core.Dampf.Name, Core.Dampf.DisplayName, Icons.Dampf, Platforms.Known);

    /// <summary>The version of the prebuilt Dampf (version.txt next to it; else the server's, which it is built with).</summary>
    public string DampfVersion
    {
        get
        {
            try
            {
                string file = System.IO.Path.Combine(options.DampfDirectory, "version.txt");
                return File.Exists(file) && File.ReadAllText(file).Trim() is { Length: > 0 } v ? v : Version;
            }
            catch (IOException)
            {
                return Version;
            }
        }
    }

    /// <summary>"ready", "building" (being copied), "failed: …", "not built yet" or "not available on this server".</summary>
    public string Status(string app, string rid) => !File.Exists(Prebuilt(rid)) ? "not available on this server" : _status.GetValueOrDefault((app, rid), "not built yet");

    /// <summary>How far making it is; null (it takes a moment, so there is nothing to show).</summary>
    public double? Progress(string app, string rid) => null;

    /// <summary>
    /// <see cref="Status"/> for the public download page: "ready", "building", "waiting", "failed", "not built yet"
    /// or "unavailable"; without the reason of a failure (that is for the dashboard).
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

    /// <summary>The prebuilt program for <paramref name="rid"/>, without a server's details.</summary>
    private string Prebuilt(string rid) => System.IO.Path.Combine(options.DampfDirectory, rid, FileNameFor(Dampf, rid));

    /// <summary>Dampf for <paramref name="rid"/> with this server's details, made first when needed.</summary>
    /// <param name="serverUrl">The address put into it.</param>
    public Task<BuiltDownloader> GetAsync(DownloaderTarget target, string rid, Uri serverUrl, CancellationToken token)
    {
        if (!target.Rids.Contains(rid))
        {
            throw new ArgumentException($"There is no Dampf for {rid}; there is for {string.Join(", ", target.Rids)}.", nameof(rid));
        }

        string prebuilt = Prebuilt(rid);
        if (!File.Exists(prebuilt))
        {
            throw new InvalidOperationException($"This server has no Dampf for {rid}: it comes with the server's Docker image (in {options.DampfDirectory}).");
        }

        var branding = new Branding { App = target.Name, DisplayName = target.DisplayName, ServerUrl = serverUrl.AbsoluteUri, PublicKey = Convert.ToBase64String(signer.PublicKey) };
        byte[] trailer = BrandingTrailer.For(branding);
        string version = DampfVersion;
        var source = new FileInfo(prebuilt);
        string key = Key(rid, version, source, trailer);
        string folder = System.IO.Path.Combine(options.DataDirectory, "server", "dampf", rid, key);
        if (TryLoad(folder) is { } done)
        {
            _status[(target.Name, rid)] = "ready";
            return Task.FromResult(done);
        }

        // Made for the server, not for the one request that asked: a visitor who closes the page must not stop it.
        var job = _jobs.GetOrAdd(folder, k => Task.Run(async () =>
        {
            try
            {
                return await MakeAsync(target, rid, prebuilt, trailer, version, folder);
            }
            finally
            {
                _jobs.TryRemove(k, out _);
            }
        }, CancellationToken.None));
        return job.WaitAsync(token);
    }

    /// <summary>Signed facts about a Dampf, for the self-update of the ones that are already out there.</summary>
    /// <param name="app">The name it is signed for: "dampf", or a game's (its retired downloader turns into Dampf).</param>
    public DownloaderInfo Describe(string app, string rid, BuiltDownloader built) => new()
    {
        Version = built.Version,
        Size = built.Size,
        Sha256 = built.Sha256,
        Signature = Convert.ToBase64String(signer.Sign(Encoding.UTF8.GetBytes(DownloaderInfo.SignedText(app, rid, built.Version, built.Size, built.Sha256)))),
    };

    /// <summary>
    /// Removes what the server built before Dampf came prebuilt: server/downloaders (the games' own downloaders and
    /// Dampf, compiled on the server), which can be hundreds of megabytes.
    /// </summary>
    public void RemoveOldBuilds()
    {
        string old = System.IO.Path.Combine(options.DataDirectory, "server", "downloaders");
        try
        {
            if (Directory.Exists(old))
            {
                Directory.Delete(old, recursive: true);
                log.LogInformation("Removed {Folder}: Dampf comes prebuilt now, and the games' own downloaders are retired", old);
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            log.LogWarning("Could not remove {Folder}: {Message}", old, e.Message);
        }
    }

    private static string Key(string rid, string version, FileInfo prebuilt, byte[] trailer)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        hash.AppendData(Encoding.UTF8.GetBytes($"{version}\n{rid}\n{prebuilt.Length}\n{prebuilt.LastWriteTimeUtc.Ticks}\n"));
        hash.AppendData(trailer);
        return Convert.ToHexStringLower(hash.GetHashAndReset())[..16];
    }

    private static BuiltDownloader? TryLoad(string folder)
    {
        string meta = System.IO.Path.Combine(folder, "dampf.json");
        if (!File.Exists(meta))
        {
            return null;
        }

        try
        {
            var built = JsonSerializer.Deserialize(File.ReadAllText(meta), ServerJson.Default.BuiltDownloader);
            return built != null && File.Exists(built.Path) ? built : null;
        }
        catch (Exception e) when (e is JsonException or IOException)
        {
            return null;
        }
    }

    /// <summary>Copies the prebuilt program, puts the details at its end, and notes its size and hash.</summary>
    private async Task<BuiltDownloader> MakeAsync(DownloaderTarget target, string rid, string prebuilt, byte[] trailer, string version, string folder)
    {
        _status[(target.Name, rid)] = "building";
        try
        {
            string work = folder + ".work";
            Directory.CreateDirectory(work);
            string file = System.IO.Path.Combine(work, FileNameFor(target, rid));
            await using (var output = new FileStream(file, FileMode.Create, FileAccess.Write))
            {
                await using (var input = File.OpenRead(prebuilt))
                {
                    await input.CopyToAsync(output);
                }

                await output.WriteAsync(trailer);
            }

            byte[] sha;
            await using (var stream = File.OpenRead(file))
            {
                sha = await SHA256.HashDataAsync(stream);
            }

            if (Directory.Exists(folder))
            {
                Directory.Delete(folder, recursive: true);
            }

            Directory.Move(work, folder);
            string path = System.IO.Path.Combine(folder, FileNameFor(target, rid));
            var built = new BuiltDownloader(path, FileNameFor(target, rid), version, new FileInfo(path).Length, Convert.ToHexStringLower(sha));
            await File.WriteAllTextAsync(System.IO.Path.Combine(folder, "dampf.json"), JsonSerializer.Serialize(built, ServerJson.Default.BuiltDownloader));
            DeleteOlder(folder);
            _status[(target.Name, rid)] = "ready";
            log.LogInformation("Made Dampf {Version} for {Rid} with this server's details", version, rid);
            return built;
        }
        catch (Exception e)
        {
            _status[(target.Name, rid)] = "failed: " + e.Message;
            log.LogError(e, "Making Dampf for {Rid} failed", rid);
            throw;
        }
    }

    /// <summary>"Dampf.exe" (Windows) or "Dampf" (Linux).</summary>
    public static string FileNameFor(DownloaderTarget target, string rid) => rid.StartsWith("win", StringComparison.Ordinal) ? "Dampf.exe" : "Dampf";

    /// <summary>Removes the copies of the same system with another key (an older version or another address).</summary>
    private static void DeleteOlder(string keep)
    {
        foreach (var dir in Directory.EnumerateDirectories(System.IO.Path.GetDirectoryName(keep)!).Where(d => d != keep))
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
}
