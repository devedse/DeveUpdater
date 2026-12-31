using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;

namespace DeveUpdater.Core.Client;

/// <summary>An update could not be checked or installed. The message says why, in words for the player.</summary>
public class UpdateException : Exception
{
    public UpdateException(string message)
        : base(message)
    {
    }

    public UpdateException(string message, Exception inner)
        : base(message, inner)
    {
    }
}

/// <summary>Dampf's password (or its ticket) was not accepted: sign in again.</summary>
public sealed class WrongPasswordException(string message) : UpdateException(message);

/// <summary>The server has published a newer build while this one was being downloaded; start over (nothing downloaded is lost).</summary>
public sealed class BuildChangedException() : UpdateException("A newer build was published on the server while this one was downloading.");

/// <summary>
/// The server's API as the downloader uses it. All URLs are relative to the server address, so the server can also
/// sit below a path behind a reverse proxy (https://example.com/updates/).
/// </summary>
/// <remarks>
/// <code>
/// GET  api/apps/{app}?platform={system}               → AppInfo (JSON) of the build for that system
/// GET  api/apps/{app}/builds/{fingerprint}/index      → the build index;   …/index.sig → its signature
/// GET  api/apps/{app}/builds/{fingerprint}/files/{path}   with "Range: bytes=a-b"
/// POST api/apps/{app}/sessions/{id}                   ← SessionReport (JSON)
/// GET  api/apps/{app}/downloader/{rid}/info           → DownloaderInfo;   download/{app}/{rid} → the downloader
/// POST api/dampf/sign-in, GET api/dampf/games         Dampf (see <see cref="Dampf"/>)
/// </code>
/// <para>A request for a build that is no longer the current one gets 410 Gone (<see cref="BuildChangedException"/>).</para>
/// </remarks>
public sealed class ServerClient : IDisposable
{
    private readonly HttpClient _http;
    private readonly string _app;
    private readonly string? _platform;

