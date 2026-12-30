using System.Reflection;
using System.Text.Json;
using DeveUpdater.Core;
using DeveUpdater.Core.Client;

namespace DeveUpdater.Client;

/// <summary>
/// Who this downloader is for: the app, its name, the server and the server's key. A downloader built by the server has
/// all of it embedded (branding.json); a development build takes it from the command line:
/// <c>--server http://localhost:8080 --app game1 [--key base64] [--dir folder]</c>.
/// </summary>
public sealed record ClientContext
{
    public required string App { get; init; }

    public required string DisplayName { get; init; }

    public required Uri Server { get; init; }

    /// <summary>The server's public key, or null in a development build without --key (then it is asked from the server).</summary>
    public byte[]? PublicKey { get; init; }

    /// <summary>Whether this is a downloader built by the server (it then also updates itself).</summary>
    public bool Branded { get; init; }

    /// <summary>An install folder given on the command line, which wins over the saved one.</summary>
    public string? InstallDirectoryOverride { get; init; }

    /// <summary>
    /// The command line this downloader was started with. Its new version is started with it too, so a first run with
    /// --dir E:\Game still uses that folder after updating itself.
    /// </summary>
    public IReadOnlyList<string> Arguments { get; init; } = [];

    /// <summary>
    /// Why this downloader's new version could not take its place, when it was started again because of that (see
    /// <see cref="SelfUpdate.FailedSwitch"/>). It then does not update itself in this run, so it cannot download and
    /// restart forever.
    /// </summary>
    public string? SelfUpdateFailed { get; init; }

    /// <summary>This program's version (the server's version when it built it; 1.0.0 in development).</summary>
    public static string Version { get; } = typeof(ClientContext).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion.Split('+')[0] ?? "1.0.0";

    private readonly string? _settingsPath;

