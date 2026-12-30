using System.Diagnostics;
using System.Net;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Media.Imaging;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using DeveUpdater.Client;
using DeveUpdater.Client.ViewModels;
using DeveUpdater.Client.Views;
using DeveUpdater.Core.Client;
using DeveUpdater.Core.Index;
using DeveUpdater.Core.Publishing;
using DeveUpdater.Core.Tests;
using DeveUpdater.Tests;

// Headless checks of the downloader against an in-memory server: install, a download paused half-way, up to date, an
// automatic update, offline, no build yet, unexpected errors, the downloader updating itself, and the "unknown server"
// message, each rendered (light, and some dark).
// Screenshots go to the output folder (default artifacts/ui-tests).

AppBuilder.Configure<App>().UseSkia().UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false }).SetupWithoutStarting();
SynchronizationContext.SetSynchronizationContext(new AvaloniaSynchronizationContext());
var output = args.Length == 0 ? "artifacts/ui-tests" : args[0];
Directory.CreateDirectory(output);
if (Environment.GetEnvironmentVariable("DAMPF_ONLY") == "1")
{
    DeveUpdater.Client.Tests.DampfChecks.Run(output); // only Dampf's checks (quicker while working on Dampf)
    return 0;
}

using var server = new TestFolder();
using var signer = BuildSigner.Create();
var catalog = new AppCatalog(server.Path, TimeSpan.FromSeconds(30), 4096, signer);
var now = DateTimeOffset.UtcNow;
void Publish(string app)
{
    now = now.AddMinutes(10);
    catalog.Tick(now);
    var state = catalog.Tick(now.AddMinutes(1)).Single(a => a.Name == (app.Contains('@') ? app : app + "@win-x64"));
    catalog.Publish(state);
}

server.Write("apps/game1/settings.json", """{ "displayName": "Unreal Game 1" }""");
server.Write("incoming/game1/win-x64/UnrealGame1.exe", TestFolder.Random(300_000, 1));
server.Write("incoming/game1/win-x64/Game/Content/Paks/pakchunk0-Windows.pak", TestFolder.Random(4_000_000, 2));
server.Write("incoming/game1/win-x64/Game/Config/DefaultGame.ini", "[/Script/Engine]\n");
server.Sub("incoming/empty-game");
Publish("game1");
catalog.Tick(now.AddMinutes(30));

var fake = new FakeServer(catalog);
using var install = new TestFolder();
var context = new ClientContext { App = "game1", DisplayName = "Unreal Game 1", Server = FakeServer.Address, PublicKey = signer.PublicKey, InstallDirectoryOverride = Path.Combine(install.Path, "Unreal Game 1"), SettingsPath = Path.Combine(install.Path, "settings.json") };
var window = new MainWindow();
var model = new MainViewModel(context) { View = window, Handler = fake, WaitInterval = TimeSpan.FromMilliseconds(100) };
window.Content = model;
window.Title = model.WindowTitle;
window.Show();

// Tooltips on every control (the owner's rule).
Settle();
var untipped = window.GetVisualDescendants().OfType<Control>().Where(c => c is Button or TextBox or ProgressBar && ToolTip.GetTip(c) == null).ToList();
Check(untipped.Count == 0, "every button, text box and progress bar has a tooltip" + (untipped.Count > 0 ? ": missing on " + string.Join(", ", untipped.Select(c => c.GetType().Name)) : string.Empty));

// 1. Not installed yet.
Await(model.CheckAsync());
Check(model.State == ScreenState.NotInstalled && model.ButtonText == "Install", "a new player sees Install");
Check(model.BuildText!.Contains("4.3 MB", StringComparison.Ordinal) && model.BuildText.Contains("3 files", StringComparison.Ordinal), "the build on the server is described: " + model.BuildText);
Save(window, output, "not-installed");

// 2. Installing, paused half-way through the download so the progress shows.
using var gate = new ManualResetEventSlim(false);
int fileRequests = 0;
fake.Intercept = r =>
{
    if (r.RequestUri!.AbsolutePath.Contains("/files/", StringComparison.Ordinal) && Interlocked.Increment(ref fileRequests) > 2)
    {
        gate.Wait(TimeSpan.FromMinutes(3)); // far longer than any wait below: released by the check
    }

    return null;
};
var installing = model.MainActionCommand.ExecuteAsync(null);
var until = DateTime.UtcNow.AddSeconds(90);
while (!(model.StepText?.Contains("Downloading", StringComparison.Ordinal) == true && model.Progress > 0) && DateTime.UtcNow < until)
{
    Pump();
}

