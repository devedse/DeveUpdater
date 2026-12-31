using DeveUpdater.Core;
using DeveUpdater.Core.Client;

namespace DeveUpdater.Cli;

/// <summary>
/// <code>
/// deveupdater check   --server URL --app NAME --dir FOLDER [--key BASE64] [--dampf-password PASSWORD]
/// deveupdater update  --server URL --app NAME --dir FOLDER [--key BASE64] [--dampf-password PASSWORD] [--check-all-files]
/// deveupdater play    --dir FOLDER
/// deveupdater upload  --server URL --app NAME [--dir BUILD]
/// deveupdater verify  --dir FOLDER
/// </code>
/// <para>Without --key the server's key is fetched from the server itself (fine on your own network; a branded
/// downloader has the key built in instead). An option the command does not take is refused rather than ignored (a
/// misspelled --dry-run must not upload for real). Exit codes: 0 done / up to date, 1 failed, 2 wrong arguments, 3 an
/// update is available (check only).</para>
/// </summary>
public static class Program
{
    private const string Help = """
        deveupdater check   --server URL --app NAME --dir FOLDER [--key BASE64] [--platform SYSTEM] [--dampf-password PASSWORD]
        deveupdater update  --server URL --app NAME --dir FOLDER [--key BASE64] [--check-all-files] [--platform SYSTEM] [--dampf-password PASSWORD]
        deveupdater play    --dir FOLDER
        deveupdater upload  --server URL --app NAME [--dir BUILD] [--platform SYSTEM [--force]] [--no-compression]
                            [--launch PATH] [--icon FILE] [--name "NAME PLAYERS SEE"] [--sound FILE.wav]
                            [--ignore-file FILE] [--hidden yes|no]
        deveupdater verify  --dir FOLDER

        --dry-run (update, upload)   only say what would happen, per file; change nothing
                                     (exit code 3 when something would change)
        --all                        with --dry-run: also list the unchanged files
        --platform SYSTEM            upload: the system this is the build of: win-x64, win-arm64, linux-x64
                                     or linux-arm64. Without it, deveupdater reads it from the game's program
                                     (Game.exe, Game.x86_64). A PC gets the build for its system.
                                     check, update: install the build for another system than this PC's ({Platforms.Current})
        --force                      upload: also when --platform and the game's program disagree
        --password PASSWORD          upload: the server's UPLOADER_PASSWORD. Better: set DEVEUPDATER_PASSWORD, or leave
                                     both out and type it when asked (on the command line it shows in the process
                                     list and the shell history)
        --dampf-password PASSWORD    check, update: the server's Dampf password (the games are only for Dampf).
                                     Better: set DEVEUPDATER_DAMPF_PASSWORD
        --launch PATH                upload: the program that starts the game, as a path in BUILD (MyGame.exe,
                                     Binaries/Win64/MyGame.exe). Kept for this system's build; without it, the
                                     one at the top of BUILD (the upload stops when it cannot tell which)
        --icon FILE                  upload: the game's icon, an .ico or a .png (square, 256x256); without it, the
                                     icon of the program that starts the game
        --name "NAME PLAYERS SEE"    upload: the game's name as players see it in Dampf; without it, NAME
        --sound FILE.wav             upload: the game's own sound, played in Dampf after its toot when the game is
                                     installed or updated (a .wav file of at most 15 seconds); --sound none removes it
        --ignore-file FILE           upload: the game's ignore list: files the game writes while it runs (saves,
                                     settings, logs), never part of the build nor touched on players' PCs. Without
                                     it, a .dupignore at the top of BUILD is used (and is not part of the build)
        --hidden yes|no              upload: hide the game from players (yes): Dampf shows it only in its hidden
                                     mode. Set before the upload starts, so a new game is never seen. Showing a
                                     hidden game again (no) is for the server's admin only (the ADMIN_PASSWORD,
                                     or the dashboard). Without it: as it is

        check    says whether FOLDER has the server's current build (exit code 3 when not)
        update   installs or updates FOLDER, downloading only the parts it does not have yet
                 (waits while a new build is being uploaded)
        play     starts the installed program
        verify   reads every installed file and reports damaged and missing ones (and files the
                 downloader did not install); repairs nothing, needs no server (exit code 3 on problems)
        upload   makes BUILD (default: the current folder) the server's new build of NAME, sending only
                 what the server does not have yet. It needs the server's UPLOADER_PASSWORD: set the
                 DEVEUPDATER_PASSWORD environment variable, or type it when asked.
                 deveupdater itself and .deveupdater folders are left out.

        An option a command does not take is refused (exit code 2), so a typo never goes unnoticed.
        """;

