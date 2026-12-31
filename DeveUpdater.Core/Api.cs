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

    /// <summary>
    /// A short fingerprint of the game's icon, in Dampf's list of games: it changes when the icon does (a new icon.ico,
    /// or a build whose program has another icon), so Dampf fetches the icon again then, and only then.
    /// </summary>
    public string? Icon { get; init; }

    /// <summary>
    /// In Dampf's list of games: a short fingerprint of the game's own sound (which Dampf plays after its toot when the
    /// game is installed or updated), or null when it has none. Dampf fetches the sound when this changes.
    /// </summary>
    public string? Sound { get; init; }

    /// <summary>
    /// Hidden from players: only Dampf with the password for hidden games (and the admin) sees the game. Only in the
    /// list for those.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool Hidden { get; init; }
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

/// <summary>
/// Dampf: one program that installs, updates and starts every game on the server. The server builds it like a game's
/// downloader, under the reserved app name <see cref="Name"/> (so it updates itself the same way), for every system.
/// Players sign in once with the server's Dampf password (DAMPF_PASSWORD) to see the list of games.
/// </summary>
/// <remarks>
/// <code>
/// POST api/dampf/sign-in                ← DampfSignIn → DampfTicket; 401 wrong password; 503 no DAMPF_PASSWORD set
/// POST api/dampf/hidden-games/sign-in   ← DampfSignIn with HIDDEN_GAMES_PASSWORD → DampfTicket that shows hidden games too
/// GET  api/dampf/games?platform={system}  with "Authorization: Bearer {ticket}" → AppInfo per game (401: sign in again)
/// GET  api/apps/dampf/downloader/{rid}/info, download/dampf/{rid}: Dampf itself, as for a game's downloader
/// </code>
/// </remarks>
public static class Dampf
{
    /// <summary>The app name Dampf is built and updated under; no game can have it.</summary>
    public const string Name = "dampf";

    public const string DisplayName = "Dampf";

    /// <summary>
    /// The ticket for <paramref name="password"/>: what the server hands out at sign-in and Dampf keeps (not the
    /// password itself). It follows from the password, so a new password makes every old ticket invalid.
    /// </summary>
    public static string TicketFor(string password)
        => Convert.ToHexStringLower(System.Security.Cryptography.HMACSHA256.HashData(System.Text.Encoding.UTF8.GetBytes(password), "Dampf ticket"u8));

    /// <summary>
    /// The ticket for the password for hidden games (HIDDEN_GAMES_PASSWORD): it shows every game, the hidden ones too.
    /// Made differently from <see cref="TicketFor"/>, so the same password for both would still not show hidden games
    /// to whoever signs in with the Dampf password.
    /// </summary>
    public static string HiddenTicketFor(string password)
        => Convert.ToHexStringLower(System.Security.Cryptography.HMACSHA256.HashData(System.Text.Encoding.UTF8.GetBytes(password), "Dampf ticket for hidden games"u8));
}

/// <summary>Dampf's sign-in: the server's Dampf password.</summary>
public sealed record DampfSignIn
{
    public required string Password { get; init; }
}

/// <summary>The answer to a good sign-in: the ticket to send with every list of games (see <see cref="Dampf.TicketFor"/>).</summary>
public sealed record DampfTicket
{
    public required string Ticket { get; init; }
}

/// <summary>
/// What the uploader changes about a game (PUT api/admin/apps/{game}/settings): what is set here is saved into its
/// settings.json, the rest stays. <see cref="Launch"/> is for the build of <see cref="Platform"/> (the one uploaded).
/// </summary>
public sealed record AppSettingsChange
{
    /// <summary>The name players see.</summary>
    public string? DisplayName { get; init; }

    /// <summary>The system whose build <see cref="Launch"/> is for (win-x64, linux-x64, …).</summary>
    public string? Platform { get; init; }

    /// <summary>The program that starts the game, as a path in the build ("MyGame.exe", "Binaries/Win64/MyGame.exe").</summary>
    public string? Launch { get; init; }

    /// <summary>Hide the game from players (true) or show it again (false); null leaves it as it is.</summary>
    public bool? Hidden { get; init; }
}

/// <summary>Dampf's news (GET api/dampf/news): the number of the latest; it goes up whenever something Dampf shows changed.</summary>
public sealed record DampfNewsInfo
{
    public long Version { get; init; }
}

/// <summary>JSON for everything above, generated at compile time (works in trimmed programs).</summary>
[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, UseStringEnumConverter = true, WriteIndented = true, ReadCommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true, DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(AppInfo))]
[JsonSerializable(typeof(List<AppInfo>))]
[JsonSerializable(typeof(SessionReport))]
[JsonSerializable(typeof(DownloaderInfo))]
[JsonSerializable(typeof(Branding))]
[JsonSerializable(typeof(DampfSignIn))]
[JsonSerializable(typeof(DampfTicket))]
[JsonSerializable(typeof(AppSettingsChange))]
[JsonSerializable(typeof(DampfNewsInfo))]
[JsonSerializable(typeof(Publishing.AppSettings))]
[JsonSerializable(typeof(Publishing.CurrentBuildRecord))]
[JsonSerializable(typeof(Client.InstallState))]
[JsonSerializable(typeof(Client.SwapJournal))]
[JsonSerializable(typeof(Client.ClientSettings))]
[JsonSerializable(typeof(Uploading.ServerInfo))]
[JsonSerializable(typeof(Uploading.UploadStatus))]
[JsonSerializable(typeof(Uploading.UploadPreview))]
public sealed partial class DeveUpdaterJson : JsonSerializerContext;