Thread.Sleep(700); // a moment more, so the speed and time left appear
Pump();
Check(model.State == ScreenState.Working && model.ButtonText == "Cancel" && model.MainActionCommand.CanExecute(null), $"while installing the button cancels (and can be clicked): state {model.State}, button {model.ButtonText}, clickable {model.MainActionCommand.CanExecute(null)}, step {model.StepText}, progress {model.Progress:0}%");
Check(model.StepText!.StartsWith("Step 3 of 4", StringComparison.Ordinal), "the step is named: " + model.StepText);
Save(window, output, "downloading");
Application.Current!.RequestedThemeVariant = ThemeVariant.Dark;
Save(window, output, "downloading-dark");
Application.Current.RequestedThemeVariant = ThemeVariant.Light;
gate.Set();
fake.Intercept = null;
Await(installing);
Check(model.State == ScreenState.UpToDate && model.ButtonText == "Play", "after installing: Play");
Check(File.Exists(Path.Combine(install.Path, "Unreal Game 1", "Game", "Content", "Paks", "pakchunk0-Windows.pak")), "the game is in the install folder");
Save(window, output, "up-to-date");

// 3. A new build: opening the downloader updates by itself, downloading only what changed.
var pak = File.ReadAllBytes(server["incoming/game1/win-x64/Game/Content/Paks/pakchunk0-Windows.pak"]);
pak[2_000_000] ^= 0xFF;
server.Write("incoming/game1/win-x64/Game/Content/Paks/pakchunk0-Windows.pak", pak);
Publish("game1");
long served = fake.BytesServed;
Await(model.StartAsync());
Check(model.State == ScreenState.UpToDate, "the update ran by itself");
Check(fake.BytesServed - served == 4096, $"one block downloaded ({fake.BytesServed - served} bytes)");
Check(model.Detail!.Contains("came from files you already had", StringComparison.Ordinal), "the result says what was reused: " + model.Detail);
Save(window, output, "updated");

// 3a. An update that downloads and builds at the same time: two bars. The download is held up here, and building the
// new files from the player's own files still finishes meanwhile.
pak = File.ReadAllBytes(server["incoming/game1/win-x64/Game/Content/Paks/pakchunk0-Windows.pak"]);
for (int i = 0; i < 4; i++)
{
    pak[300_000 + (i * 900_000)] ^= 0xFF;
}

server.Write("incoming/game1/win-x64/Game/Content/Paks/pakchunk0-Windows.pak", pak);
Publish("game1");
using var hold = new ManualResetEventSlim(false);
fake.Intercept = r =>
{
    if (r.RequestUri!.AbsolutePath.Contains("/files/", StringComparison.Ordinal))
    {
        hold.Wait(TimeSpan.FromMinutes(3)); // released by the check
    }

    return null;
};
var both = model.StartAsync();
until = DateTime.UtcNow.AddSeconds(90);
while (!(model.HasBuildBar && model.BuildProgress >= 100) && DateTime.UtcNow < until)
{
    Pump();
}

Thread.Sleep(700);
Pump();
Check(model.HasBuildBar && model.BuildProgress >= 100 && model.Progress < 100, $"the new files are built from the player's own files while the download is still going: two bars (download {model.Progress:0}%, building {model.BuildProgress:0}%)");
Check(model.StepText!.StartsWith("Step 3 of 4: Downloading, and building", StringComparison.Ordinal) && model.BuildDetail!.StartsWith("From your files:", StringComparison.Ordinal) && model.Detail!.StartsWith("Downloading:", StringComparison.Ordinal),
    $"both bars are named: {model.StepText} / {model.Detail} / {model.BuildDetail}");
Save(window, output, "download-and-build");
hold.Set();
fake.Intercept = null;
Await(both);
Check(model.State == ScreenState.UpToDate && !model.HasBuildBar, "then the update finishes, and the second bar goes away");