    /// <summary>
    /// Per command, the options that take a value and the ones that do not. Anything else is refused: an ignored typo
    /// can do harm (upload --dryrun would upload for real).
    /// </summary>
    private static readonly Dictionary<string, (string[] Values, string[] Flags)> Commands = new()
    {
        ["check"] = (["--server", "--app", "--dir", "--key", "--platform", "--dampf-password"], []),
        ["update"] = (["--server", "--app", "--dir", "--key", "--platform", "--dampf-password"], ["--check-all-files", "--dry-run", "--all"]),
        ["play"] = (["--dir"], []),
        ["verify"] = (["--dir"], []),
        ["upload"] = (["--server", "--app", "--dir", "--password", "--platform", "--launch", "--icon", "--name", "--sound", "--ignore-file", "--hidden"], ["--no-compression", "--dry-run", "--all", "--force"]),
    };

    /// <summary>What goes after an option that takes a value, in messages.</summary>
    private static string ValueOf(string option) => option switch
    {
        "--server" => "URL",
        "--app" => "NAME",
        "--dir" => "FOLDER",
        "--key" => "BASE64",
        "--platform" => "SYSTEM",
        "--password" or "--dampf-password" => "PASSWORD",
        "--launch" => "PATH",
        "--icon" => "FILE",
        "--sound" => "FILE.wav",
        "--ignore-file" => "FILE",
        "--hidden" => "yes|no",
        "--name" => "\"NAME PLAYERS SEE\"",
        _ => "VALUE",
    };

    /// <summary>Set while the password is typed: Ctrl+C then simply ends the program (there is nothing to stop yet).</summary>
    private static volatile bool s_askingPassword;

    public static async Task<int> Main(string[] args)
    {
        if (args.Length == 0 || args[0] is "help" || args.Contains("-h") || args.Contains("--help"))
        {
            Console.WriteLine(Help.Replace("{Platforms.Current}", Platforms.Current, StringComparison.Ordinal));
            return args.Length == 0 ? 2 : 0;
        }

        string command = args[0];
        if (!Commands.TryGetValue(command, out var allowed))
        {
            Console.Error.WriteLine($"Unknown command '{command}'. Use check, update, play, verify or upload (deveupdater --help says more).");
            return 2;
        }

        var values = new Dictionary<string, string>();
        var flags = new HashSet<string>();
        if (Parse(args, allowed, values, flags) is { } wrong)
        {
            Console.Error.WriteLine(wrong);
            return 2;
        }

        string? dir = values.GetValueOrDefault("--dir") ?? (command == "upload" ? Directory.GetCurrentDirectory() : null);
        if (dir == null)
        {
            Console.Error.WriteLine("--dir is required.");
            return 2;
        }

        using var cancel = new CancellationTokenSource();
        Console.CancelKeyPress += (_, e) =>
        {
            if (!s_askingPassword)
            {
                e.Cancel = true;
                cancel.Cancel();
            }
        };
        try
        {
            return await RunAsync(command, dir, values, flags, cancel.Token);
        }
        catch (OperationCanceledException) when (cancel.IsCancellationRequested)
        {
            Console.Error.WriteLine(command switch
            {
                "update" => "Stopped. What was downloaded so far is kept and used next time.",
                "upload" => "Stopped. Run the same command again to carry on where it stopped.",
                _ => "Stopped.",
            });
            return 1;
        }
        catch (OperationCanceledException)
        {
            Console.Error.WriteLine("The server did not answer in time."); // a request's timeout, not Ctrl+C
            return 1;
        }
        catch (Exception e)
        {
            Console.Error.WriteLine(OneLine(e));
            return 1;
        }
    }

