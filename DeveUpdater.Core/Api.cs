using System.Text.Json;
using System.Text.Json.Serialization;

namespace DeveUpdater.Core;

/// <summary>What the server says about an app: <c>GET /api/apps/{app}</c>.</summary>
public sealed record AppInfo
{
    /// <summary>The app's folder name, used in every URL.</summary>
    public required string Name { get; init; }

    public required string DisplayName { get; init; }

    /// <summary>"ready" (a build can be downloaded), "empty" (no build has been published yet).</summary>
    public required string Status { get; init; }

    /// <summary>The current build (see <see cref="Index.BuildIndex.Fingerprint"/>), or null without one.</summary>
    public string? Fingerprint { get; init; }

    /// <summary>The system that build is for (see <see cref="Platforms"/>): "win-x64", "linux-x64", ….</summary>
    public string? Platform { get; init; }

    /// <summary>
    /// The systems the app has a build for. When there is none for the system that was asked for (Status "empty"), a
    /// downloader can offer one of these that runs there with help (see <see cref="Platforms.Alternative"/>).
    /// </summary>
    public IReadOnlyList<string>? Systems { get; init; }

    public long TotalSize { get; init; }

    public int FileCount { get; init; }

    public DateTimeOffset? PublishedAt { get; init; }

    /// <summary>What the server is doing with the app right now, in words ("Receiving files …", "Preparing the new build …").</summary>
    public string? Activity { get; init; }

    /// <summary>
    /// A new build is being uploaded right now. Downloaders that have not started yet wait for it instead of fetching
    /// the build that is about to be replaced.
    /// </summary>
    public bool NewBuildComing { get; init; }

    /// <summary>How far that upload is, 0–1.</summary>
    public double? NewBuildProgress { get; init; }

    /// <summary>
    /// The app's ignore list (.dupignore), or null. Downloaders never delete or repair files that match it: the game
    /// writes them (saves, logs, settings), also when an older build still contained them.
    /// </summary>
    public string? Ignore { get; init; }
}

/// <summary>
/// How an update session is going, sent by the downloader every few seconds and at the end:
/// <c>POST /api/apps/{app}/sessions/{id}</c>. Only numbers about the update; nothing about the player.
/// </summary>
public sealed record SessionReport
{
    public string ClientVersion { get; init; } = string.Empty;

    /// <summary>The player's system (see <see cref="Platforms.Current"/>), e.g. "win-arm64".</summary>
    public string? Platform { get; init; }

    /// <summary>The build the player had (null for a first install).</summary>
    public string? FromFingerprint { get; init; }

    public string ToFingerprint { get; init; } = string.Empty;

    /// <summary>"checking", "scanning", "downloading", "building", "installing", "done", "failed" or "cancelled".</summary>
    public string State { get; init; } = string.Empty;

    /// <summary>Size of the whole build.</summary>
    public long BuildBytes { get; init; }

    public long BytesToDownload { get; init; }

    public long BytesDownloaded { get; init; }

    public int BlocksTotal { get; init; }

    /// <summary>Blocks found in the player's own files (not downloaded).</summary>
    public int BlocksLocal { get; init; }

    public int BlocksToDownload { get; init; }

    public int FilesChanged { get; init; }

    public long DurationMs { get; init; }

    /// <summary>Why it failed, for the log.</summary>
    public string? Message { get; init; }

    public static readonly string[] FinalStates = ["done", "failed", "cancelled"];

    [JsonIgnore]
    public bool IsFinal => FinalStates.Contains(State);
}

/// <summary>The newest downloader the server can hand out: <c>GET /api/apps/{app}/downloader/{rid}/info</c>.</summary>
public sealed record DownloaderInfo
{
    public required string Version { get; init; }

    public long Size { get; init; }

    /// <summary>SHA-256 of the file, lowercase hex.</summary>
    public required string Sha256 { get; init; }

    /// <summary>Base64 signature of <see cref="SignedText"/> by the server's key.</summary>
    public required string Signature { get; init; }

    /// <summary>The text that is signed: app, runtime, version, size and SHA-256, one per line.</summary>
    public static string SignedText(string app, string rid, string version, long size, string sha256) => $"{app}\n{rid}\n{version}\n{size}\n{sha256}";
}

/// <summary>What a branded downloader knows about its app (embedded in it when the server builds it).</summary>
public sealed record Branding
{
    public required string App { get; init; }

    public required string DisplayName { get; init; }

    /// <summary>The server's public address, e.g. https://updates.example.com/.</summary>
    public required string ServerUrl { get; init; }

    /// <summary>The server's public key (SubjectPublicKeyInfo, base64), see <see cref="Index.BuildSigner"/>.</summary>
    public required string PublicKey { get; init; }
}

/// <summary>JSON for everything above, generated at compile time (works in trimmed programs).</summary>
[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, UseStringEnumConverter = true, WriteIndented = true, ReadCommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true, DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(AppInfo))]
[JsonSerializable(typeof(List<AppInfo>))]
[JsonSerializable(typeof(SessionReport))]
[JsonSerializable(typeof(DownloaderInfo))]
[JsonSerializable(typeof(Branding))]
[JsonSerializable(typeof(Publishing.AppSettings))]
[JsonSerializable(typeof(Publishing.CurrentBuildRecord))]
[JsonSerializable(typeof(Client.InstallState))]
[JsonSerializable(typeof(Client.SwapJournal))]
[JsonSerializable(typeof(Client.ClientSettings))]
[JsonSerializable(typeof(Uploading.ServerInfo))]
[JsonSerializable(typeof(Uploading.UploadStatus))]
[JsonSerializable(typeof(Uploading.UploadPreview))]
public sealed partial class DeveUpdaterJson : JsonSerializerContext;