// 3b. A new build is being uploaded: the downloader waits for it (Play still works), then updates by itself. Another
// window, where nothing is installed yet, changes its folder meanwhile: it waits too, then downloads it there.
var receiver = new DeveUpdater.Core.Uploading.UploadReceiver(catalog, signer);
var elsewhere = new MainViewModel(context with { InstallDirectoryOverride = Path.Combine(install.Path, "first"), SettingsPath = Path.Combine(install.Path, "elsewhere-settings.json") })
{
    View = new ClosingView { Folder = Path.Combine(install.Path, "second") },
    Handler = fake,
    WaitInterval = TimeSpan.FromMilliseconds(100),
};
Await(elsewhere.CheckAsync());
using (var next = new TestFolder())
{
    foreach (var f in Directory.EnumerateFiles(server["incoming/game1/win-x64"], "*", SearchOption.AllDirectories))
    {
        next.Write(DeveUpdater.Core.Index.BuildPaths.Relative(server["incoming/game1/win-x64"], f), File.ReadAllBytes(f));
    }

    next.Write("Game/Config/DefaultGame.ini", "[/Script/Engine]\nNew=1\n");
    var upload = receiver.Start("game1@win-x64", new BuildIndex(4096, BuildIndexer.HashFolder(next.Path, null, 4096)).ToBytes());
    var waiting = model.StartAsync();
    until = DateTime.UtcNow.AddSeconds(30);
    while (model.State != ScreenState.WaitingForBuild && DateTime.UtcNow < until)
    {
        Pump();
    }

    Check(model.State == ScreenState.WaitingForBuild && model.ButtonText == "Play" && model.MainActionCommand.CanExecute(null), $"while a build is uploaded the downloader waits, and Play still works: {model.State}, {model.ButtonText}");
    Check(model.Status.Contains("being uploaded", StringComparison.Ordinal), "it says why it waits: " + model.Status);
    Save(window, output, "waiting-for-upload");
    var moving = elsewhere.ChangeFolderCommand.ExecuteAsync(null);
    until = DateTime.UtcNow.AddSeconds(30);
    while (elsewhere.State != ScreenState.WaitingForBuild && DateTime.UtcNow < until)
    {
        Pump();
    }

    Check(elsewhere.State == ScreenState.WaitingForBuild && elsewhere.ButtonText == "Waiting…" && !moving.IsCompleted, $"a folder changed while a build is uploaded waits for it: {elsewhere.State}, {elsewhere.ButtonText}");
    foreach (var range in upload.Missing())
    {
        using var blocks = new MemoryStream(DeveUpdater.Core.Uploading.BlockCompression.ReadBlocks(next.Path, upload.Index.Find(range.Path)!, 4096, range.First, range.Count));
        receiver.ReceiveAsync(upload, range.File, range.First, blocks).GetAwaiter().GetResult();
    }

    receiver.Finish(upload);
    Await(waiting);
    Check(model.State == ScreenState.UpToDate && File.ReadAllText(Path.Combine(install.Path, "Unreal Game 1", "Game", "Config", "DefaultGame.ini")).Contains("New=1", StringComparison.Ordinal), "after the upload it updated by itself");
    Await(moving);
    Check(elsewhere.State == ScreenState.UpToDate && File.Exists(Path.Combine(install.Path, "second", "Game", "Config", "DefaultGame.ini")), "and the window whose folder changed downloaded it into the new folder: " + elsewhere.State);
    pak = File.ReadAllBytes(Path.Combine(install.Path, "Unreal Game 1", "Game", "Content", "Paks", "pakchunk0-Windows.pak"));
}

// 4. Damaged files: "Check all files" repairs them.
var installedPak = Path.Combine(install.Path, "Unreal Game 1", "Game", "Content", "Paks", "pakchunk0-Windows.pak");
var time = File.GetLastWriteTimeUtc(installedPak);
using (var file = File.OpenWrite(installedPak))
{
    file.Write(new byte[10]);
}

File.SetLastWriteTimeUtc(installedPak, time);
Await(model.CheckAllFilesCommand.ExecuteAsync(null));
Check(model.State == ScreenState.UpToDate && File.ReadAllBytes(installedPak).AsSpan().SequenceEqual(pak), "check all files repaired the damage");