    /// <summary>
    /// Reads the options after the command into <paramref name="values"/> and <paramref name="flags"/>; null when they
    /// are fine, otherwise what is wrong.
    /// </summary>
    private static string? Parse(string[] args, (string[] Values, string[] Flags) allowed, Dictionary<string, string> values, HashSet<string> flags)
    {
        for (int i = 1; i < args.Length; i++)
        {
            string arg = args[i];
            if (allowed.Flags.Contains(arg))
            {
                flags.Add(arg);
            }
            else if (allowed.Values.Contains(arg))
            {
                if (i + 1 >= args.Length || args[i + 1].StartsWith("--", StringComparison.Ordinal))
                {
                    return $"{arg} needs a value: {arg} {ValueOf(arg)}.";
                }

                values[arg] = args[++i];
            }
            else if (arg.StartsWith('-'))
            {
                string takes = string.Join(", ", allowed.Values.Select(v => $"{v} {ValueOf(v)}").Concat(allowed.Flags));
                return $"{args[0]} has no option '{arg}'. It takes: {takes}.";
            }
            else
            {
                return $"Unexpected '{arg}': every value follows its option (for example --dir {arg}).";
            }
        }

        return null;
    }

    /// <summary>An error in one line. A parallel loop's AggregateException says nothing itself: its first inner error does.</summary>
    private static string OneLine(Exception e)
    {
        if (e is AggregateException { InnerExceptions.Count: > 0 } all)
        {
            return OneLine(all.InnerExceptions[0]);
        }

        string message = e.Message.ReplaceLineEndings(" ");
        return e is UpdateException or IOException or UnauthorizedAccessException or HttpRequestException or FormatException or System.ComponentModel.Win32Exception
            ? message
            : $"{e.GetType().Name}: {message}"; // nobody expected it: the kind of error helps to find out why
    }

