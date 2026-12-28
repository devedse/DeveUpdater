using DeveUpdater.Core;
using DeveUpdater.Core.Client;

namespace DeveUpdater.Cli;

/// <summary>
/// <code>
/// deveupdater check   --server URL --app NAME --dir FOLDER [--key BASE64]
/// deveupdater update  --server URL --app NAME --dir FOLDER [--key BASE64] [--check-all-files]
/// deveupdater play    --dir FOLDER
/// </code>
/// <para>Without --key the server's key is fetched from the server itself (fine on your own network; a branded
/// downloader has the key built in instead). Exit codes: 0 done / up to date, 1 failed, 2 wrong arguments, 3 an update
/// is available (check only).</para>
/// </summary>
public static class Program
{
    public static async Task<int> Main(string[] args)
    {
        if (args.Length == 0 || args[0] is "-h" or "--help" or "help")
        {
            Console.WriteLine("""
                deveupdater check   --server URL --app NAME --dir FOLDER [--key BASE64] [--platform SYSTEM]
                deveupdater update  --server URL --app NAME --dir FOLDER [--key BASE64] [--check-all-files] [--platform SYSTEM]
                deveupdater play    --dir FOLDER
                deveupdater upload  --server URL --app NAME [--dir BUILD] [--password PASSWORD] [--platform SYSTEM] [--no-compression]
                deveupdater verify  --dir FOLDER

                --dry-run (update, upload)   only say what would happen, per file; change nothing
                                             (exit code 3 when something would change)
                --all                        with --dry-run: also list the unchanged files
                --platform SYSTEM            upload: the system this is the build of: win-x64, win-arm64, linux-x64
                                             or linux-arm64. Without it, deveupdater reads it from the game's program
                                             (Game.exe, Game.x86_64). A PC gets the build for its system.
                                             check, update: install the build for another system than this PC's ({Platforms.Current})
                --force                      upload: also when --platform and the game's program disagree

                check    says whether FOLDER has the server's current build (exit code 3 when not)
                update   installs or updates FOLDER, downloading only the parts it does not have yet
                         (waits while a new build is being uploaded)
                play     starts the installed program
                verify   reads every installed file and reports damaged and missing ones (and files the
                         downloader did not install); repairs nothing, needs no server (exit code 3 on problems)
                upload   makes BUILD (default: the current folder) the server's new build of NAME, sending only
                         what the server does not have yet; the password is the server's ADMIN_PASSWORD (or set
                         DEVEUPDATER_PASSWORD). deveupdater itself and .deveupdater folders are left out.
                """.Replace("{Platforms.Current}", Platforms.Current, StringComparison.Ordinal));
            return args.Length == 0 ? 2 : 0;
        }

        string? Arg(string name) => args.SkipWhile(a => a != name).Skip(1).FirstOrDefault();
        string? dir = Arg("--dir") ?? (args[0] == "upload" ? Directory.GetCurrentDirectory() : null);
        if (dir == null)
        {
            Console.Error.WriteLine("--dir is required.");
            return 2;
        }

        try
        {
            bool dryRun = args.Contains("--dry-run"), all = args.Contains("--all");
            if (args[0] == "verify")
            {
                using var local = new UpdateEngine(new UpdateEngineOptions { Server = new Uri("http://localhost/"), App = "-", PublicKey = [], InstallDirectory = dir });
                return await VerifyAsync(local);
            }

            if (args[0] == "play")
            {
                using var local = new UpdateEngine(new UpdateEngineOptions { Server = new Uri("http://localhost/"), App = "-", PublicKey = [], InstallDirectory = dir });
                if (local.Launch() is null)
                {
                    Console.Error.WriteLine("Nothing to start: the installed build does not name a program.");
                    return 1;
                }

                return 0;
            }

            if (Arg("--server") is not { } server || Arg("--app") is not { } app)
            {
                Console.Error.WriteLine("--server and --app are required.");
                return 2;
            }

            var serverUri = new Uri(server.EndsWith('/') ? server : server + "/");
            string? typed = Arg("--platform"), platform = null;
            if (typed != null && !Platforms.TryParse(typed, out platform))
            {
                Console.Error.WriteLine($"'{typed}' is not a system: use win-x64, win-arm64, linux-x64 or linux-arm64.");
                return 2;
            }

            if (args[0] == "upload")
            {
                return await UploadAsync(serverUri, app, dir, Arg("--password") ?? Environment.GetEnvironmentVariable("DEVEUPDATER_PASSWORD"), !args.Contains("--no-compression"), dryRun, all,
                    platform, args.Contains("--force"));
            }

            platform ??= Platforms.Current;

            byte[] key;
            if (Arg("--key") is { } given)
            {
                key = Convert.FromBase64String(given);
            }
            else
            {
                using var http = new HttpClient { BaseAddress = serverUri, Timeout = TimeSpan.FromSeconds(30) };
                key = Convert.FromBase64String((await http.GetStringAsync("api/key")).Trim());
            }

            using var engine = new UpdateEngine(new UpdateEngineOptions { Server = serverUri, App = app, PublicKey = key, InstallDirectory = dir, Platform = platform, ClientVersion = typeof(Program).Assembly.GetName().Version?.ToString(3) ?? "1.0.0" });
            switch (args[0])
            {
                case "check":
                    var check = await engine.CheckAsync();
                    Console.WriteLine($"{check.App.DisplayName}: {check.Status} (server build {check.App.Fingerprint ?? "none"}, installed {check.InstalledFingerprint ?? "none"})");
                    return check.Status == InstallStatus.UpToDate ? 0 : 3;
                case "update":
                    using (var cancel = new CancellationTokenSource())
                    {
                        Console.CancelKeyPress += (_, e) =>
                        {
                            e.Cancel = true;
                            cancel.Cancel();
                        };
                        if (dryRun)
                        {
                            var preview = await engine.PrepareAsync(args.Contains("--check-all-files"), new ConsoleProgress(), cancel.Token, dryRun: true);
                            Console.WriteLine();
                            Console.WriteLine($"Comparing {Path.GetFullPath(dir)} with the server's current build ({preview.Fingerprint[..8]}):");
                            PrintDifferences(engine.Differences(preview), all, "download");
                            Console.WriteLine(preview.NothingToDo
                                ? "Nothing would change: the folder already is the current build."
                                : $"An update would download {Format.Bytes(preview.DownloadBytes)} and take {Format.Bytes(preview.LocalBytes)} from the files already there.");
                            Console.WriteLine("Nothing was changed (dry run).");
                            return preview.NothingToDo ? 0 : 3;
                        }

                        for (var now = await engine.CheckAsync(cancel.Token); now.App.NewBuildComing; now = await engine.CheckAsync(cancel.Token))
                        {
                            Console.WriteLine($"A new build is being uploaded to the server ({now.App.NewBuildProgress * 100 ?? 0:0}%); waiting for it.");
                            await Task.Delay(TimeSpan.FromSeconds(5), cancel.Token);
                        }

                        var plan = await engine.UpdateAsync(args.Contains("--check-all-files"), new ConsoleProgress(), cancel.Token);
                        Console.WriteLine();
                        Console.WriteLine(plan.NothingToDo
                            ? "Up to date."
                            : $"Done: {plan.Files.Count:N0} files updated, {plan.Deletes.Count:N0} removed; downloaded {Format.Bytes(plan.DownloadBytes)}, reused {Format.Bytes(plan.LocalBytes)} from files already there.");
                        return 0;
                    }

                default:
                    Console.Error.WriteLine($"Unknown command '{args[0]}'. Use check, update, play, verify or upload.");
                    return 2;
            }
        }
        catch (OperationCanceledException)
        {
            Console.Error.WriteLine("Stopped. What was downloaded so far is kept and used next time.");
            return 1;
        }
        catch (Exception e) when (e is UpdateException or IOException or UnauthorizedAccessException or HttpRequestException or FormatException)
        {
            Console.Error.WriteLine(e.Message);
            return 1;
        }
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

    private static async Task<int> VerifyAsync(UpdateEngine engine)
    {
        var result = await engine.VerifyAsync(new ConsoleProgress());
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

    private static async Task<int> UploadAsync(Uri server, string app, string folder, string? password, bool compress, bool dryRun, bool all, string? platform, bool force)
    {
        if (string.IsNullOrEmpty(password))
        {
            Console.Error.WriteLine("The server's ADMIN_PASSWORD is needed: --password, or the DEVEUPDATER_PASSWORD environment variable.");
            return 2;
        }

        if (!Directory.Exists(folder))
        {
            Console.Error.WriteLine($"{folder} does not exist.");
            return 2;
        }

        using var cancel = new CancellationTokenSource();
        Console.CancelKeyPress += (_, e) =>
        {
            e.Cancel = true;
            cancel.Cancel();
        };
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

        using var uploader = new Core.Uploading.BuildUploader(new Core.Uploading.UploadOptions { Server = server, App = app, Platform = platform, Password = password, Folder = folder, Compress = compress });
        string what = $"the {Platforms.Label(platform)} build of {app}";
        Console.WriteLine($"{(dryRun ? "Comparing" : "Uploading")} {Path.GetFullPath(folder)} as {what}{(detected == platform && because.Length > 0 ? $" ({because})" : string.Empty)}.");
        foreach (var path in uploader.LeftOut)
        {
            Console.WriteLine($"  left out: {path}");
        }

        if (dryRun)
        {
            var preview = await uploader.PreviewAsync(new UploadConsoleProgress(), cancel.Token);
            Console.WriteLine();
            Console.WriteLine(preview.AppExists ? $"Compared with the server's current build of {what} ({preview.CurrentFingerprint?[..8]}):"
                : preview.ComparedWith is { } other ? $"{what} is not on the server yet; the upload would create it, compared with the {other} build (what they share is not sent):"
                : $"{what} is not on the server yet; the upload would create it:");
            PrintDifferences(preview.Files, all, "send");
            Console.WriteLine($"  Downloaders would start: {preview.Launch ?? "(unknown) " + preview.LaunchProblem}");
            Console.WriteLine(preview.Identical
                ? "Nothing would change: this is exactly the current build."
                : $"The upload would send {Format.Bytes(preview.NeededBytes)} (before compression); {Format.Bytes(preview.ReusedBytes)} of the {Format.Bytes(preview.BuildBytes)} build is already on the server.");
            Console.WriteLine("Nothing was uploaded (dry run).");
            return preview.Identical ? 0 : 3;
        }

        var status = await uploader.UploadAsync(new UploadConsoleProgress(), cancel.Token);
        Console.WriteLine();
        if (uploader.Ignored.Count > 0)
        {
            Console.WriteLine($"Left out by the app's .dupignore: {uploader.Ignored.Count:N0} files, {Format.Bytes(uploader.Ignored.Sum(i => i.Size))}.");
        }

        string sent = uploader.BytesSent < status.NeededBytes ? $"{Format.Bytes(uploader.BytesSent)} ({Format.Bytes(status.NeededBytes)} before compression)" : Format.Bytes(uploader.BytesSent);
        Console.WriteLine($"{status.Message} Sent {sent}; {Format.Bytes(status.ReusedBytes)} of the {Format.Bytes(status.BuildBytes)} build was already on the server. Build id {status.Fingerprint}.");
        return 0;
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

                int percent = (int)(p.Fraction * 100);
                if (p.Total > 0 && percent != _percent && !Console.IsOutputRedirected)
                {
                    _percent = percent;
                    Console.Write($"\r{p.Text}: {percent}% ({Format.Bytes(p.Done)} of {Format.Bytes(p.Total)})   ");
                }
            }
        }
    }
}