// 5. Cancel half-way: what was downloaded is kept.
server.Write("incoming/game1/win-x64/Game/Content/Paks/pakchunk0-Windows.pak", TestFolder.Random(4_000_000, 3));
Publish("game1");
gate.Reset();
fileRequests = 0;
fake.Intercept = r =>
{
    if (r.RequestUri!.AbsolutePath.Contains("/files/", StringComparison.Ordinal) && Interlocked.Increment(ref fileRequests) > 2)
    {
        gate.Wait(TimeSpan.FromMinutes(3)); // far longer than any wait below: released by the check
    }

    return null;
};
Await(model.CheckAsync());
var updating = model.MainActionCommand.ExecuteAsync(null);
until = DateTime.UtcNow.AddSeconds(90);
while (model.Progress <= 0 && DateTime.UtcNow < until)
{
    Pump();
}

var cancelling = model.MainActionCommand.ExecuteAsync(null);
gate.Set();
Await(cancelling);
Await(updating);
Check(model.State == ScreenState.Failed && model.Status.Contains("kept", StringComparison.Ordinal) && model.ButtonText == "Try again", "Cancel stops the update and says nothing is lost");
Save(window, output, "cancelled");
fake.Intercept = null;
Await(model.StartAsync());
Check(model.State == ScreenState.UpToDate, "trying again finishes the update");
pak = File.ReadAllBytes(server["incoming/game1/win-x64/Game/Content/Paks/pakchunk0-Windows.pak"]);

// 6. The server is unreachable, but the game is installed: it can still be played.
fake.Intercept = _ => throw new HttpRequestException("No such host is known.");
Await(model.CheckAsync());
Check(model.State == ScreenState.UpToDate && model.Error!.Contains("Could not reach the server", StringComparison.Ordinal), "offline with an installed game: Play, and why it could not check");
Save(window, output, "offline");

// 6b. A server that answers with an error is not "offline": that is said as it is, without offering Play.
fake.Intercept = _ => new HttpResponseMessage(HttpStatusCode.InternalServerError);
Await(model.CheckAsync());
Check(model.State == ScreenState.Failed && model.ButtonText == "Try again" && model.Error!.Contains("500", StringComparison.Ordinal), $"a server error is shown as it is: {model.State}, {model.Error}");
fake.Intercept = null;

// 7. The server has no build yet.
var emptyModel = new MainViewModel(context with { App = "empty-game", DisplayName = "Empty Game", InstallDirectoryOverride = Path.Combine(install.Path, "empty") }) { View = window, Handler = fake };
window.Content = emptyModel;
Await(emptyModel.CheckAsync());
Check(emptyModel.State == ScreenState.NoBuild && emptyModel.ButtonText == "Try again", "no build yet: try again later");
Save(window, output, "no-build");

// 7b. An x64 downloader on an ARM PC, and the server has an ARM one for the game: it asks once whether to switch, and
// a pending update waits for the answer.
var arm = new SelfUpdate.NativeDownloader("win-arm64", new DeveUpdater.Core.DownloaderInfo { Version = ClientContext.Version, Size = 1, Sha256 = "00", Signature = "" });
var armContext = context with { SettingsPath = Path.Combine(install.Path, "arm-settings.json") };
server.Write("incoming/game1/win-x64/Game/Config/DefaultGame.ini", "[/Script/Engine]\nArm=1\n");
Publish("game1");
var asking = new MainViewModel(armContext) { View = window, Handler = fake, FindNative = (_, _) => Task.FromResult<SelfUpdate.NativeDownloader?>(arm) };
window.Content = asking;
Await(asking.StartAsync());
Check(asking.HasNativeQuestion && asking.NativeQuestion!.Contains("Windows ARM64 version", StringComparison.Ordinal), "an ARM PC is asked whether to switch: " + asking.NativeQuestion);
Check(asking.State == ScreenState.UpdateAvailable, "the update waits for the answer: " + asking.State);
Save(window, output, "arm-question");
Await(asking.KeepDownloaderCommand.ExecuteAsync(null));
Check(!asking.HasNativeQuestion && asking.State == ScreenState.UpToDate, "Keep this one: the question goes, and the update runs");
var notAgain = new MainViewModel(armContext) { View = window, Handler = fake, FindNative = (_, _) => Task.FromResult<SelfUpdate.NativeDownloader?>(arm) };
Await(notAgain.StartAsync());
Check(!notAgain.HasNativeQuestion, "after Keep this one it does not ask again");
Check(ClientSettings.Load(armContext.SettingsPath).KeepDownloader == System.Runtime.InteropServices.RuntimeInformation.RuntimeIdentifier, "the choice is kept in the downloader's settings");
var closed = new ClosingView();
int switches = 0;
var switching = new MainViewModel(context with { SettingsPath = Path.Combine(install.Path, "arm2-settings.json") })
{
    View = closed,
    Handler = fake,
    FindNative = (_, _) => Task.FromResult<SelfUpdate.NativeDownloader?>(arm),
    SwitchTo = (_, native, _, _) => Task.FromResult(++switches == 1 && native.Rid == "win-arm64"),
};
Await(switching.StartAsync());
Await(switching.SwitchDownloaderCommand.ExecuteAsync(null));
Check(switches == 1 && closed.Closed, "Switch to it: gets the ARM downloader and closes, so that one takes over");