    private static async Task<int> RunAsync(string command, string dir, Dictionary<string, string> values, HashSet<string> flags, CancellationToken token)
    {
        string? Arg(string name) => values.GetValueOrDefault(name);
        bool Flag(string name) => flags.Contains(name);
        bool dryRun = Flag("--dry-run"), all = Flag("--all");
        if (command == "verify")
        {
            using var local = new UpdateEngine(new UpdateEngineOptions { Server = new Uri("http://localhost/"), App = "-", PublicKey = [], InstallDirectory = dir });
            return await VerifyAsync(local, token);
        }

        if (command == "play")
        {
            using var local = new UpdateEngine(new UpdateEngineOptions { Server = new Uri("http://localhost/"), App = "-", PublicKey = [], InstallDirectory = dir });
            local.FinishInterruptedInstall(); // an install that was interrupted half-way is finished before the game starts
            try
            {
                if (local.Launch() is null)
                {
                    Console.Error.WriteLine("Nothing to start: the installed build does not name a program.");
                    return 1;
                }
            }
            catch (System.ComponentModel.Win32Exception e)
            {
                Console.Error.WriteLine($"The game could not be started: {e.Message}");
                return 1;
            }

            return 0;
        }

        if (Arg("--server") is not { } server || Arg("--app") is not { } app)
        {
            Console.Error.WriteLine("--server and --app are required.");
            return 2;
        }

        if (!Uri.TryCreate(server.EndsWith('/') ? server : server + "/", UriKind.Absolute, out var serverUri) || serverUri.Scheme is not ("http" or "https"))
        {
            Console.Error.WriteLine($"'{server}' is not a server address: use http:// or https:// and the server's name, for example http://localhost:8080.");
            return 2;
        }

        string? typed = Arg("--platform"), platform = null;
        if (typed != null && !Platforms.TryParse(typed, out platform))
        {
            Console.Error.WriteLine($"'{typed}' is not a system: use win-x64, win-arm64, linux-x64 or linux-arm64.");
            return 2;
        }

        if (command == "upload")
        {
            return await UploadAsync(serverUri, app, dir, Arg("--password"), !Flag("--no-compression"), dryRun, all, platform, Flag("--force"), (Arg("--launch"), Arg("--icon"), Arg("--name"), Arg("--sound"), Arg("--ignore-file"), Arg("--hidden")), token);
        }

        platform ??= Platforms.Current;

        byte[] key;
        if (Arg("--key") is { } given)
        {
            try
            {
                key = Convert.FromBase64String(given);
            }
            catch (FormatException)
            {
                Console.Error.WriteLine("--key is not a key: it is the server's public key in base64 (the server's page shows it).");
                return 2;
            }
        }
        else
        {
            using var http = new HttpClient { BaseAddress = serverUri, Timeout = TimeSpan.FromSeconds(30) };
            try
            {
                key = Convert.FromBase64String((await http.GetStringAsync("api/key", token)).Trim());
            }
            catch (HttpRequestException e)
            {
                Console.Error.WriteLine(e.StatusCode is { } status
                    ? $"The server at {serverUri} answered {(int)status} when asked for its key: is it a DeveUpdater server?"
                    : $"Could not reach the server at {serverUri}: {e.Message}");
                return 1;
            }
            catch (FormatException)
            {
                Console.Error.WriteLine($"The server at {serverUri} did not answer with a key: is it a DeveUpdater server?");
                return 1;
            }
        }

        // The server shows a game only to Dampf: signed in with the Dampf password (its ticket goes with every request).
        string? dampf = Arg("--dampf-password") ?? Environment.GetEnvironmentVariable("DEVEUPDATER_DAMPF_PASSWORD");
        using var engine = new UpdateEngine(new UpdateEngineOptions
        {
            Server = serverUri,
            App = app,
            PublicKey = key,
            InstallDirectory = dir,
            Platform = platform,
            ClientVersion = typeof(Program).Assembly.GetName().Version?.ToString(3) ?? "1.0.0",
            PrefetchIndex = command == "update",
            Ticket = string.IsNullOrEmpty(dampf) ? null : Dampf.TicketFor(dampf),
        });
        if (command == "check")
        {
            var check = await engine.CheckAsync(token);
            Console.WriteLine($"{check.App.DisplayName}: {check.Status} (server build {check.App.Fingerprint ?? "none"}, installed {check.InstalledFingerprint ?? "none"})");
            return check.Status == InstallStatus.UpToDate ? 0 : 3;
        }

        if (dryRun)
        {
            var preview = await engine.PrepareAsync(Flag("--check-all-files"), new ConsoleProgress(), token, dryRun: true);
            Console.WriteLine();
            Console.WriteLine($"Comparing {Path.GetFullPath(dir)} with the server's current build ({preview.Fingerprint[..8]}):");
            PrintDifferences(engine.Differences(preview), all, "download");
            Console.WriteLine(preview.NothingToDo
                ? "Nothing would change: the folder already is the current build."
                : $"An update would download {Format.Bytes(preview.DownloadBytes)} and take {Format.Bytes(preview.LocalBytes)} from the files already there.");
            Console.WriteLine("Nothing was changed (dry run).");
            return preview.NothingToDo ? 0 : 3;
        }

        for (var now = await engine.CheckAsync(token); now.App.NewBuildComing; now = await engine.CheckAsync(token))
        {
            Console.WriteLine($"A new build is being uploaded to the server ({now.App.NewBuildProgress * 100 ?? 0:0}%); waiting for it.");
            await Task.Delay(TimeSpan.FromSeconds(5), token);
        }

        var plan = await engine.UpdateAsync(Flag("--check-all-files"), new ConsoleProgress(), token);
        Console.WriteLine();
        Console.WriteLine(plan.NothingToDo
            ? "Up to date."
            : $"Done: {plan.Files.Count:N0} files updated, {plan.Deletes.Count:N0} removed; downloaded {Format.Bytes(plan.DownloadBytes)}, reused {Format.Bytes(plan.LocalBytes)} from files already there.");
        return 0;
    }

