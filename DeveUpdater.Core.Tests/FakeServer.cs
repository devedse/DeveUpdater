using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using DeveUpdater.Core.Index;
using DeveUpdater.Core.Publishing;

namespace DeveUpdater.Core.Tests;

/// <summary>
/// The server's player API in memory, serving the builds of an <see cref="AppCatalog"/>: app info, index, signature,
/// files with Range requests (410 for a build that is no longer current), and session reports.
/// </summary>
internal sealed class FakeServer(AppCatalog catalog) : HttpMessageHandler
{
    public static readonly Uri Address = new("http://updates.test/");

    private long _served;

    public long BytesServed => Interlocked.Read(ref _served);

    public ConcurrentQueue<SessionReport> Reports { get; } = new();

    /// <summary>Answers a request before the normal handling (to simulate failures), or null to carry on.</summary>
    public Func<HttpRequestMessage, HttpResponseMessage?>? Intercept { get; set; }

    /// <summary>Called for every file request after it is served (to publish a new build in the middle of a download).</summary>
    public Action<int>? AfterFileRequest { get; set; }

    private int _fileRequests;

    /// <summary>
    /// Answer <c>api/apps/{app}?platform=…</c> like the real server: the build for that system, or "empty" with the
    /// systems there are builds for. Off by default: then every request gets the app's Windows x64 build.
    /// </summary>
    public bool HonorPlatform { get; set; }

    /// <summary>Whether this is the window's thread (the client's checks set it): a request started there can hold the window.</summary>
    public Func<bool>? OnWindowThread { get; set; }

    /// <summary>The requests that were started on the window's thread.</summary>
    public ConcurrentQueue<string> AskedByWindow { get; } = new();

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        if (OnWindowThread?.Invoke() == true)
        {
            AskedByWindow.Enqueue(request.RequestUri!.AbsolutePath);
        }

        cancellationToken.ThrowIfCancellationRequested();
        if (Intercept?.Invoke(request) is { } intercepted)
        {
            return intercepted;
        }

        string[] parts = request.RequestUri!.AbsolutePath.Trim('/').Split('/').Select(Uri.UnescapeDataString).ToArray();
        if (parts is not ["api", "apps", var name, ..] || catalog.Find(name.Contains('@') ? name : name + "@win-x64") is not { } app)
        {
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        }

        var current = app.Store.Current;
        if (HonorPlatform && parts is [_, _, _, "builds", var id, ..] && catalog.FindGame(app.Game)?.FindBuild(id) is { } found)
        {
            (app, current) = found;
        }
        else if (HonorPlatform && parts.Length == 3 && catalog.FindGame(app.Game) is { } game)
        {
            string? wanted = System.Web.HttpUtility.ParseQueryString(request.RequestUri.Query)["platform"];
            if (game.Choose(wanted) is { } chosen)
            {
                app = chosen;
                current = chosen.Store.Current;
            }
            else
            {
                return Json(new AppInfo { Name = app.Game, DisplayName = app.DisplayName, Status = "empty", Platform = wanted, Systems = game.Systems, Activity = $"There is no {Platforms.Label(wanted)} build yet." });
            }
        }

        switch (parts[3..])
        {
            case []:
                return Json(new AppInfo
                {
                    Name = app.Name,
                    DisplayName = app.DisplayName,
                    Status = current == null ? "empty" : "ready",
                    Fingerprint = current?.Fingerprint,
                    Platform = app.Platform,
                    TotalSize = current?.Index.TotalSize ?? 0,
                    FileCount = current?.Index.Files.Count ?? 0,
                    Ignore = app.Store.Ignore is { Count: > 0 } ignore ? ignore.Text : null,
                    NewBuildComing = app.Upload is { State: Uploading.UploadState.Receiving or Uploading.UploadState.Finishing },
                    NewBuildProgress = app.Upload is { State: Uploading.UploadState.Receiving } ? 0.4 : null,
                });
            case ["sessions", _] when request.Method == HttpMethod.Post:
                Reports.Enqueue((await request.Content!.ReadFromJsonAsync(DeveUpdaterJson.Default.SessionReport, cancellationToken))!);
                return new HttpResponseMessage(HttpStatusCode.NoContent);
            case ["builds", var fingerprint, ..] when current == null || current.Fingerprint != fingerprint:
                return new HttpResponseMessage(HttpStatusCode.Gone);
            case ["builds", _, "index"]:
                return Bytes(current!.IndexBytes);
            case ["builds", _, "index.sig"]:
                return Bytes(current!.Signature);
            case ["builds", _, "files", ..]:
                string path = string.Join('/', parts[6..]);
                if (current!.Index.Find(path) == null)
                {
                    return new HttpResponseMessage(HttpStatusCode.NotFound);
                }

                byte[] data = await File.ReadAllBytesAsync(BuildPaths.Combine(current.FilesDirectory, path), cancellationToken);
                var range = request.Headers.Range!.Ranges.Single();
                long from = range.From!.Value, to = Math.Min(range.To!.Value, data.Length - 1);
                var part = data.AsSpan((int)from, (int)(to - from + 1)).ToArray();
                Interlocked.Add(ref _served, part.Length);
                var response = new HttpResponseMessage(HttpStatusCode.PartialContent) { Content = new ByteArrayContent(part) };
                int n = Interlocked.Increment(ref _fileRequests);
                AfterFileRequest?.Invoke(n);
                return response;
            default:
                return new HttpResponseMessage(HttpStatusCode.NotFound);
        }
    }

    private static HttpResponseMessage Json(AppInfo info) => new(HttpStatusCode.OK) { Content = JsonContent.Create(info, DeveUpdaterJson.Default.AppInfo) };

    private static HttpResponseMessage Bytes(byte[] data) => new(HttpStatusCode.OK) { Content = new ByteArrayContent(data) };
}