// Switching takes a while: meanwhile the window is busy (the big button stops it), and when it does not work out this
// one carries on where it was.
var slow = new TaskCompletionSource<bool>();
Func<CancellationToken, Task<bool>> answer = token => slow.Task.WaitAsync(token);
var busy = new MainViewModel(context with { SettingsPath = Path.Combine(install.Path, "arm3-settings.json") })
{
    View = window,
    Handler = fake,
    FindNative = (_, _) => Task.FromResult<SelfUpdate.NativeDownloader?>(arm),
    SwitchTo = (_, _, progress, token) =>
    {
        progress.Report(new UpdateProgress(UpdateStage.Downloading, 12_000_000, 30_000_000, "Updating the downloader"));
        return answer(token);
    },
};
window.Content = busy;
Await(busy.StartAsync());
var before = (busy.State, busy.Status);
var switchingNow = busy.SwitchDownloaderCommand.ExecuteAsync(null);
until = DateTime.UtcNow.AddSeconds(10);
while (busy.Detail == null && DateTime.UtcNow < until)
{
    Pump();
}

Check(busy.State == ScreenState.Working && busy.ButtonText == "Cancel" && busy.MainActionCommand.CanExecute(null) && !busy.ChangeFolderCommand.CanExecute(null)
    && !busy.KeepDownloaderCommand.CanExecute(null) && !busy.SwitchDownloaderCommand.CanExecute(null), $"while switching the window is busy, and only Cancel can be clicked: {busy.State}, {busy.ButtonText}");
Check(busy.Status.Contains("Getting the Windows ARM64 version", StringComparison.Ordinal) && busy.Detail!.Contains(" of ", StringComparison.Ordinal), $"it says what it downloads, and how far: {busy.Status} {busy.Detail}");
Save(window, output, "switching");
Await(busy.MainActionCommand.ExecuteAsync(null));
Await(switchingNow);
Check((busy.State, busy.Status) == before && busy.HasNativeQuestion && busy.Error == null, $"Cancel stops switching: back where it was, and the question stays ({busy.State}, {busy.Status})");
answer = _ => Task.FromException<bool>(new InvalidOperationException("The new file is damaged."));
Await(busy.SwitchDownloaderCommand.ExecuteAsync(null));
Check((busy.State, busy.Status) == before && !busy.HasNativeQuestion && busy.Error!.Contains("The new file is damaged.", StringComparison.Ordinal), $"when switching fails this one carries on, saying why ({busy.State}, {busy.Status}): {busy.Error}");

// A downloader started again because its new version could not take its place: it does not try again in this run
// (no endless download and restart), and says why.
var failedSelf = new MainViewModel(context with { SelfUpdateFailed = "Access to the path 'Game Downloader.exe.old' is denied.", SettingsPath = Path.Combine(install.Path, "arm4-settings.json") })
{
    View = window,
    Handler = fake,
    FindNative = (_, _) => Task.FromResult<SelfUpdate.NativeDownloader?>(arm),
};
window.Content = failedSelf;
Await(failedSelf.StartAsync());
Check(failedSelf.State == ScreenState.UpToDate && failedSelf.Notice!.Contains("is denied", StringComparison.Ordinal) && !failedSelf.HasNativeQuestion, "after its update failed, the downloader says why and does not update or switch in this run: " + failedSelf.Notice);
Save(window, output, "self-update-failed");