    /// <summary>
    /// One line per file that changes (and with <paramref name="all"/> per unchanged file), largest transfer first:
    /// <code>
    ///   changed     9.44 GB   download 412.3 MB   reuse 9.03 GB   Lowbeam/Content/Paks/Lowbeam-Windows.ucas
    ///   new          120 MB   download   120 MB                   Lowbeam/Content/Paks/pakchunk1.pak
    ///   deleted      1.2 KB                                       Lowbeam/old.txt
    ///   unchanged: 78 files, 1.2 GB (--all lists them)
    /// </code>
    /// </summary>
    internal static void PrintDifferences(IReadOnlyList<FileDifference> files, bool all, string transferWord)
    {
        foreach (var f in files.Where(f => all || f.Change is not (FileChange.Unchanged or FileChange.Ignored)))
        {
            string kind = f.Change.ToString().ToLowerInvariant();
            string transfer = f.Change is FileChange.New or FileChange.Changed ? $"{transferWord} {Format.Bytes(f.TransferBytes),10}" : string.Empty;
            string reuse = f.Change == FileChange.Changed && f.ReusedBytes > 0 ? $"reuse {Format.Bytes(f.ReusedBytes),10}" : string.Empty;
            Console.WriteLine($"  {kind,-9} {Format.Bytes(f.Size),11}   {transfer,-20} {reuse,-17} {f.Path}");
        }

        var unchanged = files.Where(f => f.Change == FileChange.Unchanged).ToList();
        if (!all && unchanged.Count > 0)
        {
            Console.WriteLine($"  unchanged: {unchanged.Count:N0} files, {Format.Bytes(unchanged.Sum(f => f.Size))} (--all lists them)");
        }

        var ignored = files.Where(f => f.Change == FileChange.Ignored).ToList();
        if (!all && ignored.Count > 0)
        {
            Console.WriteLine($"  ignored by the app's .dupignore: {ignored.Count:N0} files, {Format.Bytes(ignored.Sum(f => f.Size))} (--all lists them)");
        }

        int changed = files.Count(f => f.Change == FileChange.Changed), added = files.Count(f => f.Change == FileChange.New), deleted = files.Count(f => f.Change == FileChange.Deleted);
        Console.WriteLine($"  {changed:N0} changed, {added:N0} new, {deleted:N0} deleted, {unchanged.Count:N0} unchanged.");
    }

    private static async Task<int> VerifyAsync(UpdateEngine engine, CancellationToken token)
    {
        var result = await engine.VerifyAsync(new ConsoleProgress(), token);
        Console.WriteLine();
        if (result.Fingerprint == null)
        {
            Console.Error.WriteLine($"Nothing is installed in {engine.InstallDirectory} (no .deveupdater/installed.json).");
            return 1;
        }

        foreach (var p in result.Problems)
        {
            string what = p.Kind switch
            {
                VerifyProblemKind.Missing => "missing",
                VerifyProblemKind.WrongSize => $"wrong size ({Format.Bytes(p.ActualSize)} instead of {Format.Bytes(p.Size)})",
                _ => "damaged (same size, other content)",
            };
            Console.WriteLine($"  {what,-40} {p.Path}");
        }

        var containers = result.ExtraContainers.ToList();
        foreach (var path in containers)
        {
            Console.WriteLine($"  not from the build, but Unreal loads it: {path}");
        }

        if (result.Extra.Count > containers.Count)
        {
            Console.WriteLine($"  {result.Extra.Count - containers.Count:N0} other files are not from the build (saves, logs, mods; left alone).");
        }

        Console.WriteLine(result.Problems.Count == 0
            ? $"All {result.FilesChecked:N0} files ({Format.Bytes(result.BytesChecked)}) are exactly as installed (build {result.Fingerprint[..8]})."
            : $"{result.Problems.Count:N0} of {result.FilesChecked:N0} files are not as installed. Run 'deveupdater update --check-all-files' (or 'Check all files' in the downloader) to repair them.");
        return result.Problems.Count == 0 && containers.Count == 0 ? 0 : 3;
    }

