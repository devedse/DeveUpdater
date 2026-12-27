using System.Diagnostics;

namespace DeveUpdater.Core.Client;

/// <summary>
/// Tells the server how an update is going (for the dashboard: who is updating right now, and how much each update
/// downloaded): a report when the step changes, at most one every two seconds while downloading, and one at the end.
/// A report that fails is simply dropped.
/// </summary>
internal sealed class SessionReporter(ServerClient server, UpdatePlan plan, string clientVersion, string? platform = null)
{
    private static readonly TimeSpan Interval = TimeSpan.FromSeconds(2);
    private readonly string _id = Guid.NewGuid().ToString("N");
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private readonly object _gate = new();
    private long _downloaded;
    private string _state = "preparing";
    private TimeSpan _lastSent = TimeSpan.MinValue;
    private Task _sending = Task.CompletedTask;

    public void Set(string state)
    {
        _state = state;
        Send(force: true);
    }

    public void AddDownloaded(long bytes)
    {
        Interlocked.Add(ref _downloaded, bytes);
        Send(force: false);
    }

    /// <summary>Sends the last report and waits for it briefly.</summary>
    public async Task FinishAsync(string state, string? message)
    {
        _state = state;
        Task last;
        lock (_gate)
        {
            last = _sending = _sending.ContinueWith(_ => server.ReportAsync(_id, Report(message), CancellationToken.None), TaskScheduler.Default).Unwrap();
        }

        await Task.WhenAny(last, Task.Delay(TimeSpan.FromSeconds(3))).ConfigureAwait(false);
    }

    private void Send(bool force)
    {
        lock (_gate)
        {
            if ((!force && _clock.Elapsed - _lastSent < Interval) || (!force && !_sending.IsCompleted))
            {
                return;
            }

            _lastSent = _clock.Elapsed;
            var report = Report(null);
            _sending = _sending.ContinueWith(_ => server.ReportAsync(_id, report, CancellationToken.None), TaskScheduler.Default).Unwrap();
        }
    }

    private SessionReport Report(string? message) => new()
    {
        ClientVersion = clientVersion,
        Platform = platform,
        FromFingerprint = plan.FromFingerprint,
        ToFingerprint = plan.Fingerprint,
        State = _state,
        BuildBytes = plan.Index.TotalSize,
        BytesToDownload = plan.DownloadBytes,
        BytesDownloaded = Interlocked.Read(ref _downloaded),
        BlocksTotal = plan.Index.TotalBlocks,
        BlocksLocal = plan.LocalBlocks,
        BlocksToDownload = plan.DownloadBlocks,
        FilesChanged = plan.Files.Count,
        DurationMs = (long)_clock.Elapsed.TotalMilliseconds,
        Message = message,
    };
}