// 7c. A Linux PC, and the game only has a Windows build: the downloader says so and offers it (with Proton or Wine);
// the answer is kept, and once there is a Linux build it switches to that one by itself.
server.Write("incoming/wingame/win-x64/WinGame.exe", TestFolder.Random(200_000, 7));
server.Write("incoming/wingame/win-x64/WinGame_Data/data.bin", TestFolder.Random(500_000, 8));
Publish("wingame");
fake.HonorPlatform = true;
var linuxContext = context with { App = "wingame", DisplayName = "Win Game", InstallDirectoryOverride = Path.Combine(install.Path, "wingame"), SettingsPath = Path.Combine(install.Path, "linux-settings.json") };
var linux = new MainViewModel(linuxContext) { View = window, Handler = fake, ThisPc = "linux-x64" };
window.Content = linux;
Await(linux.StartAsync());
Check(linux.State == ScreenState.OtherBuildOffered && linux.ButtonText == "Install the Windows build", $"no Linux build: the Windows one is offered ({linux.State}, {linux.ButtonText})");
Check(linux.Status.Contains("There is no Linux x64 build of Win Game yet", StringComparison.Ordinal) && linux.Status.Contains("Proton or Wine", StringComparison.Ordinal), "it says why, and how it runs: " + linux.Status);
Check(!File.Exists(Path.Combine(install.Path, "wingame", "WinGame.exe")), "nothing is installed before the player says so");
Save(window, output, "other-build");
Await(linux.MainActionCommand.ExecuteAsync(null));
Check(linux.State == ScreenState.UpToDate && File.Exists(Path.Combine(install.Path, "wingame", "WinGame.exe")), "Install the Windows build: installed");
Check(linux.BuildText!.StartsWith("Windows x64 build (start it with Proton or Wine)", StringComparison.Ordinal), "the window says which build it is: " + linux.BuildText);
Check(ClientSettings.Load(linuxContext.SettingsPath).OtherBuild == "win-x64", "the answer is kept");
Save(window, output, "other-build-installed");
var again = new MainViewModel(linuxContext) { View = window, Handler = fake, ThisPc = "linux-x64" };
Await(again.StartAsync());
Check(again.State == ScreenState.UpToDate, "next time it is not asked again: " + again.State);
server.Write("incoming/wingame/linux-x64/WinGame.x86_64", TestFolder.Random(200_000, 9));
server.Write("incoming/wingame/linux-x64/WinGame_Data/data.bin", File.ReadAllBytes(server["incoming/wingame/win-x64/WinGame_Data/data.bin"]));
Publish("wingame@linux-x64");
var native = new MainViewModel(linuxContext) { View = window, Handler = fake, ThisPc = "linux-x64" };
long servedBefore = fake.BytesServed;
Await(native.StartAsync());
Check(native.State == ScreenState.UpToDate && File.Exists(Path.Combine(install.Path, "wingame", "WinGame.x86_64")) && !File.Exists(Path.Combine(install.Path, "wingame", "WinGame.exe")), "once there is a Linux build it switches to that one: " + native.State);
Check(fake.BytesServed - servedBefore < 300_000, $"the data both builds share is not downloaded again ({fake.BytesServed - servedBefore} bytes)");
fake.HonorPlatform = false;

// 7d. An error nobody expected is shown instead of closing the downloader: here the AggregateException a parallel loop
// gives when a disk cannot be read.
var broken = new MainViewModel(context, _ => throw new AggregateException(new IOException("The disk could not be read."))) { View = window, Handler = fake };
window.Content = broken;
Await(broken.StartAsync());
Check(broken.State == ScreenState.Failed && broken.Error == "The disk could not be read.", "an unexpected error is shown, with the real reason: " + broken.Error);
Save(window, output, "unexpected-error");
Await(broken.MainActionCommand.ExecuteAsync(null));
Check(broken.State == ScreenState.Failed, "Try again with the same error: still shown, still running");
int engines = 0;
var flaky = new MainViewModel(context, o => ++engines > 1 ? throw new AggregateException(new InvalidOperationException("Something unexpected.")) : new UpdateEngine(o)) { View = window, Handler = fake };
Await(flaky.CheckAsync());
Check(flaky.State == ScreenState.UpToDate, "(the game is installed and current)");
Await(flaky.MainActionCommand.ExecuteAsync(null));
Check(flaky.Error == "The game could not be started: Something unexpected.", "an unexpected error on Play is shown: " + flaky.Error);
Await(flaky.CheckAllFilesCommand.ExecuteAsync(null));
Check(flaky.State == ScreenState.UpToDate && engines == 2, $"the update after a check uses the check's engine (its connection is open, its file list may be there already): {flaky.State}, {engines} engines");
Await(flaky.CheckAllFilesCommand.ExecuteAsync(null));
Check(flaky.State == ScreenState.Failed && flaky.Error == "Something unexpected.", "an unexpected error while updating is shown: " + flaky.Error);