    private static async Task<int> UploadAsync(Uri server, string app, string folder, string? password, bool compress, bool dryRun, bool all, string? platform, bool force,
        (string? Launch, string? Icon, string? Name, string? Sound, string? IgnoreFile, string? Hidden) game, CancellationToken token)
    {
        if (!Directory.Exists(folder))
        {
            Console.Error.WriteLine($"{folder} does not exist.");
            return 2;
        }

        // The icon: an .ico, or a .png (made into one).
        byte[]? icon = null;
        if (game.Icon is { } iconFile)
        {
            try
            {
                icon = IcoFile.From(await File.ReadAllBytesAsync(iconFile, token));
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                Console.Error.WriteLine($"--icon {iconFile} cannot be read: {e.Message}");
                return 2;
            }

            if (icon == null)
            {
                Console.Error.WriteLine($"--icon {iconFile} is not an icon: give an .ico file, or a .png (square, 256x256 looks best).");
                return 2;
            }
        }

        // The game's own sound: a .wav file that Dampf can play (checked here, before anything is sent), or "none".
        byte[]? sound = null;
        bool removeSound = string.Equals(game.Sound, "none", StringComparison.OrdinalIgnoreCase);
        if (game.Sound is { } soundFile && !removeSound)
        {
            try
            {
                sound = await File.ReadAllBytesAsync(soundFile, token);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                Console.Error.WriteLine($"--sound {soundFile} cannot be read: {e.Message}");
                return 2;
            }

            if (WavFile.Decode(sound, 8000, out var soundProblem) == null)
            {
                Console.Error.WriteLine($"--sound {soundFile}: {soundProblem}");
                return 2;
            }
        }

        // The game's ignore list: --ignore-file, or the build's own .dupignore (the uploader picks that up itself).
        string? ignoreText = null;
        if (game.IgnoreFile is { } ignoreFile)
        {
            try
            {
                ignoreText = await File.ReadAllTextAsync(ignoreFile, token);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                Console.Error.WriteLine($"--ignore-file {ignoreFile} cannot be read: {e.Message}");
                return 2;
            }
        }

        bool? hidden = game.Hidden?.Trim().ToLowerInvariant() switch
        {
            null => null,
            "yes" or "true" => true,
            "no" or "false" => false,
            _ => (bool?)null,
        };
        if (game.Hidden != null && hidden == null)
        {
            Console.Error.WriteLine($"--hidden is yes (hide the game from players) or no (show it again); not {game.Hidden}.");
            return 2;
        }

        if (game.Name is { } name && (name.Trim().Length is 0 or > 100))
        {
            Console.Error.WriteLine("--name is the name players see: 1 to 100 characters.");
            return 2;
        }

        // Which system the build is for: what its programs are built for (deveupdater itself left out), or --platform.
        bool Self(string path) => Path.GetFileName(path).Equals(Path.GetFileName(Environment.ProcessPath), StringComparison.OrdinalIgnoreCase);
        var programs = Platforms.ProgramsOf(folder, Self);
        string? detected = Platforms.OfBuild(folder, Self);
        string because = programs.Count == 0 ? string.Empty : $"{Path.GetFileName(programs[0].Path)} is a {Platforms.Label(programs[0].System)} program";
        if (platform == null)
        {
            if (detected == null)
            {
                Console.Error.WriteLine(programs.Count == 0
                    ? $"Which system is this build for? There is no program at the top of {Path.GetFullPath(folder)} to tell. Add --platform win-x64 (or win-arm64, linux-x64, linux-arm64)."
                    : $"Which system is this build for? Its programs are for different ones ({string.Join(", ", programs.Select(p => $"{Path.GetFileName(p.Path)}: {Platforms.Label(p.System)}"))}). Add --platform win-x64 (or win-arm64, linux-x64, linux-arm64).");
                return 2;
            }

            platform = detected;
        }
        else if (detected != null && detected != platform && !force)
        {
            Console.Error.WriteLine($"{because}, but --platform says {Platforms.Label(platform)}. Use --platform {detected}, or add --force to upload it as the {Platforms.Label(platform)} build anyway.");
            return 2;
        }

        // The password: preferably not on the command line, where it shows in the process list and the shell history.
        password ??= Environment.GetEnvironmentVariable("DEVEUPDATER_PASSWORD");
        if (string.IsNullOrEmpty(password) && !Console.IsInputRedirected)
        {
            password = AskPassword();
        }

        if (string.IsNullOrEmpty(password))
        {
            Console.Error.WriteLine("The server's UPLOADER_PASSWORD is needed: set the DEVEUPDATER_PASSWORD environment variable (or use --password).");
            return 2;
        }

        using var uploader = new Core.Uploading.BuildUploader(new Core.Uploading.UploadOptions
        {
            Server = server,
            App = app,
            Platform = platform,
            Password = password,
            Folder = folder,
            Compress = compress,
            Launch = game.Launch,
            Icon = icon,
            DisplayName = game.Name?.Trim(),
            Sound = sound,
            RemoveSound = removeSound,
            IgnoreText = ignoreText,
            Hidden = hidden,
        });
        if (uploader.IgnoreText is { } ignoring)
        {
            int rules = Core.Index.IgnoreList.Parse(ignoring).Count;
            Console.WriteLine($"The game's ignore list: {rules} rule{(rules == 1 ? string.Empty : "s")} from {(game.IgnoreFile ?? ".dupignore in the build folder")}{(dryRun ? string.Empty : " (saved for the game)")}.");
        }

        if (hidden is { } hide && !dryRun)
        {
            Console.WriteLine(hide ? $"{app} is hidden from players: Dampf shows it only in its hidden mode." : $"{app} is shown to every player.");
        }
        string what = $"the {Platforms.Label(platform)} build of {app}";
        Console.WriteLine($"{(dryRun ? "Comparing" : "Uploading")} {Path.GetFullPath(folder)} as {what}{(detected == platform && because.Length > 0 ? $" ({because})" : string.Empty)}.");
        foreach (var path in uploader.LeftOut)
        {
            Console.WriteLine($"  left out: {path}");
        }

        if (dryRun)
        {
            var preview = await uploader.PreviewAsync(new UploadConsoleProgress(), token);
            Console.WriteLine();
            Console.WriteLine(preview.AppExists ? $"Compared with the server's current build of {what} ({preview.CurrentFingerprint?[..8]}):"
                : preview.ComparedWith is { } other ? $"{what} is not on the server yet; the upload would create it, compared with the {other} build (what they share is not sent):"
                : $"{what} is not on the server yet; the upload would create it:");
            PrintDifferences(preview.Files, all, "send");
            Console.WriteLine(preview.Launch != null ? $"  Players' Dampf would start: {preview.Launch}" : $"  Which program starts the game? {preview.LaunchProblem}");
            Console.WriteLine(preview.Identical
                ? "Nothing would change: this is exactly the current build."
                : $"The upload would send {Format.Bytes(preview.NeededBytes)} (before compression); {Format.Bytes(preview.ReusedBytes)} of the {Format.Bytes(preview.BuildBytes)} build is already on the server.");
            Console.WriteLine("Nothing was uploaded (dry run).");
            return preview.Identical ? 0 : 3;
        }

        var status = await uploader.UploadAsync(new UploadConsoleProgress(), token);
        Console.WriteLine();
        if (uploader.Ignored.Count > 0)
        {
            Console.WriteLine($"Left out by the app's .dupignore: {uploader.Ignored.Count:N0} files, {Format.Bytes(uploader.Ignored.Sum(i => i.Size))}.");
        }

        string sent = uploader.BytesSent < status.NeededBytes ? $"{Format.Bytes(uploader.BytesSent)} ({Format.Bytes(status.NeededBytes)} before compression)" : Format.Bytes(uploader.BytesSent);
        Console.WriteLine($"{status.Message} Sent {sent}; {Format.Bytes(status.ReusedBytes)} of the {Format.Bytes(status.BuildBytes)} build was already on the server. Build id {status.Fingerprint}.");
        Console.WriteLine($"Players' Dampf starts {uploader.Launch}" + (game.Launch == null ? " (--launch chooses another)." : "."));
        var saved = new List<string>();
        if (game.Name != null)
        {
            saved.Add($"the name \"{game.Name.Trim()}\"");
        }

        if (icon != null)
        {
            saved.Add("the icon");
        }

        if (sound != null)
        {
            saved.Add("the sound");
        }

        if (saved.Count > 0)
        {
            Console.WriteLine("Saved " + string.Join(" and ", saved) + ".");
        }

        if (removeSound)
        {
            Console.WriteLine("Removed the game's sound: just the toot again.");
        }

        return 0;
    }

