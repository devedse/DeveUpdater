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
                deveupdater check   --server URL --app NAME --dir FOLDER [--key BASE64]
                deveupdater update  --server URL --app NAME --dir FOLDER [--key BASE64] [--check-all-files]
                deveupdater play    --dir FOLDER

                check    says whether FOLDER has the server's current build (exit code 3 when not)
                update   installs or updates FOLDER, downloading only the parts it does not have yet
                play     starts the installed program
                """);
            return args.Length == 0 ? 2 : 0;
        }

        string? Arg(string name) => args.SkipWhile(a => a != name).Skip(1).FirstOrDefault();
        string? dir = Arg("--dir");
        if (dir == null)
        {
            Console.Error.WriteLine("--dir is required.");
            return 2;
        }

        try
        {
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

            using var engine = new UpdateEngine(new UpdateEngineOptions { Server = serverUri, App = app, PublicKey = key, InstallDirectory = dir, ClientVersion = typeof(Program).Assembly.GetName().Version?.ToString(3) ?? "1.0.0" });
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
                        var plan = await engine.UpdateAsync(args.Contains("--check-all-files"), new ConsoleProgress(), cancel.Token);
                        Console.WriteLine();
                        Console.WriteLine(plan.NothingToDo
                            ? "Up to date."
                            : $"Done: {plan.Files.Count:N0} files updated, {plan.Deletes.Count:N0} removed; downloaded {Format.Bytes(plan.DownloadBytes)}, reused {Format.Bytes(plan.LocalBytes)} from files already there.");
                        return 0;
                    }

                default:
                    Console.Error.WriteLine($"Unknown command '{args[0]}'. Use check, update or play.");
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