// 7e. The downloader updating itself: which versions it takes, the download giving up when nothing arrives, and the
// new version taking the old one's place.
var offered = new DeveUpdater.Core.DownloaderInfo { Version = "2.0.0", Size = 1, Sha256 = "aa", Signature = "" };
Check(SelfUpdate.Wanted(offered, "1.0.0", () => "aa") && !SelfUpdate.Wanted(offered with { Version = "0.9.0" }, "1.0.0", () => "bb"), "a newer downloader is taken, an older one not");
Check(SelfUpdate.Wanted(offered with { Version = "1.0.0" }, "1.0.0", () => "bb"), "the same version with another file (a new icon or name) is taken");
Check(!SelfUpdate.Wanted(offered with { Version = "1.0.0" }, "1.0.0", () => "AA") && !SelfUpdate.Wanted(offered with { Version = "1.0.0" }, "1.0.0", () => null), "the same version and file (as after updating) is not, so it cannot loop; nor when the file cannot be read");
using (var self = new TestFolder())
using (var client = new ServerClient(FakeServer.Address, "game1", "1.0.0", fake))
{
    string downloaded = Path.Combine(self.Path, "downloaded");
    var reports = new Reports();
    fake.Intercept = r => r.RequestUri!.AbsolutePath.StartsWith("/download/", StringComparison.Ordinal) ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(new StallingStream(1000)) } : null;
    var clock = Stopwatch.StartNew();
    var download = SelfUpdate.DownloadAsync(client, "win-x64", downloaded, 5000, reports, TimeSpan.FromMilliseconds(300), CancellationToken.None);
    Await(download);
    Check(!download.Result && clock.Elapsed < TimeSpan.FromSeconds(20) && reports.Done == 1000, $"a new downloader that stops arriving is given up on, so this one carries on (after {clock.Elapsed.TotalSeconds:0.0} s, {reports.Done} bytes shown)");
    fake.Intercept = r => r.RequestUri!.AbsolutePath.StartsWith("/download/", StringComparison.Ordinal) ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(new byte[5000]) } : null;
    download = SelfUpdate.DownloadAsync(client, "win-x64", downloaded, 5000, reports, TimeSpan.FromMilliseconds(300), CancellationToken.None);
    Await(download);
    Check(download.Result && new FileInfo(downloaded).Length == 5000 && reports.Done == 5000, "a new downloader that arrives is downloaded, showing its progress");
    fake.Intercept = null;

    string program = Path.Combine(self.Path, "Game Downloader.exe"), fresh = Path.Combine(self.Path, ".Game Downloader.exe.new");
    File.WriteAllText(program, "old");
    File.WriteAllText(fresh, "new");
    File.WriteAllText(program + ".old", "older");
    File.SetAttributes(program + ".old", FileAttributes.ReadOnly); // on Windows this used to make every update fail
    Check(SelfUpdate.Replace(fresh, program) == null && File.ReadAllText(program) == "new" && File.ReadAllText(program + ".old") == "old" && !File.Exists(SelfUpdate.Incoming(program)),
        "the new version takes the program's place, also when an earlier update left a read-only .old behind");
    File.Delete(fresh);
    Check(SelfUpdate.Replace(fresh, program) is { } why && File.ReadAllText(program) == "new" && !File.Exists(SelfUpdate.Incoming(program)), "when it cannot, the program stays as it was and the reason is known");
}