    /// <summary>Asks for the password on the terminal without showing it.</summary>
    private static string AskPassword()
    {
        s_askingPassword = true;
        try
        {
            Console.Error.Write("The server's UPLOADER_PASSWORD (not shown): ");
            var typed = new System.Text.StringBuilder();
            for (var key = Console.ReadKey(intercept: true); key.Key != ConsoleKey.Enter; key = Console.ReadKey(intercept: true))
            {
                if (key.Key == ConsoleKey.Backspace)
                {
                    typed.Length = Math.Max(0, typed.Length - 1);
                }
                else if (!char.IsControl(key.KeyChar))
                {
                    typed.Append(key.KeyChar);
                }
            }

            Console.Error.WriteLine();
            return typed.ToString();
        }
        finally
        {
            s_askingPassword = false;
        }
    }

    /// <summary>Like <see cref="ConsoleProgress"/>, for uploads.</summary>
    private sealed class UploadConsoleProgress : IProgress<Core.Uploading.UploadProgress>
    {
        private Core.Uploading.UploadStage? _stage;
        private int _percent = -1;

        public void Report(Core.Uploading.UploadProgress p)
        {
            lock (this)
            {
                if (p.Stage != _stage)
                {
                    if (_stage != null)
                    {
                        Console.WriteLine();
                    }

                    _stage = p.Stage;
                    _percent = -1;
                    Console.Write(p.Text);
                }

                int percent = (int)(p.Fraction * 100);
                if (p.Total > 0 && percent != _percent && !Console.IsOutputRedirected)
                {
                    _percent = percent;
                    Console.Write($"\r{p.Text}: {percent}% ({Format.Bytes(p.Done)} of {Format.Bytes(p.Total)})   ");
                }
            }
        }
    }

