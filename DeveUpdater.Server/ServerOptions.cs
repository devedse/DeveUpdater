using System.Globalization;
using DeveUpdater.Core.Index;

namespace DeveUpdater.Server;

/// <summary>
/// The server's settings, from environment variables (docker-compose) or appsettings. Everything has a default.
/// </summary>
/// <remarks>
/// <code>
/// DATA_DIR                 /data         incoming/, apps/ and server/ live here
/// PUBLIC_BASE_URL          (request)     the address players use, put into Dampf
/// SETTLE_SECONDS           60            how long incoming/{app} must be unchanged before it is published
/// SCAN_INTERVAL_SECONDS    5             how often incoming/ is looked at
/// BLOCK_SIZE               64KiB         block size of new builds (changing it changes every fingerprint)
/// ADMIN_PASSWORD(_FILE)    (none)        protects the dashboard
/// DAMPF_PASSWORD(_FILE)    (none)        the password players enter once in Dampf (the app with every game) to see the games
/// DAMPF_DIR                (in image)    Dampf, prebuilt per system: {dir}/{rid}/Dampf(.exe), and version.txt
/// UPLOADER_DIR             (in image)    the command line tool per system, {dir}/{rid}/deveupdater(.exe), offered for download
/// </code>
/// </remarks>
public sealed class ServerOptions
{
    public string DataDirectory { get; init; } = "/data";

    public Uri? PublicBaseUrl { get; init; }

    public TimeSpan Settle { get; init; } = TimeSpan.FromSeconds(60);

    public TimeSpan ScanInterval { get; init; } = TimeSpan.FromSeconds(5);

    public int BlockSize { get; init; } = BuildIndex.DefaultBlockSize;

    public string? AdminPassword { get; init; }

    /// <summary>
    /// The password players enter in Dampf to see the list of games (see <see cref="Core.Dampf"/>); null: Dampf cannot
    /// sign in. Not the admin password: whoever has this one can only see and download games.
    /// </summary>
    public string? DampfPassword { get; init; }

    /// <summary>
    /// HIDDEN_GAMES_PASSWORD: the third password, for the games that are hidden from players. Dampf shows those only with
    /// this one (it asks for it in its hidden mode); null: only the admin sees hidden games.
    /// </summary>
    public string? HiddenGamesPassword { get; init; }

    /// <summary>DAMPF_DIR: Dampf, built for every system with the server's image (see <see cref="DownloaderBuilder"/>).</summary>
    public string DampfDirectory { get; init; } = Path.Combine(AppContext.BaseDirectory, "dampf");

    /// <summary>
    /// DOWNLOADER_RIDS: the systems the games' own downloaders were built for. Read but no longer used (those are
    /// retired; Dampf is built for every system), so an old docker-compose.yml that sets it still starts.
    /// </summary>
    public IReadOnlyList<string> DownloaderRids { get; init; } = ["win-x64", "linux-x64"];

    /// <summary>The command line tool per system ({dir}/{rid}/deveupdater(.exe)); in the image: /app/uploader.</summary>
    public string? UploaderDirectory { get; init; }

    /// <summary>Whether the background watcher runs (tests drive publishing themselves).</summary>
    public bool RunWatcher { get; init; } = true;

    public static ServerOptions FromConfiguration(IConfiguration config)
    {
        static string? Secret(IConfiguration config, string name)
        {
            string? value = config[name];
            if (string.IsNullOrEmpty(value) && config[name + "_FILE"] is { Length: > 0 } file && File.Exists(file))
            {
                value = File.ReadAllText(file).Trim();
            }

            return string.IsNullOrEmpty(value) ? null : value;
        }

        string? password = Secret(config, "ADMIN_PASSWORD");

        return new ServerOptions
        {
            DataDirectory = config["DATA_DIR"] is { Length: > 0 } data ? data : (Directory.Exists("/data") ? "/data" : Path.GetFullPath("data")),
            PublicBaseUrl = config["PUBLIC_BASE_URL"] is { Length: > 0 } url ? new Uri(url.EndsWith('/') ? url : url + "/") : null,
            Settle = TimeSpan.FromSeconds(double.Parse(config["SETTLE_SECONDS"] ?? "60", CultureInfo.InvariantCulture)),
            ScanInterval = TimeSpan.FromSeconds(double.Parse(config["SCAN_INTERVAL_SECONDS"] ?? "5", CultureInfo.InvariantCulture)),
            BlockSize = ParseSize(config["BLOCK_SIZE"] ?? "64KiB"),
            AdminPassword = password,
            DampfPassword = Secret(config, "DAMPF_PASSWORD"),
            HiddenGamesPassword = Secret(config, "HIDDEN_GAMES_PASSWORD"),
            DampfDirectory = config["DAMPF_DIR"] is { Length: > 0 } dampf ? dampf : Path.Combine(AppContext.BaseDirectory, "dampf"),
            DownloaderRids = (config["DOWNLOADER_RIDS"] ?? "win-x64,linux-x64").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries),
            UploaderDirectory = config["UPLOADER_DIR"] is { Length: > 0 } uploader ? uploader : Path.Combine(AppContext.BaseDirectory, "uploader"),
        };
    }

    /// <summary>"65536", "64KiB", "64KB", "1MiB" → bytes (KB and KiB both mean 1024 here).</summary>
    public static int ParseSize(string text)
    {
        string t = text.Trim().ToUpperInvariant().Replace("IB", "B", StringComparison.Ordinal);
        long factor = t.EndsWith("KB", StringComparison.Ordinal) ? 1024 : t.EndsWith("MB", StringComparison.Ordinal) ? 1024 * 1024 : 1;
        string number = factor == 1 ? t.TrimEnd('B') : t[..^2];
        return (int)(long.Parse(number.Trim(), CultureInfo.InvariantCulture) * factor);
    }
}
