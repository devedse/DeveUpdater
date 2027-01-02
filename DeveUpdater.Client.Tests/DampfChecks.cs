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
using DeveUpdater.Core.Client;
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
        DampfView.SteamAfterStart = TimeSpan.FromSeconds(0.5);
        TripChecks();
        PictureChecks();
        var heard = new List<DeveUpdater.Client.Dampf.Sound.Sfx>();
        DeveUpdater.Client.Dampf.Sound.SoundBoard.Played += heard.Add;
        var clips = new List<string>();
        DeveUpdater.Client.Dampf.Sound.SoundBoard.PlayedClip += clips.Add;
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

        // And one game hidden from players: Dampf shows it only in its hidden mode (K, F and C).
        server.Write("apps/nightline/settings.json", """{ "displayName": "Night Line", "hidden": true }""");
        server.Write("incoming/nightline/win-x64/NightLine.exe", TestFolder.Random(150_000, 77));
        Publish("nightline");

        catalog.Tick(now.AddMinutes(30));
        var fake = new FakeServer(catalog) { HonorPlatform = true, OnWindowThread = Dispatcher.UIThread.CheckAccess };
        bool offline = false, passwordChanged = false;
        string ticket = Core.Dampf.TicketFor(Password);
        using var gate = new ManualResetEventSlim(true);
        int slow = 0; // milliseconds per file request (so the gauges have a speed to show)
        var refused = new System.Collections.Concurrent.ConcurrentQueue<string>(); // requests about a game without the ticket
        string iconStamp = "first"; // what the list says about the games' icons (see AppInfo.Icon)
        long newsVersion = 1; // the server's news (see DampfNews): goes up when something changes
        byte[] jingle = TestWav.Make(0.4, 22050); // Lowbeam's own sound
        int iconRequests = 0;
        fake.Intercept = request =>
        {
            string path = request.RequestUri!.AbsolutePath;
            if (offline)
            {
                throw new HttpRequestException("No route to the server (test).");
            }

            // Like the real server: nothing about a game without Dampf's ticket (its info, files, sessions, icon).
            bool aboutAGame = (path.StartsWith("/api/apps/", StringComparison.Ordinal) && !path.Contains("/downloader", StringComparison.Ordinal))
                || (path.StartsWith("/icon/", StringComparison.Ordinal) && path != "/icon/dampf");
            bool signedIn = !passwordChanged && request.Headers.Authorization is { Scheme: "Bearer" } bearer && bearer.Parameter == ticket;
            if (aboutAGame && !signedIn)
            {
                if (!passwordChanged)
                {
                    refused.Enqueue(path);
                }

                return new HttpResponseMessage(HttpStatusCode.Unauthorized);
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
                if (!signedIn)
                {
                    return new HttpResponseMessage(HttpStatusCode.Unauthorized);
                }

                string? platform = System.Web.HttpUtility.ParseQueryString(request.RequestUri.Query)["platform"];
                bool all = System.Web.HttpUtility.ParseQueryString(request.RequestUri.Query)["all"] == "true"; // like the real server: hidden games only when asked for
                var list = catalog.Games.Where(g => all || !g.Hidden).OrderBy(g => g.DisplayName)
                    .Select(g => InfoFor(g, platform) with { Icon = iconStamp, Sound = g.Name == "lowbeam" ? "jingle" : null, Hidden = g.Hidden }).ToList();
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(list, DeveUpdaterJson.Default.ListAppInfo) };
            }

            if (path.EndsWith("/sound", StringComparison.Ordinal) && path.StartsWith("/api/apps/", StringComparison.Ordinal))
            {
                return path == "/api/apps/lowbeam/sound"
                    ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(jingle) }
                    : new HttpResponseMessage(HttpStatusCode.NotFound);
            }

            if (path == "/api/dampf/news")
            {
                if (!signedIn)
                {
                    return new HttpResponseMessage(HttpStatusCode.Unauthorized);
                }

                // Answered when there is news, or after a while without (the real server waits 45 seconds).
                string? asked = System.Web.HttpUtility.ParseQueryString(request.RequestUri.Query)["since"];
                long since = asked == null ? -1 : long.Parse(asked, System.Globalization.CultureInfo.InvariantCulture);
                var until = DateTime.UtcNow.AddSeconds(2);
                while (Interlocked.Read(ref newsVersion) == since && DateTime.UtcNow < until)
                {
                    Thread.Sleep(20);
                }

                return new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(new DampfNewsInfo { Version = Interlocked.Read(ref newsVersion) }, DeveUpdaterJson.Default.DampfNewsInfo) };
            }

            if (path.StartsWith("/icon/", StringComparison.Ordinal))
            {
                Interlocked.Increment(ref iconRequests);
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
        var playing = new System.Collections.Concurrent.ConcurrentDictionary<string, bool>(); // the games' folders that "run" (see FindRunning)
        DampfViewModel NewModel(string? games = null) => new(context, settings, fake, c => new MainViewModel(c) { Handler = fake, ThisPc = "win-x64", WaitInterval = TimeSpan.FromMilliseconds(100) })
        {
            FindRunning = folders => folders.Where(playing.ContainsKey).ToHashSet(),
            RunningCheck = TimeSpan.FromMilliseconds(100),
            ThisPc = "win-x64",
            Library = games ?? library,
            SeenAfter = TimeSpan.FromMilliseconds(50),
        };

        // A first start: the station.
        Check(new DampfSettings() is { Tray: false, StartWithSystem: false, UpdateGames: false, UpdateDampf: true, Sound: true, Smoke: true },
            "the tray, starting with the system and updating games by themselves are off until turned on; Dampf updating itself, sound and smoke are on");
        Check(System.Text.Json.JsonSerializer.Deserialize("""{ "updateDampf": false }""", DampfJson.Default.DampfSettings)!.UpdateDampf,
            "the \"off\" that Dampf 1.0.22 saved does not turn updating Dampf itself off");
        SettingsFileChecks(home.Path);
        OneDampfChecks();
        TrailerChecks(home.Path);

        // The real look at running programs: this checker itself runs from its program's folder; nothing from an empty one.
        string mine = Path.GetDirectoryName(Environment.ProcessPath)!, empty = Path.Combine(home.Path, "nothing-runs-here");
        Directory.CreateDirectory(empty);
        var runningNow = RunningGames.Among([mine, empty]);
        Check(runningNow.Contains(mine) && !runningNow.Contains(empty), $"a program running from a game's folder is found ({Path.GetFileName(Environment.ProcessPath)} in {mine}); none in an empty one");
        // Started with the system into the tray, then opened from the tray: it stays open (it hid itself again at once).
        {
            var tray = new DampfViewModel(context, Path.Combine(home.Path, "tray", "dampf-settings.json"), fake) { Library = library };
            tray.Tray = true;
            var hidden = new DampfWindow(tray, minimized: true);
            hidden.Show();
            for (int i = 0; i < 20; i++)
            {
                Pump();
            }

            Check(!hidden.IsVisible, "started with the system (and the tray on): in the tray, no window");
            hidden.ShowAgain();
            for (int i = 0; i < 40; i++)
            {
                Pump();
            }

            Check(hidden.IsVisible && hidden.InUse, "opened from the tray: the window shows, and stays");
            tray.Tray = false;
            tray.Stop();
            hidden.Hide(); // (not closed: closing Dampf's window shuts its sound down, for the rest of these checks too)
        }

        var model = NewModel();
        Check(model.IsSignIn, "a first start shows the station (the password, once)");
        var window = new DampfWindow(model, minimized: false);
        window.Show();
        Quiet(window);
        Await(model.StartAsync());
        Save(window, output, "dampf-station");
        Check(window.GetVisualDescendants().OfType<TextBlock>().Any(t => t.Text == model.VersionText && t.IsEffectivelyVisible), "the station's sign says which Dampf this is: " + model.VersionText);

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
        Check(station.Leaving && Saved(settings).Ticket == ticket, "the right password: the ticket is kept (not the password) and the train leaves");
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
        Check(window.GetVisualDescendants().OfType<TextBlock>().Any(t => t.Text == model.VersionNumber && t.IsEffectivelyVisible), "and the header says which Dampf this is, next to its name");
        Check(window.View.SmokeLayer.Steaming, "while Dampf starts there is steam");
        EdgeChecks(window, model);
        Check(!window.View.SmokeLayer.Steaming, "a few moments after the start the steam stops; the window stays clear");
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
        heard.Clear();
        var installing = lowbeam.UpdateAsync(checkAll: false);
        var waiting = friday.UpdateAsync(checkAll: false);
        Check(friday.IsWaiting && friday.Status == "Waiting in line" && model.LineText == "Next: Friday Deploy", "one game updates at a time; the next waits in line: " + model.LineText);
        Check(model.Busy == lowbeam, "the status bar follows the game that updates");
        Await(installing);
        Await(waiting);
        Check(lowbeam.Main.State == ScreenState.UpToDate && friday.Main.State == ScreenState.UpToDate, "both are installed, one after the other");
        Check(heard.SequenceEqual([DeveUpdater.Client.Dampf.Sound.Sfx.Toot, DeveUpdater.Client.Dampf.Sound.Sfx.Toot]),
            "each game makes one sound: a toot when it is installed (nothing while it works): " + string.Join(", ", heard));
        Check(refused.IsEmpty && lowbeam.Icon != null, "every request about a game (its build, files, icon) carries Dampf's ticket: " + string.Join(", ", refused.Take(3)));
        var after = DateTime.UtcNow.AddSeconds(4);
        while (clips.Count == 0 && DateTime.UtcNow < after)
        {
            Pump();
        }

        Check(lowbeam.Sound != null && clips.SequenceEqual(["game-lowbeam-jingle"]), "Lowbeam's own sound plays after its toot (Friday Deploy has none): " + string.Join(", ", clips));

        // Poking a game's icon: its own sound and no toot (once, even when poked twice in a row); without one, a toot.
        after = DateTime.UtcNow.AddSeconds(1); // (the install's sound is over by then: poking while it plays only toots)
        while (DateTime.UtcNow < after)
        {
            Pump();
        }

        clips.Clear();
        int toots = heard.Count;
        lowbeam.PokeCommand.Execute(null);
        lowbeam.PokeCommand.Execute(null);
        friday.PokeCommand.Execute(null);
        after = DateTime.UtcNow.AddSeconds(3);
        while (DateTime.UtcNow < after)
        {
            Pump();
        }

        Check(heard.Count == toots + 1 && clips.SequenceEqual(["game-lowbeam-jingle"]) && lowbeam.IconTip.Contains("own sound", StringComparison.Ordinal) && !friday.IconTip.Contains("own sound", StringComparison.Ordinal),
            "poking the icon: Lowbeam's own sound (once, and no toot); Friday Deploy, without one, toots: " + string.Join(", ", clips));

        // The log: both installs, by the player (so nothing to point out in the list).
        var logToday = model.LogDays.FirstOrDefault();
        Check(logToday is { Title: "Today", Lines: [{ Title: "Friday Deploy was installed" }, { Title: "Lowbeam was installed" }] } && logToday.Lines[1].Detail.StartsWith("By you", StringComparison.Ordinal),
            "the log has both installs, newest first: " + string.Join(" | ", logToday?.Lines.Select(l => $"{l.Title}: {l.Detail}") ?? []));
        Check(lowbeam is { Status: "Ready to play", Mood: GameMood.Ready } && lowbeam.LastUpdateText!.StartsWith("Installed today at", StringComparison.Ordinal),
            "installed by the player: the list says Ready to play; its page says when: " + lowbeam.LastUpdateText);
        var failed = LogLine.Of(new LogEntry { At = DateTimeOffset.Now, Game = "g", DisplayName = "Gee", Kind = LogKind.Failed, Problem = "The disk is full." }, null);
        Check(failed is { Title: "Gee: the update failed", Problem: true } && failed.Detail.Contains("The disk is full.", StringComparison.Ordinal), "a failed update is in the log too, with why");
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

        // A game's icon is fetched once, and again when the server says it changed (the list, every minute, says so).
        int icons = iconRequests;
        Await(model.RefreshAsync());
        Settle(_ => true, model);
        Check(iconRequests == icons, "the icons are not fetched again every minute");
        iconStamp = "second";
        Await(model.RefreshAsync());
        Settle(m => iconRequests >= icons + m.Games.Count, model);
        Check(iconRequests == icons + model.Games.Count, "a new icon on the server: Dampf fetches it again, once");

        // Live: a new build of Friday Deploy, and the server has news: it shows at once (not at the next minute).
        server.Write("incoming/fridaydeploy/win-x64/Data/content.pak", TestFolder.Random(900_000, 123));
        Publish("fridaydeploy");
        Check(friday.Main.State == ScreenState.UpToDate, "(before the news, Friday Deploy is up to date as far as Dampf knows)");
        Interlocked.Increment(ref newsVersion);
        var soon = DateTime.UtcNow.AddSeconds(5);
        while (friday.Main.State != ScreenState.UpdateAvailable && DateTime.UtcNow < soon)
        {
            Pump();
        }

        Check(friday.Main.State == ScreenState.UpdateAvailable && lowbeam.Main.State == ScreenState.UpToDate,
            "live: news from the server, and the new build shows at once (only the game that changed is asked about)");
        Await(friday.UpdateAsync(checkAll: false));

        // Settings: the tray goes on and off; starting with the system needs a released Dampf (and says so).
        model.Tray = true;
        model.Tray = false;
        model.StartsWithSystem = true;
        Check(!model.StartsWithSystem && model.SettingsProblem != null && !Saved(settings).StartWithSystem,
            "a development build does not start with the system, and says why: " + model.SettingsProblem);

        // Updating by itself, once turned on: a new build of Lowbeam is downloaded without asking.
        server.Write("incoming/lowbeam/win-x64/Data/content.pak", TestFolder.Random(6_000_000, 99));
        Publish("lowbeam");
        Await(model.RefreshAsync());
        Check(lowbeam.Main.State == ScreenState.UpdateAvailable, "off (the default): a new build only says Update");
        // While Lowbeam runs it is not updated (its files are in use), also not by itself: it says "Running", and is
        // updated as soon as it is closed.
        playing[lowbeam.Main.InstallDirectory] = true;
        Await(model.RefreshAsync());
        Check(lowbeam is { IsRunning: true, Status: "Running", ButtonText: "Running", CanPress: false, CanCheckAll: false }, "a game that runs says so, and cannot be updated meanwhile");
        heard.Clear();
        model.UpdateGames = true;
        var meanwhile = DateTime.UtcNow.AddSeconds(1.5);
        while (DateTime.UtcNow < meanwhile)
        {
            Pump();
        }

        Check(lowbeam.Main.State == ScreenState.UpdateAvailable && heard.Count == 0, "updating by itself: not while the game runs");
        playing.Clear();
        Settle(_ => lowbeam.Main.State == ScreenState.UpToDate, model);
        Check(!lowbeam.IsRunning && lowbeam.Automatic, "the game is closed: updated by itself right away");
        Check(heard.SequenceEqual([DeveUpdater.Client.Dampf.Sound.Sfx.Toot]), "updated by itself: one toot: " + string.Join(", ", heard));
        Check(lowbeam.Main.State == ScreenState.UpToDate && lowbeam.Automatic, "on: a new build is installed by itself (quietly, with a single toot)");

        // Updated by itself while the player was not looking: it stands out (and the status bar and the log say which)
        // until they look at it.
        model.Selected = friday;
        Settle(_ => true, model);
        Check(lowbeam is { Mood: GameMood.Fresh } && lowbeam.Status.StartsWith("Updated today at", StringComparison.Ordinal) && model.IdleText.StartsWith("Lowbeam was updated at", StringComparison.Ordinal)
            && model.LogDays[0].Lines[0] is { Title: "Lowbeam was updated" } line && line.Detail.StartsWith("By itself", StringComparison.Ordinal),
            $"updated by itself: \"{lowbeam.Status}\" in the list, \"{model.IdleText}\" on the status bar, and in the log");
        model.Selected = lowbeam;
        Settle(m => lowbeam.Mood != GameMood.Fresh, model);
        Check(lowbeam is { Status: "Ready to play", Mood: GameMood.Ready } && !model.IdleText.Contains("was updated", StringComparison.Ordinal), "once the player has looked at it, it is just ready to play again");

        DoubleClickChecks(window, model, lowbeam, playing);

        // Uninstall (in the ••• menu): it asks first; "Keep it" keeps it; "Uninstall" deletes its folder (read-only files
        // and the saves the game kept there too), and the game stays in the list, not installed. Not while it runs.
        {
            string spare = Path.Combine(home.Path, "spare-games");
            var other = NewModel(spare);
            other.ShowLibrary();
            Await(other.LoadGamesAsync());
            Settle(m => m.Games.All(g => g.Main.State != ScreenState.Checking), other);
            var hold = other.Games.Single(g => g.Name == "holdthegap");
            Check(!hold.CanUninstall && hold.UninstallTip.Contains("not installed", StringComparison.Ordinal), "a game that is not installed cannot be uninstalled: " + hold.UninstallTip);
            Await(hold.UpdateAsync(checkAll: false));
            Settle(_ => hold.Main.State == ScreenState.UpToDate, other);
            string folder = hold.Main.InstallDirectory;
            Directory.CreateDirectory(Path.Combine(folder, "Saved"));
            File.WriteAllText(Path.Combine(folder, "Saved", "slot1.sav"), "the player's progress");
            File.SetAttributes(Directory.EnumerateFiles(folder, "*.exe").First(), FileAttributes.ReadOnly);
            Check(hold.CanUninstall, "installed: it can be uninstalled");
            var asking = hold.UninstallCommand.ExecuteAsync(null);
            Settle(m => m.Question != null, other);
            Check(other.Question is { Title: "Uninstall Hold the Gap?", Yes: "Uninstall", No: "Keep it" } question && question.Text.Contains(folder, StringComparison.Ordinal) && question.Text.Contains("save games", StringComparison.Ordinal),
                "it asks first, and says what goes: " + other.Question?.Text);
            other.AnswerNoCommand.Execute(null);
            Await(asking);
            Check(other.Question == null && Directory.Exists(folder) && hold.Main.Installed, "Keep it: nothing is deleted");
            asking = hold.UninstallCommand.ExecuteAsync(null);
            Settle(m => m.Question != null, other);
            other.AnswerYesCommand.Execute(null);
            Await(asking);
            Check(!Directory.Exists(folder) && hold.Main.State == ScreenState.NotInstalled && other.Games.Contains(hold) && hold.LastUpdateText == null,
                $"Uninstall: its folder is gone (read-only files and saves too), and it stays in the list, not installed: {hold.Status}");
            Check(other.LogDays[0].Lines[0] is { Title: "Hold the Gap was uninstalled", Problem: false } uninstalled && uninstalled.Detail.Contains("freed", StringComparison.Ordinal),
                "the log says so: " + other.LogDays[0].Lines[0].Detail);
            Check(Directory.Exists(spare) && File.Exists(settings), "only the game's own folder went");

            Await(hold.UpdateAsync(checkAll: false));
            Settle(_ => hold.Main.State == ScreenState.UpToDate, other);
            playing[hold.Main.InstallDirectory] = true;
            Await(other.LookForRunningAsync());
            Check(!hold.CanUninstall && hold.UninstallTip.Contains("running", StringComparison.Ordinal), "while it runs it cannot be uninstalled: " + hold.UninstallTip);
            playing.Clear();
            Await(other.LookForRunningAsync());
            Check(GameViewModel.IsOwnFolder(Path.Combine(spare, "holdthegap"), spare) && !GameViewModel.IsOwnFolder(spare, spare)
                && !GameViewModel.IsOwnFolder(Path.Combine(spare, "holdthegap", "Data"), spare) && !GameViewModel.IsOwnFolder(home.Path, spare)
                && !GameViewModel.IsOwnFolder(Path.Combine(spare, "..", "elsewhere"), spare),
                "Dampf only ever deletes a folder right in the games folder (not that folder, nothing below a game, nothing outside it)");
            other.Stop();
        }

        // Started again: no station (the ticket is kept), the games straight away.
        window.Close();
        var again = NewModel();
        bool left = false;
        again.TrainLeaves += () => left = true;
        Check(again.IsSignIn && !again.NeedsPassword, "started again: the station, without the ticket booth");
        Check(again.LogDays.Sum(d => d.Lines.Count) >= 3, "and the log is still there");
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
        Check(!DeveUpdater.Client.Dampf.Sound.SoundBoard.Enabled && !Saved(settings).Sound, "the sound can be turned off (after one last sad poot)");
        again.ToggleSoundCommand.Execute(null);
        Check(DeveUpdater.Client.Dampf.Sound.SoundBoard.Enabled && again.Sound, "and on again");

        // The password changed on the server: back to the station, and it says why.
        passwordChanged = true;
        Await(again.LoadGamesAsync());
        Check(again.IsSignIn && again.SignInProblem != null && Saved(settings).Ticket == null, "a changed password: back to the station: " + again.SignInProblem);
        passwordChanged = false;

        // No server: the games from last time, still playable.
        var third = NewModel();
        third.Password = Password;
        Await(third.SignInCommand.ExecuteAsync(null));
        offline = true;
        var fourth = NewModel();
        Await(fourth.LoadGamesAsync());
        Check(fourth.ListProblem != null && fourth.Games.Count == 3, "without the server, the games from last time are listed: " + fourth.ListProblem);
        Check(fourth.Games.Single(g => g.Name == "lowbeam") is { Main.State: ScreenState.UpToDate, Status: "Playable, server not reachable" }, "and an installed game can still be played (and it says why it is not checked)");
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

        // Lowbeam updating: the status bar's trip. Reports as the update engine makes them.
        var strip = showWindow.GetVisualDescendants().OfType<ProgressTrain>().Single();
        double room = strip.Room;
        void Report(UpdateStage stage, double done, double build = -1)
        {
            const long total = 1_000_000;
            var report = new UpdateProgress(stage, (long)(done * total), total, l.Main.Status) { BuildDone = build < 0 ? 0 : (long)(build * total), BuildTotal = build < 0 ? 0 : total };
            l.Main.Progress = report.Fraction * 100;
            l.Main.BuildProgress = report.BuildFraction * 100;
            l.Report(report);
        }

        h.IsWaiting = true;
        l.Main.Installed = true;
        l.Main.State = ScreenState.Working;
        l.Main.StepText = "Step 3 of 4: Downloading, and building from the files you have";
        l.Main.Status = "Downloading the parts you do not have yet";
        l.Main.IsIndeterminate = false;
        l.Main.Detail = "Downloading: 655 MB of 1.42 GB · 38 MB/s · about 21 s left";
        l.Main.BuildDetail = "From your files: 7.0 GB of 9.9 GB · 410 MB/s · about 7 s left";
        l.Main.Speed = 38 * 1024 * 1024;
        l.Main.BuildSpeed = 410 * 1024 * 1024;
        Check(show.Busy == l, "the status bar follows the update");
        Report(UpdateStage.Downloading, 0.46, 0.71);
        Pump();
        foreach (var gauge in showWindow.GetVisualDescendants().OfType<PressureGauge>())
        {
            gauge.Settle();
        }

        strip.Settle();
        Check(strip.TrainX < 1 && strip.SignalArm == 0 && strip.TrackGang.OnTheLine && !strip.GroundCrew.OnTheLine && strip.TrackGang.Head > room * 0.4,
            "downloading and building: the ground crew is done, the track gang lays the rails (as far as both together), the train waits at the red signal");
        Save(showWindow, output, "dampf-updating");

        // The juice and a whole trip (for the film): switching games, turning a valve, then an update from the start:
        // looking at the files, the download (the train) while the gang builds from the player's files (quicker, as on
        // a real disk), the signal clearing, installing, and the train steaming off while a new one comes.
        int reel = 0;
        var showSmoke = showWindow.View.SmokeLayer;
        void Frames(double seconds, Action<double>? each = null)
        {
            int count = (int)Math.Round(seconds * 30);
            for (int i = 0; i < count; i++)
            {
                each?.Invoke(count > 1 ? (double)i / (count - 1) : 1); // 0 to 1, both included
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

                strip.Step(1 / 30.0);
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
        Frames(0.8);
        show.Selected = l;
        Frames(0.8);
        showWindow.GetVisualDescendants().OfType<SteamPipe>().First().TurnValve();
        Frames(0.6);

        l.Main.State = ScreenState.UpToDate; // this update is over: the next one is a new trip
        l.Main.Status = "Up to date. Ready to play.";
        Frames(4.5);
        Check(!strip.Shunting && strip.TrainX < 1, "a new trip starts at the start of the line");
        l.Main.State = ScreenState.Working;
        l.Main.Status = "Looking at the files you already have";
        Check(show.Busy == l && l.TrainAt == 0 && l.GroundAt < 0, "a new update, a new line to build");

        // Nobody passes the one in front, ever: checked on every frame of the trip.
        bool passed = false;
        void Watch()
        {
            var (ground, groundOn) = strip.GroundCrew;
            var (gang, gangOn) = strip.TrackGang;
            passed |= (groundOn && gangOn && gang > ground - strip.CrewLength + 0.5)
                || (gangOn && strip.Nose > gang - strip.CrewLength + 0.5)
                || (groundOn && strip.Nose > ground - strip.CrewLength + 0.5);
        }

        int puffs = showSmoke.Puffed;
        Frames(2, t =>
        {
            Report(UpdateStage.Scanning, t);
            Watch();
        });
        Check(!showSmoke.Steaming && showSmoke.Puffed > puffs, "after start-up the window is clear, but the little train puffs while it waits to run");
        Check(strip.GroundCrew.OnTheLine && strip.TrainX < 1 && strip.SignalArm == 0, "looking at the player's files: the ground crew lays the bed; the train waits at the red signal");
        l.Main.Status = "Downloading 1.4 GB and building 9.9 GB from the files you have";
        Frames(5.5, t =>
        {
            Report(UpdateStage.Downloading, t, Math.Min(1, t * 1.6));
            Watch();
        });
        Check(strip.TrainX < 1 && strip.SignalArm == 0, "while the line is built the train waits");
        Frames(1.5, _ => Watch()); // the gang reaches the end, and steps off the line
        Check(!strip.TrackGang.OnTheLine && !strip.GroundCrew.OnTheLine, "both crews are done and off the line");
        l.Main.Status = "Putting the new files in place";
        Frames(2, t =>
        {
            Report(UpdateStage.Installing, t);
            Watch();
        });
        Frames(2.5, _ => Watch());
        Check(strip.SignalArm > 0.99 && Math.Abs(strip.TrainX - room) < 1.5, $"the line is finished: the signal clears, and the train runs to its end while the new files are put in place (x {strip.TrainX:0.0} of {room:0.0}, arm {strip.SignalArm:0.00})");
        l.Main.Speed = l.Main.BuildSpeed = 0;
        l.Main.State = ScreenState.UpToDate; // arrived
        l.Main.Status = "Up to date. Ready to play.";
        Check(show.Busy == null, "after the update the status bar lets go of the game");
        Check(strip.Shunting, "the update is over: the little train steams off to the right");
        Frames(0.35);
        Save(showWindow, output, "dampf-arrived", drift: false);
        Frames(4.2);
        Check(!strip.Shunting && !strip.Building, "and the next train has rolled in and waits at the start of a finished line");

        // Steps that go quickly one after another: whoever follows waits behind the crew in front (as the train does).
        l.Main.State = ScreenState.Working;
        l.Main.Speed = 38 * 1024 * 1024;
        Report(UpdateStage.Scanning, 0.3);
        Frames(1, _ => Watch());
        Report(UpdateStage.Scanning, 1);
        Report(UpdateStage.Downloading, 0.9, 0.9);
        Frames(0.6, _ => Watch());
        Check(strip.GroundCrew.OnTheLine && strip.TrackGang.OnTheLine, "the track gang catches up with the ground crew, and follows it");
        Save(showWindow, output, "dampf-signal", drift: false);
        Report(UpdateStage.Downloading, 1, 1);
        Report(UpdateStage.Installing, 1);
        Frames(3, _ => Watch());
        Check(!passed, "nobody passed the one in front: not the gang the ground crew, not the train a crew");
        l.Main.State = ScreenState.UpToDate;
        Frames(4.5);

        // Putting the files in place is often over in a moment: the train still runs the line and off to the right.
        l.Main.State = ScreenState.Working;
        Report(UpdateStage.Scanning, 1);
        Report(UpdateStage.Downloading, 1, 1);
        Frames(1.5);
        Report(UpdateStage.Installing, 1);
        l.Main.State = ScreenState.UpToDate;
        Check(strip.Shunting && strip.TrainX < 1, "installing over before the train got going: it still sets off to the right");
        Frames(4.5);
        Check(!strip.Shunting && strip.TrainX < 1 && !strip.Building, "and the next train waits at the start of a finished line");
        int idle = showSmoke.Puffed;
        showWindow.GetVisualDescendants().OfType<SteamPipe>().First().Blow(2);
        Frames(1.5);
        Check(showSmoke.Puffed == idle, "with nothing to do, no smoke: the little train waits without it, and a pipe blowing makes no steam after start-up");

        show.Selected = f;
        Save(showWindow, output, "dampf-ready");
        f.Main.State = ScreenState.UpToDate; // installed (as staged above; a check of the test game may have changed it)
        f.Main.Error = "Nobody has said yet which program starts this game.";
        Check(f is { Status: "Does not start", Mood: GameMood.Trouble }, $"a game that does not start says so (not that the server cannot be reached): {f.Status}, {f.Mood}, {f.Main.State}, offline {f.Main.Offline}");
        f.Main.Error = null;
        show.ShowPageCommand.Execute(DampfPage.Settings);
        var list = showWindow.View.FindControl<DockPanel>("GamesList")!;
        Pump();
        Check(!list.IsEffectivelyVisible, "the settings page hides the games");
        Save(showWindow, output, "dampf-settings");
        show.ShowPageCommand.Execute(DampfPage.Log);
        Pump();
        Check(!list.IsEffectivelyVisible && show.LogDays.Count > 0, "the Log page, without the games");
        Save(showWindow, output, "dampf-log");
        show.ShowPageCommand.Execute(DampfPage.Library);
        show.Selected = f;
        var askedThere = show.AskAsync("Uninstall Friday Deploy?", @"This deletes D:\Dampf\Games\fridaydeploy (795 MB) from this PC, with everything in it: also save games and settings Friday Deploy keeps in its own folder. It stays in your list, so Install puts it back.", "Uninstall", "Keep it");
        Juice.Step(1);
        Save(showWindow, output, "dampf-uninstall", drift: false);
        show.AnswerNoCommand.Execute(null);
        Check(askedThere.IsCompleted && !askedThere.Result && show.Question == null, "the question card: Keep it answers no");
        show.ShowPageCommand.Execute(DampfPage.Library);
        Pump();
        Check(list.IsEffectivelyVisible, "and back in the library they are there again");
        HiddenChecks(showWindow, show, output, settings, () => NewModel(@"D:\Dampf\Games"));
        showWindow.Close();

        var linuxWindow = new DampfWindow(linux, minimized: false);
        linuxWindow.Show();
        Quiet(linuxWindow);
        Settle(m => m.Games.All(g => g.Icon != null), linux);
        linux.Selected = linux.Games.Single(g => g.Name == "fridaydeploy");
        Save(linuxWindow, output, "dampf-linux");
        linuxWindow.Hide(); // (not closed: see HiddenChecks)
        TextChecks(NewModel(@"C:\Users\MaximilianFeatherstone\Downloads\Dampf\Games"), output);
        linuxWindow.Close();
        Check(refused.IsEmpty, "to the end, every request about a game carried Dampf's ticket: " + string.Join(", ", refused.Take(3)));
        Check(fake.AskedByWindow.IsEmpty, "to the end, no request was started on the window's thread (it could hold the window): " + string.Join(", ", fake.AskedByWindow.Distinct().Take(5)));
        Console.WriteLine("All Dampf checks passed.");
    }

    /// <summary>The colours of the pixels of <paramref name="picture"/> in <paramref name="area"/> (in its pixels).</summary>
    private static List<Avalonia.Media.Color> Pixels(RenderTargetBitmap picture, Rect area)
    {
        var rect = new PixelRect((int)area.X, (int)area.Y, (int)area.Width, (int)area.Height).Intersect(new PixelRect(picture.PixelSize));
        var pixels = new byte[rect.Width * rect.Height * 4];
        var pinned = System.Runtime.InteropServices.GCHandle.Alloc(pixels, System.Runtime.InteropServices.GCHandleType.Pinned);
        try
        {
            picture.CopyPixels(rect, pinned.AddrOfPinnedObject(), pixels.Length, rect.Width * 4);
        }
        finally
        {
            pinned.Free();
        }

        var colours = new List<Avalonia.Media.Color>(rect.Width * rect.Height);
        for (int i = 0; i < pixels.Length; i += 4)
        {
            colours.Add(Avalonia.Media.Color.FromArgb(pixels[i + 3], pixels[i + 2], pixels[i + 1], pixels[i]));
        }

        return colours;
    }

    /// <summary>How many pixels of <paramref name="picture"/> are not fully opaque.</summary>
    private static int SeeThrough(RenderTargetBitmap picture)
    {
        var size = picture.PixelSize;
        var pixels = new byte[size.Width * size.Height * 4];
        var pinned = System.Runtime.InteropServices.GCHandle.Alloc(pixels, System.Runtime.InteropServices.GCHandleType.Pinned);
        try
        {
            picture.CopyPixels(new PixelRect(size), pinned.AddrOfPinnedObject(), pixels.Length, size.Width * 4);
        }
        finally
        {
            pinned.Free();
        }

        int count = 0;
        for (int i = 3; i < pixels.Length; i += 4)
        {
            count += pixels[i] < 255 ? 1 : 0;
        }

        return count;
    }

    /// <summary>
    /// The picture of the old look that the wave takes away, on a screen at 150%: it covers the window exactly (it was
    /// drawn zoomed in, with only two thirds of it stretched over the window). A picture that is red on its left 60% and
    /// blue on the rest must be blue at 70% of the way across.
    /// </summary>
    private static void PictureChecks()
    {
        var two = new Grid { ColumnDefinitions = new ColumnDefinitions("120,80"), Width = 200, Height = 100 };
        two.Children.Add(new Border { Background = Avalonia.Media.Brushes.Red });
        var blue = new Border { Background = Avalonia.Media.Brushes.Blue };
        Grid.SetColumn(blue, 1);
        two.Children.Add(blue);
        var host = new Window { Content = two, Width = 200, Height = 100 };
        host.Show();
        Pump();
        using var picture = new RenderTargetBitmap(new PixelSize(300, 150), new Vector(144, 144)); // 150%
        picture.Render(two);
        using var shown = new RenderTargetBitmap(new PixelSize(200, 100));
        using (var context = shown.CreateDrawingContext())
        {
            LookSwitch.DrawPicture(context, picture, new Rect(0, 0, 200, 100));
        }

        Avalonia.Media.Color At(int x, int y)
        {
            var pixel = new byte[4];
            var pinned = System.Runtime.InteropServices.GCHandle.Alloc(pixel, System.Runtime.InteropServices.GCHandleType.Pinned);
            try
            {
                shown.CopyPixels(new PixelRect(x, y, 1, 1), pinned.AddrOfPinnedObject(), 4, 4);
            }
            finally
            {
                pinned.Free();
            }

            return Avalonia.Media.Color.FromArgb(pixel[3], pixel[2], pixel[1], pixel[0]); // BGRA
        }

        host.Close();
        var left = At(40, 50);
        var right = At(140, 50);
        Check(left.R > 200 && left.B < 60 && right.B > 200 && right.R < 60, $"on a screen at 150% the picture of the old look lines up with the window, not zoomed in (at 20%: {left}, at 70%: {right})");
    }

    /// <summary>
    /// Hidden mode: K, F and C held down together on Dampf's window (by anyone, no password) change the look with a wave
    /// from the little locomotive, and the hidden game is in the list, marked. It stays on after a restart; the keys again
    /// go back. The keys are pressed the way a keyboard would, on the window.
    /// </summary>
    private static void HiddenChecks(DampfWindow window, DampfViewModel model, string output, string settings, Func<DampfViewModel> newModel)
    {
        void Down(Avalonia.Input.Key key, Avalonia.Input.PhysicalKey physical, string symbol) => window.KeyPress(key, Avalonia.Input.RawInputModifiers.None, physical, symbol);
        void Up(Avalonia.Input.Key key, Avalonia.Input.PhysicalKey physical, string symbol) => window.KeyRelease(key, Avalonia.Input.RawInputModifiers.None, physical, symbol);
        void K(bool down) => (down ? (Action<Avalonia.Input.Key, Avalonia.Input.PhysicalKey, string>)Down : Up)(Avalonia.Input.Key.K, Avalonia.Input.PhysicalKey.K, "k");
        void F(bool down) => (down ? (Action<Avalonia.Input.Key, Avalonia.Input.PhysicalKey, string>)Down : Up)(Avalonia.Input.Key.F, Avalonia.Input.PhysicalKey.F, "f");
        void C(bool down) => (down ? (Action<Avalonia.Input.Key, Avalonia.Input.PhysicalKey, string>)Down : Up)(Avalonia.Input.Key.C, Avalonia.Input.PhysicalKey.C, "c");
        void Keys()
        {
            K(true);
            F(true);
            C(true);
            C(false);
            F(false);
            K(false);
            Pump();
        }

        var lookSwitch = window.View.FindControl<LookSwitch>("Switch")!;

        // The wave, frame by frame (with DAMPF_FRAMES or DAMPF_WAVE_FRAMES: every frame, for a film), and a picture half-way.
        void Wave(string name, double picture)
        {
            string? frames = Environment.GetEnvironmentVariable("DAMPF_WAVE_FRAMES") ?? Environment.GetEnvironmentVariable("DAMPF_FRAMES");
            if (frames != null)
            {
                Directory.CreateDirectory(frames);
            }

            // The picture of the old look covers the window: nothing of the new look shows through it.
            Check(lookSwitch.Picture is { } old && SeeThrough(old) == 0, $"the picture of the old look ({name}) is not see-through anywhere: {(lookSwitch.Picture is { } p ? SeeThrough(p) : -1)} pixels are");
            for (int frame = 0; lookSwitch.IsPlaying && frame < 120; frame++)
            {
                Juice.Step(1 / 30.0);
                window.View.SmokeLayer.Step(1 / 30.0);
                if (frames != null)
                {
                    SaveFrame(window, Path.Combine(frames, $"hidden-{name}-{frame:D4}.png"));
                }

                if (frame == (int)(picture * 30))
                {
                    Save(window, output, $"dampf-hidden-{name}-wave", drift: false);
                }
            }
        }

        Check(model.Games.All(g => g.Name != "nightline") && !model.ShowsHidden, "a hidden game is not in the list");
        K(true);
        K(false);
        F(true);
        F(false);
        C(true);
        C(false);
        Pump();
        Check(!model.ShowsHidden, "K, F and C one after the other (not held together) do nothing");

        Keys();
        Check(model.ShowsHidden && lookSwitch.IsPlaying, "K, F and C held together: hidden mode (no password), and the old look goes away with a wave");
        Check(model.Games.Any(g => g is { Name: "nightline", Hidden: true }) && model.Selected?.Name == "nightline", "the hidden game is in the list (marked hidden), and shown");
        Check(DampfLook.IsSecret(window.View) && DampfLook.IsSecret(window.View.FindControl<ProgressTrain>("StripTrain")!.Train), "everything in the window takes on hidden mode's look, the drawn locomotive too");
        Settle(m => m.Selected is { Icon: not null, Main.State: not ScreenState.Checking }, model);
        Wave("on", picture: 0.75);
        Check(!lookSwitch.IsPlaying, "after the wave, only the new look is left");
        // At 150% (a high-DPI screen): the game's icon is in its frame in the picture, and the badge has its text (Avalonia
        // drew what is inside an element with a shadow out of place there).
        foreach (double scale in new[] { 1.25, 1.5 })
        {
            Check(lookSwitch.Hold(window.View, scale) && lookSwitch.Picture is { } hiDpi, $"a picture at {scale:P0}");
            var frame = window.View.GetVisualDescendants().OfType<Border>().Single(b => b.Name == "IconFrame");
            var badge = window.View.FindControl<Border>("HiddenBadge")!;
            Rect At(Visual v) => new Rect(v.TranslatePoint(default, window.View)!.Value * scale, v.Bounds.Size * scale);
            var icon = Pixels(lookSwitch.Picture!, At(frame).Deflate(20 * scale));
            var badgeText = Pixels(lookSwitch.Picture!, At(badge));
            bool iconThere = icon.Count(c => c.R > 150 && c.G > 150 && c.B > 150) > icon.Count / 20; // the test icon is mostly white steam
            bool textThere = badgeText.Any(c => c.R > 200 && c.G > 190 && c.B > 220);
            lookSwitch.Release();
            Check(iconThere && textThere, $"at {scale:P0} the picture of the old look has the game's icon in its frame and the badge's text in the badge (icon {iconThere}, text {textThere})");
        }

        Save(window, output, "dampf-hidden");
        Check(Saved(settings) is { ShowHidden: true }, "hidden mode is kept in dampf-settings.json");

        // A restart: still in hidden mode.
        var again = newModel();
        var againWindow = new DampfWindow(again, minimized: false);
        againWindow.Show();
        Quiet(againWindow);
        Check(DampfLook.IsSecret(againWindow.View) && again.IsSignIn, "started again: the station is in hidden mode's look too");
        Save(againWindow, output, "dampf-hidden-station");
        again.ShowLibrary();
        Await(again.LoadGamesAsync());
        Check(again.ShowsHidden && again.Games.Any(g => g.Name == "nightline"), "and still hidden mode, with the hidden game");
        again.Stop();
        againWindow.Hide(); // (not closed: closing Dampf's window shuts its sound down, for the rest of these checks too)

        // The keys again: back to the normal games and look; and again: hidden mode.
        Keys();
        Check(!model.ShowsHidden && model.Games.All(g => g.Name != "nightline") && !DampfLook.IsSecret(window.View), "the keys again: the normal games and look");
        Wave("off", picture: 0.75);
        Check(Saved(settings) is { ShowHidden: false }, "and that is kept too");
        Keys();
        Check(model.ShowsHidden && model.Games.Any(g => g.Name == "nightline"), "and again: hidden mode");
        Juice.Step(3);
        Keys();
        Juice.Step(3);
        Check(!model.ShowsHidden, "back to normal for the rest of these checks");
    }

    /// <summary>
    /// Long names and folders: every text in the window can be read to its end, in the window's first and smallest size,
    /// in both looks, while nothing happens and while a game updates. What does not fit gets smaller or goes on on the
    /// next line; nothing is cut off or ends in "…".
    /// </summary>
    private static void TextChecks(DampfViewModel model, string output)
    {
        const string Tichmuv = "Legend of Tichmuv: The Thirteenth Month";
        const string Endless = "The Extraordinarily Long Adventures of Bartholomew Featherstonehaugh in the Kingdom of Unpronounceable Places";
        const string OneWord = "Donaudampfschifffahrtsgesellschaftskapitän";
        model.ShowLibrary();
        var window = new DampfWindow(model, minimized: false);
        window.Show();
        Quiet(window);
        Await(model.LoadGamesAsync());
        Settle(m => m.Games.Count == 3 && m.Games.All(g => g.Icon != null && g.Main.State != ScreenState.Checking), model);
        var problems = new List<string>();

        void Name(GameViewModel game, string name)
        {
            game.Info = game.Info! with { DisplayName = name, TotalSize = 11_342_926_122, PublishedAt = new DateTimeOffset(2026, 12, 30, 16, 37, 0, TimeSpan.Zero) };
            game.Main.BuildText = "Build of 30 Dec 2026 16:37 · 11.3 GB · 12,306 files";
            game.Main.InstallDirectory = Path.Combine(model.Library, name.Replace(":", string.Empty).Replace(' ', '-').ToLowerInvariant());
            game.Main.Installed = true;
            game.Main.State = ScreenState.UpToDate;
            game.Main.Status = "Up to date. Ready to play.";
        }

        void Look(string when, bool picture = false)
        {
            foreach (var (size, width, height) in new[] { ("first size", 1220, 790), ("smallest size", 940, 620) })
            {
                window.Width = width;
                window.Height = height;
                for (int i = 0; i < 3; i++)
                {
                    Pump();
                    Juice.Step(2); // (a game's page that just came is done sliding in)
                }

                Pump();
                problems.AddRange(CutOff(window).Select(c => $"{when}, {size}: {c}"));
                if (picture)
                {
                    Save(window, output, "dampf-long-" + when.Replace(' ', '-') + (width == 940 ? "-small" : string.Empty), drift: false);
                }
            }
        }

        var (one, two, three) = (model.Games[0], model.Games[1], model.Games[2]);
        Name(one, Tichmuv);
        Name(two, Endless);
        Name(three, OneWord);
        model.Selected = one;
        Look("name", picture: true);
        var title = window.GetVisualDescendants().OfType<TextBlock>().Single(t => t.Name == "Title" && t.IsEffectivelyVisible);
        Check(title.TextLayout.TextLines.SkipLast(1).All(l => Tichmuv[l.FirstTextSourceIndex + l.Length - 1] is ' '), $"a long name goes on on the next line between two words ({title.TextLayout.TextLines.Count} lines at {title.FontSize})");
        model.Selected = two;
        Look("endless name", picture: true);
        model.Selected = three;
        Look("one word");
        Name(three, "Lowbeam");
        Look("short name");
        Check(title.FontSize == 64 && title.TextLayout.TextLines.Count == 1, $"a short name is as big as ever ({title.FontSize})");

        // While it updates, with the others waiting.
        foreach (var game in new[] { one, two })
        {
            model.Selected = game;
            game.Main.State = ScreenState.Working;
            game.Main.StepText = "Step 3 of 4: Downloading, and building from the files you have";
            game.Main.Status = "Downloading the parts you do not have yet";
            game.Main.IsIndeterminate = false;
            game.Main.Detail = "Downloading: 655 MB of 1.42 GB · 38 MB/s · about 21 s left";
            game.Main.BuildDetail = "From your files: 7.0 GB of 9.9 GB · 410 MB/s · about 7 s left";
            game.Main.Speed = 38 * 1024 * 1024;
            game.Main.BuildSpeed = 410 * 1024 * 1024;
            game.Report(new UpdateProgress(UpdateStage.Downloading, 460, 1000, game.Main.Status) { BuildDone = 710, BuildTotal = 1000 });
            (game == one ? two : one).IsWaiting = three.IsWaiting = true;
            Look(game == one ? "updating" : "endless updating", picture: true);
            game.Main.State = ScreenState.UpToDate;
            one.IsWaiting = two.IsWaiting = three.IsWaiting = false;
        }

        // A game that does not start, a question, the other pages, and a new Dampf: in both looks.
        model.Selected = one;
        one.Main.Error = $"The game could not be started: {one.Main.InstallDirectory}\\Binaries\\Win64\\Tichmuv-Win64-Shipping.exe is not there.";
        foreach (bool hidden in new[] { false, true })
        {
            if (hidden)
            {
                model.SecretKeys();
                Juice.Step(3);
                window.View.FindControl<LookSwitch>("Switch")!.Release();
                Name(one, Tichmuv); // (the list was made again)
                Name(two, Endless);
                Name(model.Games.Single(g => g.Hidden), Tichmuv);
            }

            string look = hidden ? "hidden mode" : "normal";
            Look(look + " problem", picture: hidden);
            one.Main.Error ??= "It does not start.";
            Pump();
            Check(window.GetVisualDescendants().OfType<Avalonia.Controls.Shapes.Ellipse>().Any(e => e.Classes.Contains("trouble") && e.IsEffectivelyVisible && e.Fill != null), $"a game that does not start has a red light in the list ({look})");
            model.DampfUpdateText = "Dampf 1.0.143 is here";
            Look(look + " new dampf", picture: hidden);
            model.DampfUpdateText = "Dampf 1.0.143 could not be downloaded. Try again later";
            Look(look + " dampf not downloaded");
            model.DampfUpdateText = null;
            foreach (var page in new[] { DampfPage.Settings, DampfPage.Log, DampfPage.Library })
            {
                model.ShowPageCommand.Execute(page);
                Look($"{look} {page}");
            }
        }

        var asked = model.AskAsync($"Uninstall {Endless}?", $"This deletes {two.Main.InstallDirectory} (11.3 GB) from this PC, with everything in it.", "Uninstall", "Keep it");
        Look("question", picture: true);
        model.AnswerNoCommand.Execute(null);
        Check(asked.IsCompleted, "the question is answered");
        model.SecretKeys();
        Juice.Step(3);
        window.Hide();
        Check(problems.Count == 0, $"every text can be read to its end, also long names in a small window{string.Concat(problems.Distinct().Select(p => "\n    " + p))}");
    }

    /// <summary>The texts in the window that cannot be read to their end: shortened with "…", or sticking out of what they are in.</summary>
    private static IEnumerable<string> CutOff(Window window)
    {
        foreach (var text in window.GetVisualDescendants().OfType<TextBlock>().Where(t => t.IsEffectivelyVisible && !string.IsNullOrEmpty(t.Text)))
        {
            const double Slack = 1.5;
            string what = $"'{text.Text}'";
            if (text.TextLayout.TextLines.Any(l => l.HasCollapsed))
            {
                yield return what + " ends in …";
                continue;
            }

            var needs = new Size(text.TextLayout.Width, text.TextLayout.Height);
            if (needs.Width > text.Bounds.Width + Slack || needs.Height > text.Bounds.Height + Slack)
            {
                yield return $"{what} needs {needs}, has {text.Bounds.Size}";
                continue;
            }

            // Between two lines there is a space, a hyphen, or the end of a folder's name; only a word longer than a line is broken.
            string all = text.Text!;
            if (text.TextLayout.TextLines.SkipLast(1).Select(l => l.FirstTextSourceIndex + l.Length).Any(end => end > 0 && end < all.Length && char.IsLetterOrDigit(all[end - 1]) && char.IsLetterOrDigit(all[end]))
                && !all.Contains("Donaudampfschiff", StringComparison.OrdinalIgnoreCase))
            {
                yield return what + " is broken in the middle of a word";
                continue;
            }

            bool scrolls = false;
            foreach (var around in text.GetVisualAncestors())
            {
                var at = text.TranslatePoint(default, around)!.Value;
                bool wide = at.X < -Slack || at.X + needs.Width > around.Bounds.Width + Slack;
                bool high = !scrolls && around is not Avalonia.Controls.Presenters.ScrollContentPresenter && (at.Y < -Slack || at.Y + needs.Height > around.Bounds.Height + Slack);
                scrolls |= around is Avalonia.Controls.Presenters.ScrollContentPresenter; // what is below can be scrolled to
                if (wide || high)
                {
                    yield return $"{what} at {at}, {needs}, sticks out of {around.GetType().Name} {(around as Control)?.Name} ({around.Bounds.Size})";
                    break;
                }
            }
        }
    }

    /// <summary>
    /// The mouse right at the edge of a button or a game's line: a button pressed there is still clicked (it squishes when
    /// pressed, but not out from under the mouse), and a line that leans in under the mouse does not flicker.
    /// </summary>
    private static void EdgeChecks(Window window, DampfViewModel model)
    {
        Settle(m => m.Games.Count == 3, model);
        void For(double seconds)
        {
            var until = DateTime.UtcNow.AddSeconds(seconds);
            while (DateTime.UtcNow < until)
            {
                Pump();
            }
        }

        void Click(Point at)
        {
            window.MouseMove(at);
            For(0.25);
            window.MouseDown(at, Avalonia.Input.MouseButton.Left);
            For(0.35); // it squishes
            window.MouseUp(at, Avalonia.Input.MouseButton.Left);
            For(0.25);
        }

        var nav = window.GetVisualDescendants().OfType<Button>().Where(b => b.Classes.Contains("nav")).ToList();
        var settings = nav.Single(b => Equals(b.Content, "Settings"));
        var library = nav.Single(b => Equals(b.Content, "Library"));
        foreach (var (button, page, edge) in new[] { (settings, DampfPage.Settings, 1.5), (library, DampfPage.Library, -1.5), (settings, DampfPage.Settings, -1.5), (library, DampfPage.Library, 1.5) })
        {
            Click(button.TranslatePoint(new Point(edge > 0 ? edge : button.Bounds.Width + edge, button.Bounds.Height / 2), window)!.Value);
            Check(model.Page == page, $"a click right at the {(edge > 0 ? "left" : "right")} edge of {button.Content} clicks it");
        }

        // Right above the top pipe's valve wheel (its rim is drawn into the header): the button there gets the click.
        var pipe = window.GetVisualDescendants().OfType<SteamPipe>().First();
        var aboveValve = pipe.TranslatePoint(new Point(pipe.Bounds.Width * pipe.ValveAt, -2), window)!.Value;
        var there = nav.First(b => b.TranslatePoint(new Point(0, 0), window)!.Value.X <= aboveValve.X && aboveValve.X < b.TranslatePoint(new Point(b.Bounds.Width, 0), window)!.Value.X);
        var otherPage = there == settings ? DampfPage.Library : DampfPage.Settings;
        model.ShowPageCommand.Execute(otherPage);
        int turns = pipe.Turns;
        Click(aboveValve);
        Check(model.Page != otherPage && pipe.Turns == turns, $"a click on {there.Content} right above the valve wheel clicks {there.Content}, not the valve");
        Click(pipe.TranslatePoint(new Point(pipe.Bounds.Width * pipe.ValveAt, pipe.Bounds.Height / 2), window)!.Value);
        Check(pipe.Turns == turns + 1, "the valve itself still turns when clicked");

        model.ShowPageCommand.Execute(DampfPage.Library);
        For(0.2);
        var item = window.GetVisualDescendants().OfType<ListBoxItem>().First();
        var line = item.GetVisualDescendants().OfType<Avalonia.Controls.Presenters.ContentPresenter>().First(); // the highlight
        var left = line.TranslatePoint(new Point(1.5, line.Bounds.Height / 2), window)!.Value;
        window.MouseMove(left);
        Pump();
        int flips = 0;
        bool over = item.IsPointerOver;
        var watch = DateTime.UtcNow.AddSeconds(0.8);
        while (DateTime.UtcNow < watch)
        {
            Pump();
            if (item.IsPointerOver != over)
            {
                flips++;
                over = item.IsPointerOver;
            }
        }

        Check(over && flips == 0, $"a game's line under the mouse at its very edge stays under the mouse (no flicker; changed {flips} times)");
        window.MouseMove(new Point(-50, -50));
        Pump();
    }

    /// <summary>
    /// A double-click on a game in the list starts it, also when another one was selected; a single click only selects it.
    /// A game that is not installed, runs already, or has an update waiting is left alone. (The test's games are no real
    /// programs: that one was started shows by the system refusing it.)
    /// </summary>
    private static void DoubleClickChecks(DampfWindow window, DampfViewModel model, GameViewModel ready, IDictionary<string, bool> playing)
    {
        bool launched = false;
        model.Launched += _ => launched = true;
        var other = model.Games.First(g => g != ready);

        // Clicks on the game's name this many times, and tells whether it was started.
        bool Clicked(GameViewModel game, int times)
        {
            launched = false;
            ready.Main.Error = other.Main.Error = null;
            Settle(_ => true, model);
            var name = window.GetVisualDescendants().OfType<ListBoxItem>().Single(i => i.DataContext == game).GetVisualDescendants().OfType<TextBlock>().First(t => t.Text == game.DisplayName);
            var at = name.TranslatePoint(new Point(12, name.Bounds.Height / 2), window)!.Value;
            window.MouseMove(at);
            for (int i = 0; i < times; i++)
            {
                window.MouseDown(at, Avalonia.Input.MouseButton.Left);
                window.MouseUp(at, Avalonia.Input.MouseButton.Left);
            }

            var until = DateTime.UtcNow.AddSeconds(times == 2 && game == ready && game.CanPlay ? 30 : 0.7); // (0.7: longer than a double-click may take, for the next one)
            while (!(launched || game.Main.Error != null) && DateTime.UtcNow < until)
            {
                Pump();
            }

            Check(model.Selected == game, $"a click on {game.DisplayName} selects it");
            return launched || game.Main.Error != null;
        }

        model.Selected = other;
        Check(ready.CanPlay && !Clicked(ready, 1), "one click on a game does not start it");
        Thread.Sleep(600);
        model.Selected = other;
        Check(Clicked(ready, 2), "a double-click on a game in the list starts it: " + (ready.Main.Error ?? "started"));
        Settle(_ => !ready.Main.IsStarting, model);
        ready.Main.Error = null;

        playing[ready.Main.InstallDirectory] = true;
        Await(model.RefreshAsync());
        Check(ready.IsRunning && !Clicked(ready, 2), "not when it runs already");
        playing.Clear();
        Await(model.RefreshAsync());
        Settle(_ => !ready.IsRunning, model);

        var (state, installed) = (other.Main.State, other.Main.Installed);
        foreach (var not in new[] { ScreenState.NotInstalled, ScreenState.UpdateAvailable })
        {
            other.Main.State = not;
            Thread.Sleep(600);
            Check(!Clicked(other, 2) && other.Main.State == not && !other.IsBusy, $"a double-click on a game that cannot be played yet does nothing ({not})");
        }

        (other.Main.State, other.Main.Installed) = (state, installed);
        model.Selected = ready;
        window.MouseMove(new Point(-50, -50));
        Pump();
    }

    /// <summary>An update as building a line: a crew per step, in order, never back; the train once the line is finished.</summary>
    private static void TripChecks()
    {
        static UpdateProgress At(UpdateStage stage, double done, double build = -1)
            => new(stage, (long)(done * 1000), 1000, "") { BuildDone = build < 0 ? 0 : (long)(build * 1000), BuildTotal = build < 0 ? 0 : 1000 };
        var trip = new Trip();
        trip.Report(At(UpdateStage.Checking, 0));
        Check(trip.Ground < 0 && trip.Track < 0 && trip.Train == 0 && !trip.Clear, "asking the server: no crew yet");
        trip.Report(At(UpdateStage.Scanning, 0.4));
        Check(trip.Ground == 0.4 && trip.Track < 0, "looking at the player's files: the ground crew lays the bed");
        trip.Report(At(UpdateStage.Downloading, 0.5, 0.9));
        Check(trip.Ground == 1 && trip.Track == 0.7 && trip.Train == 0 && !trip.Clear, "downloading and building: the ground crew is done, the track gang is as far as both together");
        trip.Report(At(UpdateStage.Downloading, 0.1)); // a few parts downloaded again (they changed on the disk meanwhile)
        trip.Report(At(UpdateStage.Checking, 0)); // a newer build was published meanwhile
        trip.Report(At(UpdateStage.Scanning, 0.2));
        Check(trip.Ground == 1 && trip.Track == 0.7, "parts downloaded again, or starting over with a newer build: nothing goes back");
        trip.Report(At(UpdateStage.Installing, 0.5));
        Check(trip.Clear && trip.Track == 1 && trip.Train == 0.5, "putting the files in place: the line is finished, the signal clears, the train runs");
        trip.Reset();
        trip.Report(At(UpdateStage.Scanning, 0));
        trip.Report(At(UpdateStage.Building, 0.4));
        Check(trip.Ground == 1 && trip.Track == 0.4, "nothing to download: the track gang lays the rails from the player's own files");
        trip.Reset();
        trip.Report(At(UpdateStage.Scanning, 1));
        trip.Report(At(UpdateStage.Installing, 0));
        Check(trip.Track < 0 && trip.Clear, "nothing to download or build: no track gang, and the line is finished");
    }

    /// <summary>Dampf comes prebuilt; the server puts its address and key at the end of the file, and Dampf takes them from there.</summary>
    private static void TrailerChecks(string root)
    {
        string program = Path.Combine(root, "trailer", "Dampf.exe");
        Directory.CreateDirectory(Path.GetDirectoryName(program)!);
        byte[] key = [1, 2, 3, 4];
        File.WriteAllBytes(program, [.. TestFolder.Random(50_000, 7), .. BrandingTrailer.For(new Branding { App = Core.Dampf.Name, DisplayName = Core.Dampf.DisplayName, ServerUrl = "https://dup.example.org/", PublicKey = Convert.ToBase64String(key) })]);
        var context = ClientContext.Create([], out var problem, program);
        Check(context is { IsDampf: true, Branded: true } && context.Server.AbsoluteUri == "https://dup.example.org/" && context.PublicKey!.SequenceEqual(key) && problem == null,
            "a prebuilt Dampf takes its server's address and key from the end of its own file");
        File.WriteAllBytes(program, TestFolder.Random(50_000, 7));
        Check(ClientContext.Create([], out problem, program) == null && problem != null, "without them (and nothing on the command line) it says it does not know its server");
        Check(ClientContext.Create(["--server", "http://localhost:5000/", "--app", "dampf"], out _, program) is { IsDampf: true, Branded: false }, "a development build: from the command line");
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
        Check(Saved(file).GamesFolder == "MyGames" && normalised.Library == Path.Combine(folder, "MyGames"),
            "a full path below Dampf's folder in the file becomes relative when Dampf starts (the same folder)");
        new DampfSettings { GamesFolder = Path.Combine(root, "Elsewhere") }.Save(file);
        _ = new DampfViewModel(context0, file);
        Check(Saved(file).GamesFolder == Path.Combine(root, "Elsewhere"), "one elsewhere is left as it is");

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
        var after = Saved(file);
        Check(after.GamesFolder == @"D:\Spiele" && after.UpdateGames, "a setting changed in Dampf keeps what was changed in the file meanwhile");
        Check(new DampfViewModel(context, file).Library == DampfSettings.ResolveFolder(@"D:\Spiele", folder), "and the next start uses the new games folder");

        // The disk is busy (a big game being installed): Dampf goes on at once, and the change is written when it can be.
        using (var busy = new ManualResetEventSlim())
        {
            DiskQueue.Add(busy.Wait);
            model.UpdateGames = false;
            Check(!model.UpdateGames && DampfSettings.Load(file).UpdateGames, "a setting changes at once, also when the disk takes its time");
            busy.Set();
            Check(!Saved(file).UpdateGames, "and it is saved when the disk is ready");
        }

        // A file with a typo is left alone, and Dampf says why.
        File.WriteAllText(file, "{ \"gamesFolder\": \"Games\", oops }");
        var broken = new DampfViewModel(context, file);
        broken.Smoke = false;
        DiskQueue.Finish(TimeSpan.FromMinutes(1));
        Pump();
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

    /// <summary>The settings file, once what Dampf saves in the background is in it.</summary>
    private static DampfSettings Saved(string file)
    {
        Check(DiskQueue.Finish(TimeSpan.FromMinutes(1)), "what Dampf saves is written");
        return DampfSettings.Load(file);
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
