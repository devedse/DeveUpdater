using System.Net;
using System.Net.Http.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using Avalonia.VisualTree;
using DeveUpdater.Client;
using DeveUpdater.Client.Dampf;
using DeveUpdater.Client.Dampf.Controls;
using DeveUpdater.Client.Dampf.Views;
using DeveUpdater.Client.ViewModels;
using DeveUpdater.Core;
using DeveUpdater.Core.Index;
using DeveUpdater.Core.Publishing;
using DeveUpdater.Core.Tests;
using DeveUpdater.Tests;

namespace DeveUpdater.Client.Tests;

/// <summary>
/// Headless checks of Dampf against an in-memory server with three games: the station and a wrong password, the right
/// one and the train leaving, the library, installing (two bars, gauges, the little train), the line of games waiting,
/// the settings (all off that should be), updating by itself, a changed password, and no server. Pictures of each go
/// to the output folder; with DAMPF_FRAMES set, also the frames of the departure (for a video).
/// </summary>
internal static class DampfChecks
{
    private const string Password = "toot toot";

    public static void Run(string output)
    {
        Juice.Manual = true; // the pictures show exact moments
        using var server = new TestFolder();
        using var signer = BuildSigner.Create();
        var catalog = new AppCatalog(server.Path, TimeSpan.FromSeconds(30), 4096, signer);
        var now = DateTimeOffset.UtcNow;
        void Publish(string game)
        {
            now = now.AddMinutes(10);
            catalog.Tick(now);
            catalog.Publish(catalog.Tick(now.AddMinutes(1)).Single(a => a.Name == game + "@win-x64"));
        }

        (string Name, string Display, int Size)[] games = [("fridaydeploy", "Friday Deploy", 900_000), ("holdthegap", "Hold the Gap", 1_400_000), ("lowbeam", "Lowbeam", 6_000_000)];
        foreach (var (name, display, size) in games)
        {
            server.Write($"apps/{name}/settings.json", $$"""{ "displayName": "{{display}}" }""");
            server.Write($"incoming/{name}/win-x64/{display.Replace(" ", "", StringComparison.Ordinal)}.exe", TestFolder.Random(200_000, name.Length));
            server.Write($"incoming/{name}/win-x64/Data/content.pak", TestFolder.Random(size, name.Length + 7));
            Publish(name);
        }

        catalog.Tick(now.AddMinutes(30));
        var fake = new FakeServer(catalog) { HonorPlatform = true };
        bool offline = false, passwordChanged = false;
        string ticket = Core.Dampf.TicketFor(Password);
        using var gate = new ManualResetEventSlim(true);
        int slow = 0; // milliseconds per file request (so the gauges have a speed to show)
        fake.Intercept = request =>
        {
            string path = request.RequestUri!.AbsolutePath;
            if (offline)
            {
                throw new HttpRequestException("No route to the server (test).");
            }

            if (path == "/api/dampf/sign-in")
            {
                var signIn = request.Content!.ReadFromJsonAsync(DeveUpdaterJson.Default.DampfSignIn).GetAwaiter().GetResult();
                return signIn?.Password == Password && !passwordChanged
                    ? new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(new DampfTicket { Ticket = ticket }, DeveUpdaterJson.Default.DampfTicket) }
                    : new HttpResponseMessage(HttpStatusCode.Unauthorized);
            }

            if (path == "/api/dampf/games")
            {
                if (passwordChanged || request.Headers.Authorization?.Parameter != ticket)
                {
                    return new HttpResponseMessage(HttpStatusCode.Unauthorized);
                }

                string? platform = System.Web.HttpUtility.ParseQueryString(request.RequestUri.Query)["platform"];
                var list = catalog.Games.OrderBy(g => g.DisplayName).Select(g => InfoFor(g, platform)).ToList();
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(list, DeveUpdaterJson.Default.ListAppInfo) };
            }

