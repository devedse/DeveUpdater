using System.Text;
using DeveUpdater.Core.Publishing;
using DeveUpdater.Core.Uploading;

namespace DeveUpdater.Server;

/// <summary>
/// Tells Dampf the moment something it shows changes: a new build, an upload starting or getting further (in steps of
/// 5%), a new or removed game, a new name, icon or sound, a game hidden or shown again. A number that goes up with every change, and a wait for the next
/// one: Dampf keeps one request open (GET api/dampf/news?since=N), which is answered as soon as there is news, or after
/// <see cref="MaxWait"/> without any (then Dampf asks again).
/// </summary>
public sealed class DampfNews
{
    private readonly Lock _lock = new();
    private TaskCompletionSource _next = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private string? _state;

    // Starts at the time the server started, so that a Dampf that asked the previous server process (which counted
    // from somewhere else) notices news too.
    private long _version = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

    /// <summary>How long a request for news waits when there is none (under a reverse proxy's usual 60 s).</summary>
    public TimeSpan MaxWait { get; set; } = TimeSpan.FromSeconds(45);

    /// <summary>The number of the latest news.</summary>
    public long Version
    {
        get
        {
            lock (_lock)
            {
                return _version;
            }
        }
    }

    /// <summary>The number of the latest news as soon as it is not <paramref name="since"/>, or after <see cref="MaxWait"/>.</summary>
    public async Task<long> WaitAsync(long since, CancellationToken token)
    {
        Task next;
        lock (_lock)
        {
            if (_version != since)
            {
                return _version;
            }

            next = _next.Task;
        }

        try
        {
            await next.WaitAsync(MaxWait, token);
        }
        catch (Exception e) when (e is TimeoutException or OperationCanceledException)
        {
        }

        return Version;
    }

    /// <summary>Looks at what Dampf shows of every game; news when that changed since the last look.</summary>
    public void Look(AppCatalog catalog)
    {
        var text = new StringBuilder();
        foreach (var game in catalog.Games.OrderBy(g => g.Name, StringComparer.Ordinal))
        {
            text.Append(game.Name).Append('|').Append(game.DisplayName).Append('|').Append(Icons.Stamp(game)).Append('|').Append(Icons.SoundStamp(game)).Append('|').Append(game.Hidden);
            foreach (var slot in game.Slots)
            {
                bool coming = slot.Upload is { State: UploadState.Receiving or UploadState.Finishing };
                int part = coming && slot.PublishTotal > 0 ? (int)(20.0 * slot.PublishDone / slot.PublishTotal) : -1;
                text.Append(';').Append(slot.Platform).Append(':').Append(slot.Store.Current?.Fingerprint).Append(':').Append(coming ? part : -2);
            }

            text.Append('\n');
        }

        string state = text.ToString();
        TaskCompletionSource news;
        lock (_lock)
        {
            if (state == _state)
            {
                return;
            }

            bool first = _state == null;
            _state = state;
            if (first)
            {
                return; // how things are when the server starts: not news
            }

            _version++;
            news = _next;
            _next = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        }

        news.TrySetResult();
    }
}

/// <summary>Looks for news for Dampf every second (see <see cref="DampfNews"/>).</summary>
public sealed class DampfNewsWatcher(DampfNews news, AppCatalog catalog, ILogger<DampfNewsWatcher> log) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1));
        try
        {
            do
            {
                try
                {
                    news.Look(catalog);
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidOperationException)
                {
                    log.LogDebug(e, "Looking for news for Dampf failed; trying again in a second");
                }
            }
            while (await timer.WaitForNextTickAsync(stoppingToken));
        }
        catch (OperationCanceledException)
        {
        }
    }
}