    /// <summary>One line per step, then a percentage that is rewritten in place (when the output is a terminal).</summary>
    private sealed class ConsoleProgress : IProgress<UpdateProgress>
    {
        private UpdateStage? _stage;
        private int _percent = -1;

        public void Report(UpdateProgress p)
        {
            lock (this)
            {
                if (p.Stage != _stage)
                {
                    if (_stage != null)
                    {
                        Console.WriteLine();
                    }

                    _stage = p.Stage;
                    _percent = -1;
                    Console.Write(p.Text);
                }

                // While downloading, the new files are also built from the ones already there: both on one line.
                int percent = (int)(p.Fraction * 100), building = p.BuildTotal > 0 ? (int)(p.BuildFraction * 100) : -1;
                if (p.Total > 0 && (percent, building) != (_percent, _building) && !Console.IsOutputRedirected)
                {
                    (_percent, _building) = (percent, building);
                    Console.Write(building < 0
                        ? $"\r{p.Text}: {percent}% ({Format.Bytes(p.Done)} of {Format.Bytes(p.Total)})   "
                        : $"\rDownloading: {percent}% ({Format.Bytes(p.Done)} of {Format.Bytes(p.Total)}) · from the files already there: {building}% ({Format.Bytes(p.BuildDone)} of {Format.Bytes(p.BuildTotal)})   ");
                }
            }
        }

        private int _building = -1;
    }
}