    /// <param name="platform">The system to get the app's build for (see <see cref="Platforms"/>); null: the server's choice.</param>
    /// <param name="ticket">Dampf's ticket (see <see cref="Dampf.TicketFor"/>), sent with every request: the server shows
    /// nothing about a game without it.</param>
    public ServerClient(Uri server, string app, string clientVersion, HttpMessageHandler? handler = null, string? platform = null, string? ticket = null)
    {
        BaseAddress = server.AbsoluteUri.EndsWith('/') ? server : new Uri(server.AbsoluteUri + "/");
        _app = app;
        _platform = platform;
        _http = handler == null ? new HttpClient(new SocketsHttpHandler { MaxConnectionsPerServer = 16, AutomaticDecompression = DecompressionMethods.None }) : new HttpClient(handler, disposeHandler: false);
        _http.Timeout = Timeout.InfiniteTimeSpan; // per request below; downloads have a stall timeout instead
        _http.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("DeveUpdater", clientVersion));
        if (ticket != null)
        {
            _http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", ticket);
        }
    }

    public Uri BaseAddress { get; }

    /// <summary>How long a request may take before the server counts as not answering.</summary>
    public TimeSpan RequestTimeout { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>How long a download may go without receiving a byte.</summary>
    public TimeSpan StallTimeout { get; init; } = TimeSpan.FromSeconds(60);

    private string AppPath => $"api/apps/{Uri.EscapeDataString(_app)}";

    public async Task<AppInfo> GetAppAsync(CancellationToken token)
    {
        string path = _platform == null ? AppPath : $"{AppPath}?platform={Uri.EscapeDataString(_platform)}";
        using var response = await SendAsync(HttpMethod.Get, path, null, token).ConfigureAwait(false);
        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            throw new UpdateException($"The server does not know the app \"{_app}\".");
        }

        await EnsureSuccessAsync(response, "asking for the app").ConfigureAwait(false);
        try
        {
            return await response.Content.ReadFromJsonAsync(DeveUpdaterJson.Default.AppInfo, token).ConfigureAwait(false)
                ?? throw new UpdateException("The server's answer about the app was empty.");
        }
        catch (JsonException e)
        {
            throw new UpdateException("The server's answer about the app could not be read.", e);
        }
    }

    public async Task<(byte[] Index, byte[] Signature)> GetIndexAsync(string fingerprint, CancellationToken token)
    {
        string path = $"{AppPath}/builds/{fingerprint}/index";
        var index = GetBytesAsync(path, token);
        var signature = GetBytesAsync(path + ".sig", token); // both at once
        try
        {
            return (await index.ConfigureAwait(false), await signature.ConfigureAwait(false));
        }
        finally
        {
            _ = signature.ContinueWith(t => t.Exception, CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default); // not waited for when the index failed
        }
    }

    /// <summary>
    /// Downloads a file of the build's file list. The file list is about 24 bytes per block (some 20 MB for a 50 GB
    /// game), so only the answer has to come within <see cref="RequestTimeout"/>; the body may take as long as it
    /// needs, as long as it keeps coming (<see cref="StallTimeout"/>).
    /// </summary>
    private async Task<byte[]> GetBytesAsync(string path, CancellationToken token)
    {
        using var response = await SendAsync(HttpMethod.Get, path, null, token, HttpCompletionOption.ResponseHeadersRead).ConfigureAwait(false);
        await EnsureSuccessAsync(response, "downloading the file list").ConfigureAwait(false);
        using var stall = CancellationTokenSource.CreateLinkedTokenSource(token);
        try
        {
            var stream = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
            await using var streamScope = stream.ConfigureAwait(false);
            using var body = new MemoryStream(response.Content.Headers.ContentLength is long length and > 0 ? (int)Math.Min(length, 64 << 20) : 0);
            var buffer = new byte[81920];
            while (true)
            {
                stall.CancelAfter(StallTimeout);
                int n = await stream.ReadAsync(buffer, stall.Token).ConfigureAwait(false);
                if (n == 0)
                {
                    return body.ToArray();
                }

                body.Write(buffer, 0, n);
            }
        }
        catch (OperationCanceledException e) when (!token.IsCancellationRequested)
        {
            throw new UpdateException($"Downloading the file list stopped: nothing arrived for {Format.Duration(StallTimeout)}.", e);
        }
        catch (Exception e) when (e is HttpRequestException or IOException)
        {
            throw new UpdateException($"Downloading the file list failed: {e.Message}", e);
        }
    }

    /// <summary>
    /// Starts downloading bytes <paramref name="from"/> to <paramref name="to"/> (inclusive) of a file of the build.
    /// With <paramref name="compressed"/>, the server may send them Brotli-compressed (it does for files that shrink
    /// noticeably); <see cref="IsCompressed"/> tells.
    /// </summary>
    /// <returns>The response with the requested bytes (206, or 200 when compressed).</returns>
    public async Task<HttpResponseMessage> GetRangeAsync(string fingerprint, string path, long from, long to, CancellationToken token, bool compressed = false)
    {
        string url = $"{AppPath}/builds/{fingerprint}/files/{string.Join('/', path.Split('/').Select(Uri.EscapeDataString))}" + (compressed ? "?compress=br" : string.Empty);
        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(BaseAddress, url));
        request.Headers.Range = new RangeHeaderValue(from, to);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(RequestTimeout);
        HttpResponseMessage response;
        try
        {
            response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token).ConfigureAwait(false);
        }
        catch (Exception e) when (IsNetworkProblem(e, token))
        {
            throw new UpdateException($"Could not download {path} from the server: {Reason(e)}", e);
        }

        try
        {
            await EnsureSuccessAsync(response, $"downloading {path}").ConfigureAwait(false);
            if (IsCompressed(response))
            {
                if (!response.Headers.TryGetValues("X-DeveUpdater-Range", out var ranges) || !ranges.First().StartsWith($"bytes {from}-{to}/", StringComparison.Ordinal))
                {
                    throw new UpdateException($"The server sent another part of {path} than was asked for.");
                }

                return response;
            }

            if (response.StatusCode != HttpStatusCode.PartialContent && !(from == 0 && response.Content.Headers.ContentLength == to + 1))
            {
                throw new UpdateException($"The server sent all of {path} instead of the requested part (it does not support HTTP Range requests).");
            }

            return response;
        }
        catch
        {
            response.Dispose();
            throw;
        }
    }

    /// <summary>Whether the server sent a range Brotli-compressed (see <see cref="GetRangeAsync"/>).</summary>
    public static bool IsCompressed(HttpResponseMessage response)
        => response.Headers.TryGetValues("X-DeveUpdater-Compressed", out var values) && values.Contains(Uploading.BlockCompression.Brotli);

    /// <summary>Sends a session report; problems are ignored (reports are only for the dashboard).</summary>
    public async Task ReportAsync(string sessionId, SessionReport report, CancellationToken token)
    {
        try
        {
            using var content = JsonContent.Create(report, DeveUpdaterJson.Default.SessionReport);
            using var response = await SendAsync(HttpMethod.Post, $"{AppPath}/sessions/{Uri.EscapeDataString(sessionId)}", content, token).ConfigureAwait(false);
        }
        catch (Exception e) when (e is UpdateException or OperationCanceledException)
        {
        }
    }

    /// <summary>Signs Dampf in with the server's Dampf password; returns the ticket to keep (see <see cref="Dampf"/>).</summary>
    /// <exception cref="WrongPasswordException">The password is not the server's.</exception>
    /// <exception cref="UpdateException">The server could not be reached, or has no Dampf password set.</exception>
    /// <param name="hiddenGames">The password for hidden games: its ticket shows the hidden games too.</param>
    public async Task<string> SignInAsync(string password, CancellationToken token, bool hiddenGames = false)
    {
        using var content = JsonContent.Create(new DampfSignIn { Password = password }, DeveUpdaterJson.Default.DampfSignIn);
        using var response = await SendAsync(HttpMethod.Post, hiddenGames ? "api/dampf/hidden-games/sign-in" : "api/dampf/sign-in", content, token).ConfigureAwait(false);
        if (hiddenGames && response.StatusCode == HttpStatusCode.NotFound)
        {
            throw new UpdateException("This server has no hidden games: it is older than Dampf.");
        }

        if (response.StatusCode == HttpStatusCode.Unauthorized)
        {
            throw new WrongPasswordException("That is not the password.");
        }

        await EnsureSuccessAsync(response, "signing in").ConfigureAwait(false);
        try
        {
            var ticket = await response.Content.ReadFromJsonAsync(DeveUpdaterJson.Default.DampfTicket, token).ConfigureAwait(false);
            return ticket?.Ticket is { Length: > 0 } t ? t : throw new UpdateException("The server's answer to signing in was empty.");
        }
        catch (JsonException e)
        {
            throw new UpdateException("The server's answer to signing in could not be read.", e);
        }
    }

    /// <summary>Every game on the server, each with its build for <paramref name="platform"/> (as <see cref="GetAppAsync"/>).</summary>
    /// <exception cref="WrongPasswordException">The ticket is no longer valid (the password changed): sign in again.</exception>
    /// <summary>
    /// Waits for news (GET api/dampf/news): the number of the latest news as soon as it is not <paramref name="since"/>,
    /// or after the server's wait without news (well under a minute); at once when <paramref name="since"/> is null.
    /// Null when the server has no news to give (an older server).
    /// </summary>
    public async Task<long?> WaitForNewsAsync(string ticket, long? since, CancellationToken token)
    {
        string path = since is { } known ? $"api/dampf/news?since={known}" : "api/dampf/news";
        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(BaseAddress, path));
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", ticket);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(100)); // longer than the server waits
        try
        {
            using var response = await _http.SendAsync(request, timeout.Token).ConfigureAwait(false);
            if (response.StatusCode == HttpStatusCode.NotFound)
            {
                return null;
            }

            if (response.StatusCode == HttpStatusCode.Unauthorized)
            {
                throw new WrongPasswordException("The server no longer accepts this sign-in; the password has changed.");
            }

            await EnsureSuccessAsync(response, "asking for news").ConfigureAwait(false);
            return (await response.Content.ReadFromJsonAsync(DeveUpdaterJson.Default.DampfNewsInfo, timeout.Token).ConfigureAwait(false))?.Version;
        }
        catch (Exception e) when (IsNetworkProblem(e, token))
        {
            throw new UpdateException($"Could not reach the server at {BaseAddress}: {Reason(e)}", e);
        }
        catch (JsonException e)
        {
            throw new UpdateException("The server's news could not be read.", e);
        }
    }

    public async Task<IReadOnlyList<AppInfo>> GetGamesAsync(string ticket, string? platform, CancellationToken token)
    {
        string path = platform == null ? "api/dampf/games" : $"api/dampf/games?platform={Uri.EscapeDataString(platform)}";
        using var response = await SendAsync(HttpMethod.Get, path, null, token, bearer: ticket).ConfigureAwait(false);
        if (response.StatusCode == HttpStatusCode.Unauthorized)
        {
            throw new WrongPasswordException("The server no longer accepts this sign-in; the password has changed.");
        }

        await EnsureSuccessAsync(response, "asking for the games").ConfigureAwait(false);
        try
        {
            return await response.Content.ReadFromJsonAsync(DeveUpdaterJson.Default.ListAppInfo, token).ConfigureAwait(false) ?? [];
        }
        catch (JsonException e)
        {
            throw new UpdateException("The server's list of games could not be read.", e);
        }
    }

    /// <summary>The newest downloader for <paramref name="rid"/>, or null when the server has none (yet).</summary>
    public async Task<DownloaderInfo?> GetDownloaderInfoAsync(string rid, CancellationToken token)
    {
        using var response = await SendAsync(HttpMethod.Get, $"{AppPath}/downloader/{rid}/info", null, token).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            return null;
        }

        try
        {
            return await response.Content.ReadFromJsonAsync(DeveUpdaterJson.Default.DownloaderInfo, token).ConfigureAwait(false);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>Downloads the downloader for <paramref name="rid"/> into <paramref name="target"/>.</summary>
    public async Task DownloadDownloaderAsync(string rid, Stream target, CancellationToken token)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(BaseAddress, $"download/{Uri.EscapeDataString(_app)}/{rid}"));
        using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
        await EnsureSuccessAsync(response, "downloading the new downloader").ConfigureAwait(false);
        await response.Content.CopyToAsync(target, token).ConfigureAwait(false);
    }

    /// <param name="completion">
    /// Whether <see cref="RequestTimeout"/> covers the whole answer (the default, for small answers) or only its
    /// headers (the caller reads the body).
    /// </param>
    /// <param name="bearer">A ticket for the Authorization header (Dampf's list of games).</param>
    private async Task<HttpResponseMessage> SendAsync(HttpMethod method, string path, HttpContent? content, CancellationToken token, HttpCompletionOption completion = HttpCompletionOption.ResponseContentRead, string? bearer = null)
    {
        using var request = new HttpRequestMessage(method, new Uri(BaseAddress, path)) { Content = content };
        if (bearer != null)
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearer);
        }

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(RequestTimeout);
        try
        {
            var response = await _http.SendAsync(request, completion, timeout.Token).ConfigureAwait(false);
            return response;
        }
        catch (Exception e) when (IsNetworkProblem(e, token))
        {
            throw new UpdateException($"Could not reach the server at {BaseAddress}: {Reason(e)}", e);
        }
    }

    private static async Task EnsureSuccessAsync(HttpResponseMessage response, string what)
    {
        if (response.StatusCode == HttpStatusCode.Gone)
        {
            throw new BuildChangedException();
        }

        if (!response.IsSuccessStatusCode)
        {
            string detail = string.Empty;
            try
            {
                detail = (await response.Content.ReadAsStringAsync().ConfigureAwait(false)).Trim();
            }
            catch (HttpRequestException)
            {
            }

            throw new UpdateException($"The server answered {(int)response.StatusCode} ({response.ReasonPhrase}) when {what}." + (detail.Length is > 0 and < 300 ? " " + detail : string.Empty));
        }
    }

    internal static bool IsNetworkProblem(Exception e, CancellationToken token) => e is HttpRequestException or IOException || (e is OperationCanceledException && !token.IsCancellationRequested);

    internal static string Reason(Exception e) => e is OperationCanceledException ? "it did not answer in time." : e.Message;

    public void Dispose() => _http.Dispose();
}