            if (path.StartsWith("/icon/", StringComparison.Ordinal))
            {
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(Icon(path["/icon/".Length..])) };
            }

            if (path.Contains("/files/", StringComparison.Ordinal))
            {
                gate.Wait(TimeSpan.FromMinutes(3)); // held while a picture of a download half-way is taken
                Thread.Sleep(slow);
            }

            return null;
        };

        using var home = new TestFolder();
        string settings = Path.Combine(home.Path, "dampf", "settings.json");
        var context = new ClientContext { App = Core.Dampf.Name, DisplayName = Core.Dampf.DisplayName, Server = FakeServer.Address, PublicKey = signer.PublicKey, ProgramDirectory = null };
        string library = Path.Combine(home.Path, "Games"); // not the real one
        DampfViewModel NewModel(string? games = null) => new(context, settings, fake, c => new MainViewModel(c) { Handler = fake, ThisPc = "win-x64", WaitInterval = TimeSpan.FromMilliseconds(100) })
        {
            ThisPc = "win-x64",
            Library = games ?? library,
        };

        // A first start: the station.
        Check(new DampfSettings() is { Tray: false, StartWithSystem: false, UpdateGames: false, UpdateDampf: true, Sound: true, Smoke: true },
            "the tray, starting with the system and updating games by themselves are off until turned on; Dampf updating itself, sound and smoke are on");
        Check(System.Text.Json.JsonSerializer.Deserialize("""{ "updateDampf": false }""", DampfJson.Default.DampfSettings)!.UpdateDampf,
            "the \"off\" that Dampf 1.0.22 saved does not turn updating Dampf itself off");
        SettingsFileChecks(home.Path);
        OneDampfChecks();
        var model = NewModel();
        Check(model.IsSignIn, "a first start shows the station (the password, once)");
        var window = new DampfWindow(model, minimized: false);
        window.Show();
        Quiet(window);
        Await(model.StartAsync());
        Save(window, output, "dampf-station");

        // A wrong password: the booth shakes, and it says so.
        model.Password = "choo choo";
        Await(model.SignInCommand.ExecuteAsync(null));
        Check(model.IsSignIn && model.SignInProblem != null && model.SignInProblem.Contains("not the password", StringComparison.Ordinal), "a wrong password is refused: " + model.SignInProblem);
        var station = window.GetVisualDescendants().OfType<StationView>().Single();
        Juice.Step(0.08);
        Save(window, output, "dampf-wrong-password", drift: false);
        Juice.Step(1);

        // The right one: two toots, steam from the whistle, and off it goes; then the games.
        model.Password = Password;
        Await(model.SignInCommand.ExecuteAsync(null));
        Check(station.Leaving && DampfSettings.Load(settings).Ticket == ticket, "the right password: the ticket is kept (not the password) and the train leaves");
        string? frames = Environment.GetEnvironmentVariable("DAMPF_FRAMES");
        if (frames != null)
        {
            Directory.CreateDirectory(frames);
        }

        var smoke = window.View.SmokeLayer;
        var train = station.GetVisualDescendants().OfType<Locomotive>().Single();
        int frame = 0;
        for (double t = 0; station.Leaving && t < 8; t += 1 / 30.0)
        {
            station.Step(1 / 30.0);
            train.Step(1 / 30.0);
            smoke.Step(1 / 30.0);
            Juice.Step(1 / 30.0);
            if (frames != null)
            {
                SaveFrame(window, Path.Combine(frames, $"departure-{frame++:D4}.png"));
            }

            if (Math.Abs(t - 0.6) < 0.01)
            {
                Save(window, output, "dampf-toot", drift: false);
            }
            else if (Math.Abs(t - 2.8) < 0.01)
            {
                Save(window, output, "dampf-departure", drift: false);
            }
        }

        Check(model.IsLibrary, "after the train has left, the games are there");
        Settle(m => !m.Games.Any(g => g.Main.State == ScreenState.Checking) && m.Games.Count == 3, model);
        Check(model.Games.Select(g => g.DisplayName).SequenceEqual(["Friday Deploy", "Hold the Gap", "Lowbeam"]), "every game on the server is listed");
        Check(model.Games.All(g => g.Main.State == ScreenState.NotInstalled && g.Status.StartsWith("Not installed", StringComparison.Ordinal)), "none is installed yet");
        Check(model.Games.All(g => g.Main.InstallDirectory == Path.Combine(model.Library, g.Name)), "each game goes into its own folder in Games next to Dampf: " + model.Games[0].Main.InstallDirectory);
        Settle(m => m.Games.All(g => g.Icon != null), model);

        // On the window's own frames (not stepped by hand), a game that is picked comes fully into view.
        Juice.Manual = false;
        model.Selected = model.Games[1];
        var shown = window.GetVisualDescendants().OfType<DeveUpdater.Client.Dampf.Views.GameView>().Single().FindControl<Border>("IconFrame")!;
        var until = DateTime.UtcNow.AddSeconds(10);
        while ((shown.Opacity < 1 || Juice.Busy) && DateTime.UtcNow < until)
        {
            Pump();
        }

        Check(shown.Opacity >= 1 && !Juice.Busy, "a game that is picked comes fully into view on the window's own frames");

        // Also what starts popping in before it is on screen (the first game shown): it finishes once it is.
        var early = new Border { Width = 40, Height = 40 };
        Juice.Pop(early);
        var host = new Window { Content = early, Width = 100, Height = 100 };
        host.Show();
        until = DateTime.UtcNow.AddSeconds(10);
        while ((early.Opacity < 1 || Juice.Busy) && DateTime.UtcNow < until)
        {
            Pump();
        }

        host.Close();
        Check(early.Opacity >= 1, "what pops in before it is on screen still comes fully into view");
        Juice.Manual = true;

        // Installing Lowbeam and Friday Deploy: one at a time, the other waits in line.
        var lowbeam = model.Games[2];
        var friday = model.Games[0];
        var installing = lowbeam.UpdateAsync(checkAll: false);
        var waiting = friday.UpdateAsync(checkAll: false);
        Check(friday.IsWaiting && friday.Status == "Waiting in line" && model.LineText == "Next: Friday Deploy", "one game updates at a time; the next waits in line: " + model.LineText);
        Check(model.Busy == lowbeam, "the status bar follows the game that updates");
        Await(installing);
        Await(waiting);
        Check(lowbeam.Main.State == ScreenState.UpToDate && friday.Main.State == ScreenState.UpToDate, "both are installed, one after the other");
        Check(File.Exists(Path.Combine(model.Library, "lowbeam", "Data", "content.pak")), "Lowbeam is in its folder in Games");
        string gameSettings = Path.Combine(home.Path, "dampf", "games", "lowbeam", "settings.json");
        Check(!File.Exists(gameSettings) || !File.ReadAllText(gameSettings).Contains("installDirectory", StringComparison.OrdinalIgnoreCase),
            "no full path is kept for a game (Dampf's folder can be moved)");

        // A new build of Lowbeam where only part of the big file changed: downloaded and built from what is there.
        var old = TestFolder.Random(6_000_000, "lowbeam".Length + 7);
        server.Write("incoming/lowbeam/win-x64/Data/content.pak", [.. old.AsSpan(0, 3_500_000), .. TestFolder.Random(2_500_000, 77)]);
        Publish("lowbeam");
        Await(lowbeam.CheckAsync());
        Check(lowbeam.Main.State == ScreenState.UpdateAvailable, "the new build is there: " + lowbeam.Status);
        slow = 50;
        var updating = lowbeam.UpdateAsync(checkAll: false);
        Await(updating);
        Check(lowbeam.Main.State == ScreenState.UpToDate && lowbeam.Main.Detail!.Contains("came from files you already had", StringComparison.Ordinal), "the update is done, partly from the files there were: " + lowbeam.Main.Detail);
        slow = 0;

        // Settings: the tray goes on and off; starting with the system needs a released Dampf (and says so).
        model.Tray = true;
        model.Tray = false;
        model.StartsWithSystem = true;
        Check(!model.StartsWithSystem && model.SettingsProblem != null && !DampfSettings.Load(settings).StartWithSystem,
            "a development build does not start with the system, and says why: " + model.SettingsProblem);

        // Updating by itself, once turned on: a new build of Lowbeam is downloaded without asking.
        server.Write("incoming/lowbeam/win-x64/Data/content.pak", TestFolder.Random(6_000_000, 99));
        Publish("lowbeam");
        Await(model.RefreshAsync());
        Check(lowbeam.Main.State == ScreenState.UpdateAvailable, "off (the default): a new build only says Update");
        model.UpdateGames = true;
        Settle(_ => lowbeam.Main.State == ScreenState.UpToDate, model);
        Check(lowbeam.Main.State == ScreenState.UpToDate && lowbeam.Automatic, "on: a new build is installed by itself (quietly, with a single toot)");

        // Started again: no station (the ticket is kept), the games straight away.
        window.Close();
        var again = NewModel();
        bool left = false;
        again.TrainLeaves += () => left = true;
        Check(again.IsSignIn && !again.NeedsPassword, "started again: the station, without the ticket booth");
        Check(again.RefreshInterval == TimeSpan.FromMinutes(1), "while Dampf runs it looks for new builds (of the games and itself) every minute");
        Await(again.StartAsync());
        var leaving = DateTime.UtcNow.AddSeconds(5);
        while (!left && DateTime.UtcNow < leaving)
        {
            Pump();
        }

        Check(left, "at every start the train leaves by itself");
        again.ShowLibrary();
        Check(again.IsLibrary && again.Games.Count == 3, "and then the games are there");
        var minimized = new DampfViewModel(context, settings, fake) { SkipStation = true, Library = library };
        Await(minimized.StartAsync());
        Check(minimized.IsLibrary, "started minimised (with the system): no train, straight to the games");
        minimized.Stop();
        again.Stop();

        // Sound off: the sad goodbye, then quiet; and on again.
        again.Sound = false;
        Check(!DeveUpdater.Client.Dampf.Sound.SoundBoard.Enabled && !DampfSettings.Load(settings).Sound, "the sound can be turned off (after one last sad poot)");
        again.ToggleSoundCommand.Execute(null);
        Check(DeveUpdater.Client.Dampf.Sound.SoundBoard.Enabled && again.Sound, "and on again");

        // The password changed on the server: back to the station, and it says why.
        passwordChanged = true;
        Await(again.LoadGamesAsync());
        Check(again.IsSignIn && again.SignInProblem != null && DampfSettings.Load(settings).Ticket == null, "a changed password: back to the station: " + again.SignInProblem);
        passwordChanged = false;

        // No server: the games from last time, still playable.
        var third = NewModel();
        third.Password = Password;
        Await(third.SignInCommand.ExecuteAsync(null));
        offline = true;
        var fourth = NewModel();
        Await(fourth.LoadGamesAsync());
        Check(fourth.ListProblem != null && fourth.Games.Count == 3, "without the server, the games from last time are listed: " + fourth.ListProblem);
        Check(fourth.Games.Single(g => g.Name == "lowbeam").Main.State == ScreenState.UpToDate, "and an installed game can still be played");
        offline = false;

        // Linux, and a game with only a Windows build: it offers the Windows build.
        var linux = new DampfViewModel(context, settings, fake, c => new MainViewModel(c) { Handler = fake, ThisPc = "linux-x64" }) { ThisPc = "linux-x64", Library = library };
        linux.ShowLibrary();
        Await(linux.LoadGamesAsync());
        var holdthegap = linux.Games.Single(g => g.Name == "holdthegap");
        Check(holdthegap.Main.State == ScreenState.OtherBuildOffered && holdthegap.Status == "Windows build only", "on Linux a Windows-only game offers its Windows build");
        // Pictures, with the sizes, speeds and folders of real games (the test's games are small and quick).
        var show = NewModel(@"D:\Dampf\Games");
        show.ShowLibrary();
        var showWindow = new DampfWindow(show, minimized: false);
        showWindow.Show();
        Quiet(showWindow);
        Await(show.LoadGamesAsync());
        Settle(m => m.Games.Count == 3 && m.Games.All(g => g.Icon != null && g.Main.State != ScreenState.Checking), show);
        var (f, h, l) = (show.Games[0], show.Games[1], show.Games[2]);
        var today = DateTimeOffset.Now.Date;
        f.Info = f.Info! with { TotalSize = 794_840_346, PublishedAt = today.AddHours(1.47) };
        f.Main.BuildText = $"Build of {today.AddHours(1.47):d MMM yyyy HH:mm} · 795 MB · 50 files";
        f.Main.Installed = true;
        f.Main.State = ScreenState.UpToDate;
        f.Main.Status = "Up to date. Ready to play.";
        f.Main.InstallDirectory = @"D:\Dampf\Games\fridaydeploy";
        h.Info = h.Info! with { TotalSize = 384_280_941, PublishedAt = today.AddHours(19.7) };
        h.Main.Installed = true;
        h.Main.State = ScreenState.UpdateAvailable;
        h.Main.Status = "A new build is available.";
        l.Info = l.Info! with { TotalSize = 11_342_926_122, PublishedAt = today.AddDays(-3).AddHours(3.8) };
        l.Main.BuildText = $"Build of {today.AddDays(-3).AddHours(3.8):d MMM yyyy HH:mm} · 11.3 GB · 71 files";
        l.Main.Installed = false;
        l.Main.State = ScreenState.NotInstalled;
        l.Main.Status = "Not installed yet. The game is 11.3 GB; files you already have in the folder are used.";
        l.Main.InstallDirectory = @"D:\Dampf\Games\lowbeam";
        show.Selected = l;
        Save(showWindow, output, "dampf-library");

        h.IsWaiting = true;
        l.Main.Installed = true;
        l.Main.State = ScreenState.Working;
        l.Main.StepText = "Step 3 of 4: Downloading, and building from the files you have";
        l.Main.Status = "Downloading the parts you do not have yet";
        l.Main.IsIndeterminate = false;
        l.Main.Progress = 46;
        l.Main.Detail = "Downloading: 655 MB of 1.42 GB · 38 MB/s · about 21 s left";
        l.Main.BuildDetail = "From your files: 7.0 GB of 9.9 GB · 410 MB/s · about 7 s left";
        l.Main.BuildProgress = 71;
        l.Main.Speed = 38 * 1024 * 1024;
        l.Main.BuildSpeed = 410 * 1024 * 1024;
        show.Busy = l;
        Pump();
        foreach (var gauge in showWindow.GetVisualDescendants().OfType<PressureGauge>())
        {
            gauge.Settle();
        }

        showWindow.GetVisualDescendants().OfType<ProgressTrain>().Single().Settle();
        Save(showWindow, output, "dampf-updating");

        // The juice: switching games, turning a valve, and Lowbeam arriving (a golden ring, a bounce, steam everywhere).
        int reel = 0;
        var showSmoke = showWindow.View.SmokeLayer;
        void Frames(double seconds)
        {
            for (double t = 0; t < seconds; t += 1 / 30.0)
            {
                Juice.Step(1 / 30.0);
                showSmoke.Step(1 / 30.0);
                foreach (var bar in showWindow.GetVisualDescendants().OfType<PipeBar>())
                {
                    bar.Step(1 / 30.0);
                }

                foreach (var gauge in showWindow.GetVisualDescendants().OfType<PressureGauge>())
                {
                    gauge.Step(1 / 30.0);
                }

                foreach (var strip in showWindow.GetVisualDescendants().OfType<ProgressTrain>())
                {
                    strip.Step(1 / 30.0);
                }

                foreach (var engine in showWindow.GetVisualDescendants().OfType<Locomotive>())
                {
                    engine.Step(1 / 30.0);
                }

                if (frames != null)
                {
                    SaveFrame(showWindow, Path.Combine(frames, $"juice-{reel++:D4}.png"));
                }
                else
                {
                    Pump();
                }
            }
        }

        Frames(0.3);
        show.Selected = f;
        Frames(0.9);
        show.Selected = l;
        Frames(0.9);
        showWindow.GetVisualDescendants().OfType<SteamPipe>().First().TurnValve();
        Frames(1.1);
        l.Main.Progress = 100;
        l.Main.BuildProgress = 100;
        Frames(0.5);
        l.Main.Speed = l.Main.BuildSpeed = 0;
        l.Main.State = ScreenState.UpToDate; // arrived
        l.Main.Status = "Up to date. Ready to play.";
        Check(show.Busy == null, "after the update the status bar lets go of the game");
        var stripTrain = showWindow.GetVisualDescendants().OfType<ProgressTrain>().Single();
        Check(stripTrain.Shunting, "the update is over: the little train steams off to the right");
        Frames(0.35);
        Save(showWindow, output, "dampf-arrived", drift: false);
        Frames(4.2);
        Check(!stripTrain.Shunting, "and the next train has rolled in and waits at the start");

        show.Selected = f;
        Save(showWindow, output, "dampf-ready");
        show.ShowPageCommand.Execute(DampfPage.Settings);
        Save(showWindow, output, "dampf-settings");
        showWindow.Close();

        var linuxWindow = new DampfWindow(linux, minimized: false);
        linuxWindow.Show();
        Quiet(linuxWindow);
        Settle(m => m.Games.All(g => g.Icon != null), linux);
        linux.Selected = linux.Games.Single(g => g.Name == "fridaydeploy");
        Save(linuxWindow, output, "dampf-linux");
        linuxWindow.Close();
        Console.WriteLine("All Dampf checks passed.");
    }

    /// <summary>Only one Dampf: a second start asks the first to show itself, and ends.</summary>
    private static void OneDampfChecks()
    {
        string name = OneDampf.NameFor(Path.Combine(Path.GetTempPath(), "dampf-" + Guid.NewGuid().ToString("N")));
        Check(OneDampf.Claim(name, show: false), "the first Dampf runs");
        int knocks = 0;
        OneDampf.Listen(name, () => Interlocked.Increment(ref knocks));
        Thread.Sleep(300);
        Check(!OneDampf.Claim(name, show: true), "a second start does not run");
        var until = DateTime.UtcNow.AddSeconds(5);
        while (Volatile.Read(ref knocks) == 0 && DateTime.UtcNow < until)
        {
            Thread.Sleep(20);
        }

        Check(knocks == 1, "and asks the first to show itself (out of the tray)");
        Check(!OneDampf.Claim(name, show: false) && knocks == 1, "started by the system at login, it just ends (no window pops up)");
        OneDampf.Release();
        Check(OneDampf.Claim(name, show: false), "once the first has ended, Dampf can start again");
        OneDampf.Release();
        Check(OneDampf.NameFor("/games/Dampf") != OneDampf.NameFor("/other/Dampf"), "a Dampf in another folder is another Dampf");
    }

    /// <summary>dampf-settings.json: where it is, what it says, and that Dampf leaves what someone changed in it alone.</summary>
    private static void SettingsFileChecks(string root)
    {
        string folder = Path.Combine(root, "settings-checks");
        Directory.CreateDirectory(folder);
        var (file, data) = DampfSettings.Locate(folder);
        Check(file == Path.Combine(folder, "dampf-settings.json") && data == Path.Combine(folder, ".dampf"), "the settings are a file next to Dampf, its other data in .dampf beside it");
        Check(DampfSettings.Locate(null).File != file, "a development build keeps them in the user's app data");

        Check(DampfSettings.ResolveFolder("Games", folder) == Path.Combine(folder, "Games")
              && DampfSettings.ResolveFolder(Path.Combine(root, "Elsewhere"), folder) == Path.Combine(root, "Elsewhere")
              && DampfSettings.ResolveFolder("~/Spiele", folder) == Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Spiele"),
            "gamesFolder is a folder next to Dampf, a full path, or one in the home folder (~)");

        Check(DampfSettings.Relative(Path.Combine(folder, "MyGames"), folder) == "MyGames"
              && DampfSettings.Relative(Path.Combine(folder, "My", "Games"), folder) == "My/Games"
              && DampfSettings.Relative(Path.Combine(root, "Elsewhere"), folder) == Path.Combine(root, "Elsewhere")
              && DampfSettings.Relative("Games", folder) == "Games",
            "a games folder below Dampf's is written relative to it; one elsewhere stays a full path");

        new DampfSettings { GamesFolder = Path.Combine(folder, "MyGames") }.Save(file);
        var context0 = new ClientContext { App = Core.Dampf.Name, DisplayName = Core.Dampf.DisplayName, Server = FakeServer.Address, ProgramDirectory = null };
        var normalised = new DampfViewModel(context0, file);
        Check(DampfSettings.Load(file).GamesFolder == "MyGames" && normalised.Library == Path.Combine(folder, "MyGames"),
            "a full path below Dampf's folder in the file becomes relative when Dampf starts (the same folder)");
        new DampfSettings { GamesFolder = Path.Combine(root, "Elsewhere") }.Save(file);
        _ = new DampfViewModel(context0, file);
        Check(DampfSettings.Load(file).GamesFolder == Path.Combine(root, "Elsewhere"), "one elsewhere is left as it is");

        new DampfSettings().Save(file);
        string text = File.ReadAllText(file);
        Check(text.StartsWith("// Dampf's settings.", StringComparison.Ordinal) && text.Contains("\"gamesFolder\": \"Games\"", StringComparison.Ordinal)
              && DampfSettings.TryLoad(file, out _)!.GamesFolder == "Games", "the file explains itself at the top, lists every setting, and reads back");

        // Dampf reads the file before it changes something, so a change made in the file meanwhile stays.
        var context = new ClientContext { App = Core.Dampf.Name, DisplayName = Core.Dampf.DisplayName, Server = FakeServer.Address, ProgramDirectory = null };
        var model = new DampfViewModel(context, file);
        Check(model.Library == Path.Combine(folder, "Games"), "the games go into Games next to Dampf: " + model.Library);
        File.WriteAllText(file, File.ReadAllText(file).Replace("\"gamesFolder\": \"Games\"", "\"gamesFolder\": \"D:\\\\Spiele\"", StringComparison.Ordinal));
        model.UpdateGames = true;
        var after = DampfSettings.TryLoad(file, out _)!;
        Check(after.GamesFolder == @"D:\Spiele" && after.UpdateGames, "a setting changed in Dampf keeps what was changed in the file meanwhile");
        Check(new DampfViewModel(context, file).Library == DampfSettings.ResolveFolder(@"D:\Spiele", folder), "and the next start uses the new games folder");

        // A file with a typo is left alone, and Dampf says why.
        File.WriteAllText(file, "{ \"gamesFolder\": \"Games\", oops }");
        var broken = new DampfViewModel(context, file);
        broken.Smoke = false;
        Check(broken.SettingsProblem != null && File.ReadAllText(file) == "{ \"gamesFolder\": \"Games\", oops }", "a file that cannot be read is not overwritten, and Dampf says so: " + broken.SettingsProblem);

        // The settings of an earlier Dampf (in app data) move next to Dampf once, so the password is not asked again.
        string old = Path.Combine(root, "old-appdata", "settings.json");
        new DampfSettings { Ticket = "abc", Server = FakeServer.Address.AbsoluteUri }.Save(old);
        File.WriteAllText(Path.Combine(Directory.CreateDirectory(Path.Combine(root, "old-appdata", "games", "lowbeam")).FullName, "settings.json"), "{ \"otherBuild\": \"win-x64\" }");
        string moved = Path.Combine(root, "moved", "dampf-settings.json");
        DampfSettings.MoveIn(old, moved, Path.Combine(root, "moved", ".dampf"));
        Check(DampfSettings.Load(moved).Ticket == "abc" && File.Exists(Path.Combine(root, "moved", ".dampf", "games", "lowbeam", "settings.json")),
            "an earlier Dampf's settings (and its games' choices) move next to Dampf");
        new DampfSettings().Save(old);
        DampfSettings.MoveIn(old, moved, Path.Combine(root, "moved", ".dampf"));
        Check(DampfSettings.Load(moved).Ticket == "abc", "only once: the file next to Dampf wins after that");
    }

    /// <summary>The answer of api/dampf/games for one game, like the real server's.</summary>
    private static AppInfo InfoFor(Core.Publishing.GameView game, string? platform)
    {
        if (game.Choose(platform) is not { } app)
        {
            return new AppInfo { Name = game.Name, DisplayName = game.DisplayName, Status = "empty", Platform = platform, Systems = game.Systems };
        }

        var current = app.Store.Current;
        return new AppInfo
        {
            Name = game.Name,
            DisplayName = game.DisplayName,
            Status = current == null ? "empty" : "ready",
            Fingerprint = current?.Fingerprint,
            Platform = app.Platform,
            Systems = game.Systems,
            TotalSize = current?.Index.TotalSize ?? 0,
            FileCount = current?.Index.Files.Count ?? 0,
            PublishedAt = current?.Record.PublishedAt,
        };
    }

    /// <summary>The game's icon: from DAMPF_ICONS ({name}.png) when set (nicer pictures), else Dampf's own.</summary>
    private static byte[] Icon(string game)
    {
        if (Environment.GetEnvironmentVariable("DAMPF_ICONS") is { } folder && File.Exists(Path.Combine(folder, game + ".png")))
        {
            return File.ReadAllBytes(Path.Combine(folder, game + ".png"));
        }

        string? dir = AppContext.BaseDirectory;
        while (dir != null && !File.Exists(Path.Combine(dir, "Assets", "dampf.png")))
        {
            dir = Path.GetDirectoryName(dir);
        }

        return dir != null ? File.ReadAllBytes(Path.Combine(dir, "Assets", "dampf.png")) : [];
    }

    /// <summary>Stops the animations running by themselves, so pictures show exact moments.</summary>
    private static void Quiet(Window window)
    {
        Pump();
        foreach (var smoke in window.GetVisualDescendants().OfType<SmokeLayer>())
        {
            smoke.Animate = false;
        }

        foreach (var view in window.GetVisualDescendants().OfType<StationView>())
        {
            view.Animate = false;
        }

        foreach (var strip in window.GetVisualDescendants().OfType<ProgressTrain>())
        {
            strip.Animate = false;
        }
    }

    private static void Pump()
    {
        Dispatcher.UIThread.RunJobs();
        AvaloniaHeadlessPlatform.ForceRenderTimerTick();
        Thread.Sleep(5);
    }

    private static void Await(Task task)
    {
        var until = DateTime.UtcNow.AddMinutes(2);
        while (!task.IsCompleted)
        {
            if (DateTime.UtcNow > until)
            {
                throw new TimeoutException("Operation did not finish.");
            }

            Pump();
        }

        task.GetAwaiter().GetResult();
    }

    /// <summary>Pumps until <paramref name="done"/> (at most a minute); throws when it never happens (unless not required).</summary>
    private static void Settle(Func<DampfViewModel, bool> done, DampfViewModel model, bool required = true)
    {
        var until = DateTime.UtcNow.AddMinutes(1);
        while (!done(model))
        {
            if (DateTime.UtcNow > until)
            {
                if (required)
                {
                    throw new TimeoutException("Dampf did not get there.");
                }

                return;
            }

            Pump();
        }

        for (int i = 0; i < 10; i++)
        {
            Pump();
        }
    }

    private static void Check(bool condition, string what)
    {
        if (!condition)
        {
            throw new Exception("Check failed: " + what);
        }

        Console.WriteLine("  ok: " + what);
    }

    /// <param name="drift">Let the steam drift for a second and a half first, so the picture shows it as it looks (not for exact moments).</param>
    private static void Save(Window window, string output, string name, bool drift = true)
    {
        var smoke = window.GetVisualDescendants().OfType<SmokeLayer>().FirstOrDefault();
        for (int i = 0; i < (drift ? 45 : 3); i++)
        {
            if (drift)
            {
                smoke?.Step(1 / 30.0);
                Juice.Step(1 / 30.0);
            }

            Pump();
        }

        foreach (var bar in window.GetVisualDescendants().OfType<PipeBar>())
        {
            bar.Settle();
        }

        using var frame = window.CaptureRenderedFrame() ?? throw new Exception("No rendered frame for " + name);
        frame.Save(Path.Combine(output, name + ".png"), PngBitmapEncoderOptions.Default);
        Console.WriteLine("  " + name + ".png");
    }

    private static void SaveFrame(Window window, string path)
    {
        Pump();
        using var frame = window.CaptureRenderedFrame() ?? throw new Exception("No rendered frame");
        frame.Save(path, PngBitmapEncoderOptions.Default);
    }
}
