using System.Threading.Channels;
using DeveUpdater.Core.Publishing;

namespace DeveUpdater.Server;

/// <summary>
/// Looks at incoming/ every few seconds (<see cref="AppCatalog.Tick"/>) and publishes the apps whose copy has finished,
/// one at a time, in the background. Players keep getting the current build while a new one is published.
/// </summary>
public sealed class PublishService(AppCatalog catalog, ServerOptions options, DeveUpdater.Core.Uploading.UploadReceiver uploads, ILogger<PublishService> log) : BackgroundService
{
    private readonly Channel<AppState> _queue = Channel.CreateUnbounded<AppState>();
    private readonly HashSet<string> _queued = [];

    /// <summary>Raised after a new build went live (the downloader cache uses it to drop an outdated icon).</summary>
    public event Action<AppState>? Published;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var worker = Task.Run(() => WorkAsync(stoppingToken), stoppingToken);
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                uploads.ExpireIdle(DateTimeOffset.UtcNow);
                foreach (var app in await Task.Run(() => catalog.Tick(DateTimeOffset.UtcNow), stoppingToken))
                {
                    lock (_queued)
                    {
                        if (_queued.Add(app.Name))
                        {
                            _queue.Writer.TryWrite(app);
                        }
                    }
                }
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                log.LogWarning(e, "Could not look at {Incoming}", catalog.IncomingDirectory);
            }

            try
            {
                await Task.Delay(options.ScanInterval, stoppingToken);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }

        _queue.Writer.TryComplete();
        await worker.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
    }

    private async Task WorkAsync(CancellationToken token)
    {
        await foreach (var app in _queue.Reader.ReadAllAsync(token))
        {
            try
            {
                log.LogInformation("Publishing {App} from {Folder}", app.Name, app.IncomingDirectory);
                var outcome = catalog.Publish(app, token);
                log.LogInformation("Publishing {App}: {Outcome} {Fingerprint}", app.Name, outcome, app.Store.Current?.Fingerprint);
                if (outcome == PublishOutcome.Published)
                {
                    Published?.Invoke(app);
                }
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (Exception e)
            {
                log.LogError(e, "Publishing {App} failed", app.Name); // the worker carries on with the next app
            }
            finally
            {
                lock (_queued)
                {
                    _queued.Remove(app.Name);
                }
            }
        }
    }
}