    /// <summary>Where this downloader keeps its own settings: %LOCALAPPDATA%\DeveUpdater\{app}\settings.json.</summary>
    public string SettingsPath
    {
        get => _settingsPath ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData, Environment.SpecialFolderOption.Create), "DeveUpdater", App, "settings.json");
        init => _settingsPath = value;
    }

    /// <summary>
    /// Whether this program is Dampf (every game of the server in one app) rather than one game's downloader: the
    /// server builds Dampf under the reserved app name <see cref="Core.Dampf.Name"/>.
    /// </summary>
    public bool IsDampf => App == Core.Dampf.Name;

    /// <summary>
    /// The folder Dampf installs games into (each in a subfolder named after it), for a game managed by Dampf; null
    /// for a game's own downloader. It is then the default install folder.
    /// </summary>
    public string? Library { get; init; }

    /// <summary>
    /// For a game in Dampf: Dampf's ticket as it is now (it changes when the player signs in again), sent with every
    /// request about the game; the server shows nothing about a game without it.
    /// </summary>
    public Func<string?>? Ticket { get; init; }

    /// <summary>The folder this downloader program is in (null for a development build started through dotnet).</summary>
    public string? ProgramDirectory { get; init; } = SelfUpdate.Program is { } program ? Path.GetDirectoryName(program) : null;

    /// <summary>The game's name as a folder name.</summary>
    private string FolderName => string.Concat(DisplayName.Select(c => Path.GetInvalidFileNameChars().Contains(c) || c is ':' or '*' or '?' or '"' or '<' or '>' or '|' ? '_' : c)).Trim(' ', '.') is { Length: > 0 } n ? n : App;

    /// <summary>
    /// The default install folder: the folder the downloader is in, so "make a folder, put the downloader in it, run
    /// it" installs the game right there. Run from Downloads, the Desktop, Documents or the home folder itself, it uses
    /// a subfolder named after the game instead (so the game's files do not end up loose between other downloads).
    /// A development build uses %LOCALAPPDATA%\Programs\{name} (~/.local/share/{name} elsewhere).
    /// </summary>
    public string DefaultInstallDirectory
    {
        get
        {
            if (Library != null)
            {
                return Path.Combine(Library, FolderName);
            }

            if (ProgramDirectory is { } here)
            {
                string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
                string[] shared = [home, Path.Combine(home, "Downloads"), Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments)];
                bool isShared = shared.Any(s => s.Length > 0 && string.Equals(Path.TrimEndingDirectorySeparator(Path.GetFullPath(s)), Path.TrimEndingDirectorySeparator(Path.GetFullPath(here)), OperatingSystem.IsLinux() ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase));
                return isShared ? Path.Combine(here, FolderName) : here;
            }

            string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData, Environment.SpecialFolderOption.Create);
            return OperatingSystem.IsWindows() ? Path.Combine(local, "Programs", FolderName) : Path.Combine(local, FolderName);
        }
    }

    /// <summary>
    /// The install folder, in this order: the command line's; the downloader's own folder when the game is installed
    /// there; the folder the game was last installed to or the player chose (so downloading the downloader again does
    /// not start a second install); otherwise <see cref="DefaultInstallDirectory"/>.
    /// </summary>
    public string InstallDirectory
    {
        get
        {
            if (InstallDirectoryOverride != null)
            {
                return InstallDirectoryOverride;
            }

            if (ProgramDirectory is { } here && File.Exists(Path.Combine(here, ".deveupdater", "installed.json")))
            {
                return here;
            }

            return ClientSettings.Load(SettingsPath).InstallDirectory ?? DefaultInstallDirectory;
        }
    }

    /// <summary>Remembers <paramref name="folder"/> as the install folder (after choosing it, and after installing there).</summary>
    public void RememberInstallDirectory(string folder)
    {
        if (RemembersInstallDirectory)
        {
            Remember(s => s with { InstallDirectory = folder });
        }
    }

    /// <summary>
    /// Whether the install folder is remembered (a game's own downloader: yes). Dampf decides it from its games folder
    /// every time, so no full path ends up in its files (its folder can be moved).
    /// </summary>
    public bool RemembersInstallDirectory { get; init; } = true;

    /// <summary>Whether the player chose to keep this downloader rather than switch to one made for their processor.</summary>
    public bool KeepsThisDownloader => ClientSettings.Load(SettingsPath).KeepDownloader == System.Runtime.InteropServices.RuntimeInformation.RuntimeIdentifier;

    /// <summary>Remembers that the player keeps this downloader (they are not asked about switching again).</summary>
    public void RememberKeepThisDownloader() => Remember(s => s with { KeepDownloader = System.Runtime.InteropServices.RuntimeInformation.RuntimeIdentifier });

    /// <summary>The system whose build the player chose while the game has none for their PC (see <see cref="ClientSettings.OtherBuild"/>).</summary>
    public string? OtherBuild => ClientSettings.Load(SettingsPath).OtherBuild;

    /// <summary>Remembers that the player wants the build of <paramref name="platform"/> while there is none for their PC.</summary>
    public void RememberOtherBuild(string platform) => Remember(s => s with { OtherBuild = platform });

    private void Remember(Func<ClientSettings, ClientSettings> change)
    {
        try
        {
            change(ClientSettings.Load(SettingsPath)).Save(SettingsPath);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // Only a convenience.
        }
    }

    /// <summary>
    /// The branding the server put at the end of this program (see <see cref="BrandingTrailer"/>: how Dampf gets its
    /// server's address and key), the one built in (a program the server compiled), or the command line; null with a
    /// reason when none says which server to use.
    /// </summary>
    /// <param name="program">This program's file (tests give another); default: the running one.</param>
    public static ClientContext? Create(string[] args, out string? problem, string? program = null)
    {
        problem = null;
        string? Arg(string name) => args.SkipWhile(a => a != name).Skip(1).FirstOrDefault();
        string? dir = Arg("--dir");
        if ((BrandingTrailer.Read(program ?? Environment.ProcessPath) ?? BuiltIn()) is { } branding)
        {
            return new ClientContext
            {
                App = branding.App,
                DisplayName = branding.DisplayName,
                Server = new Uri(branding.ServerUrl),
                PublicKey = Convert.FromBase64String(branding.PublicKey),
                Branded = true,
                InstallDirectoryOverride = dir,
                Arguments = args,
            };
        }

        static Branding? BuiltIn()
        {
            using var stream = typeof(ClientContext).Assembly.GetManifestResourceStream("DeveUpdater.Branding.json");
            return stream == null ? null : JsonSerializer.Deserialize(stream, DeveUpdaterJson.Default.Branding);
        }

        if (Arg("--server") is not { } server || Arg("--app") is not { } app)
        {
            problem = "This downloader was not made by a DeveUpdater server, so it does not know which game to get. Download it from the server's page, or start it with --server <address> --app <name>.";
            return null;
        }

        return new ClientContext
        {
            App = app,
            DisplayName = Arg("--name") ?? app,
            Server = new Uri(server),
            PublicKey = Arg("--key") is { } key ? Convert.FromBase64String(key) : null,
            InstallDirectoryOverride = dir,
            Arguments = args,
        };
    }

    /// <summary>The server's key: the embedded one, or (development builds only) the one the server reports.</summary>
    public async Task<byte[]> PublicKeyAsync(CancellationToken token)
    {
        if (PublicKey != null)
        {
            return PublicKey;
        }

        using var http = new HttpClient { BaseAddress = Server, Timeout = TimeSpan.FromSeconds(30) };
        return Convert.FromBase64String((await http.GetStringAsync("api/key", token).ConfigureAwait(false)).Trim());
    }

    /// <summary>The program's icon (the app's, when the server built it).</summary>
    public static Stream? Icon() => typeof(ClientContext).Assembly.GetManifestResourceStream("DeveUpdater.Icon.ico");
}