// 8. A downloader that does not know its server.
window.Content = new ProblemViewModel(ClientContext.Create([], out var problem) == null ? problem! : "?");
Save(window, output, "unknown-server");
Check(problem!.Contains("--server", StringComparison.Ordinal), "a development build without arguments says how to start it");
var dev = ClientContext.Create(["--server", "http://localhost:8080", "--app", "game1", "--dir", "/tmp/x"], out _)!;
Check(dev.App == "game1" && !dev.Branded && dev.InstallDirectory == "/tmp/x", "a development build takes the server and app from the command line");
Check(context.DefaultInstallDirectory.EndsWith("Unreal Game 1", StringComparison.Ordinal), "a development build installs into a folder named after the game: " + context.DefaultInstallDirectory);

// A released downloader installs into its own folder, but not loose into Downloads or onto the Desktop.
string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
var inFolder = context with { InstallDirectoryOverride = null, ProgramDirectory = Path.Combine(install.Path, "games", "lowbeam") };
Check(inFolder.DefaultInstallDirectory == Path.Combine(install.Path, "games", "lowbeam"), "the downloader's own folder is the default: " + inFolder.DefaultInstallDirectory);
var inDownloads = context with { InstallDirectoryOverride = null, ProgramDirectory = Path.Combine(home, "Downloads") };
Check(inDownloads.DefaultInstallDirectory == Path.Combine(home, "Downloads", "Unreal Game 1"), "run from Downloads: a subfolder named after the game: " + inDownloads.DefaultInstallDirectory);
var installedHere = context with { InstallDirectoryOverride = null, ProgramDirectory = Path.Combine(install.Path, "Unreal Game 1") };
Check(installedHere.InstallDirectory == Path.Combine(install.Path, "Unreal Game 1"), "a downloader next to an installed game uses that folder");
Check(inFolder.InstallDirectory == Path.Combine(install.Path, "Unreal Game 1"), "elsewhere, the folder the game was installed to is remembered (no second install): " + inFolder.InstallDirectory);

Console.WriteLine("All downloader checks passed.");

// Dampf (every game in one app), and its sound effects.
DeveUpdater.Client.Tests.SoundChecks.Run();
DeveUpdater.Client.Tests.DampfChecks.Run(output);
return 0;

static void Pump()
{
    Dispatcher.UIThread.RunJobs();
    AvaloniaHeadlessPlatform.ForceRenderTimerTick();
    Thread.Sleep(5);
}

static void Await(Task task)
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

static void Check(bool condition, string what)
{
    if (!condition)
    {
        throw new Exception("Check failed: " + what);
    }

    Console.WriteLine("  ok: " + what);
}

static void Settle()
{
    for (var i = 0; i < 40; i++)
    {
        Pump();
    }
}

static void Save(Window window, string output, string name)
{
    Settle();
    using var frame = window.CaptureRenderedFrame() ?? throw new Exception("No rendered frame for " + name);
    frame.Save(Path.Combine(output, name + ".png"), PngBitmapEncoderOptions.Default);
    Console.WriteLine("  " + name + ".png");
}

/// <summary>A window stand-in that notes that the downloader closed itself, and picks <see cref="Folder"/> when asked.</summary>
sealed class ClosingView : IViewServices
{
    public bool Closed { get; private set; }

    public string? Folder { get; init; }

    public Task<string?> PickFolderAsync(string title, string start) => Task.FromResult(Folder);

    public void Close() => Closed = true;
}

/// <summary>Keeps the last progress report (right away, unlike <see cref="Progress{T}"/>).</summary>
sealed class Reports : IProgress<UpdateProgress>
{
    private long _done;

    public long Done => Interlocked.Read(ref _done);

    public void Report(UpdateProgress value) => Interlocked.Exchange(ref _done, value.Done);
}

/// <summary>A response that sends a few bytes and then nothing more, like a dropped connection.</summary>
sealed class StallingStream(int first) : Stream
{
    private bool _sent;

    public override bool CanRead => true;

    public override bool CanSeek => false;

    public override bool CanWrite => false;

    public override long Length => throw new NotSupportedException();

    public override long Position
    {
        get => throw new NotSupportedException();
        set => throw new NotSupportedException();
    }

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        if (!_sent)
        {
            _sent = true;
            return Math.Min(first, buffer.Length);
        }

        await Task.Delay(Timeout.Infinite, cancellationToken);
        return 0;
    }

    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) => ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

    public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    public override void Flush()
    {
    }

    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

    public override void SetLength(long value) => throw new NotSupportedException();

    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
}
