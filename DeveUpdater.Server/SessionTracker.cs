using System.Collections.Concurrent;
using System.Text.Json;
using DeveUpdater.Core;

namespace DeveUpdater.Server;

/// <summary>One update session as the dashboard shows it.</summary>
public sealed record SessionEntry
{
    public required string Id { get; init; }

    public required string App { get; init; }

    public DateTimeOffset Started { get; init; }

    public DateTimeOffset LastSeen { get; init; }

    public required SessionReport Report { get; init; }

    /// <summary>Where the downloader's reports came from (the most recent one).</summary>
    public ClientAddresses? Addresses { get; init; }
}

/// <summary>
/// The update sessions the downloaders report: the ones running now ("clients updating right now") and a log of
/// finished ones per app, kept in apps/{app}/sessions.jsonl (one JSON object per line), with the IP addresses the
/// reports came from (see <see cref="ClientAddresses"/>). Also counts the bytes served.
/// </summary>
public sealed class SessionTracker
{
    /// <summary>A session that has not reported for this long is no longer counted as running.</summary>
    public static readonly TimeSpan Stale = TimeSpan.FromSeconds(30);

    private const int Kept = 500;

    /// <summary>Running sessions kept at most (anyone can report; a flood must not fill the memory).</summary>
    private const int MaxLive = 2000;

    /// <summary>sessions.jsonl is started afresh (the old one kept as sessions.1.jsonl) beyond this size.</summary>
    private const long MaxLogBytes = 16 << 20;

    private static readonly string[] States = ["preparing", "checking", "scanning", "downloading", "building", "installing", "done", "failed", "cancelled"];
    private readonly ConcurrentDictionary<(string App, string Id), SessionEntry> _live = new();
    private readonly ConcurrentDictionary<string, List<SessionEntry>> _log = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<(string App, DateOnly Day), long> _served = new();
    private readonly string _appsDirectory;
    private readonly TimeProvider _time;

    public SessionTracker(string appsDirectory, TimeProvider? time = null)
    {
        _appsDirectory = appsDirectory;
        _time = time ?? TimeProvider.System;
    }

    /// <summary>
    /// Records a report. A final one ("done", "failed", "cancelled") moves the session to the app's log. Reports come
    /// from anyone, so they are cleaned first (see <see cref="Clean"/>), and running sessions that stopped reporting
    /// are forgotten after a while.
    /// </summary>
    public void Report(string app, string id, SessionReport report, ClientAddresses? addresses = null)
    {
        var now = _time.GetUtcNow();
        report = Clean(report);
        addresses = addresses == null ? null : new ClientAddresses(Cut(addresses.Direct, 64), Cut(addresses.Player, 64), Cut(addresses.ForwardedFor, 256));
        if (_live.Count >= MaxLive)
        {
            foreach (var old in _live.Where(e => now - e.Value.LastSeen > TimeSpan.FromMinutes(10)).Select(e => e.Key).ToList())
            {
                _live.TryRemove(old, out _);
            }

            if (_live.Count >= MaxLive && !_live.ContainsKey((app, id)))
            {
                return;
            }
        }

        var entry = _live.AddOrUpdate(
            (app, id),
            _ => new SessionEntry { Id = id, App = app, Started = now, LastSeen = now, Report = report, Addresses = addresses },
            (_, old) => old with { LastSeen = now, Report = report, Addresses = addresses ?? old.Addresses });
        if (report.IsFinal)
        {
            _live.TryRemove((app, id), out _);
            var log = Log(app);
            lock (log)
            {
                log.Insert(0, entry);
                if (log.Count > Kept)
                {
                    log.RemoveRange(Kept, log.Count - Kept);
                }

                try
                {
                    Directory.CreateDirectory(Path.Combine(_appsDirectory, app));
                    string path = Path.Combine(_appsDirectory, app, "sessions.jsonl");
                    if (new FileInfo(path) is { Exists: true, Length: > MaxLogBytes })
                    {
                        File.Move(path, Path.Combine(_appsDirectory, app, "sessions.1.jsonl"), overwrite: true);
                    }

                    File.AppendAllText(path, JsonSerializer.Serialize(entry, ServerJson.Default.SessionEntry).ReplaceLineEndings(string.Empty) + "\n");
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                {
                }
            }
        }
    }

    /// <summary>
    /// A report as it may be kept and shown: build ids that are build ids (32 hex digits), a known state, a known
    /// system, and texts of a sensible length. Anything else is dropped or cut.
    /// </summary>
    public static SessionReport Clean(SessionReport report) => report with
    {
        ClientVersion = Cut(report.ClientVersion, 32) ?? string.Empty,
        Platform = Platforms.IsValid(report.Platform) || report.Platform is "osx-arm64" or "osx-x64" ? report.Platform : null,
        FromFingerprint = IsBuildId(report.FromFingerprint) ? report.FromFingerprint : null,
        ToFingerprint = IsBuildId(report.ToFingerprint) ? report.ToFingerprint : string.Empty,
        State = States.Contains(report.State) ? report.State : "unknown",
        Message = Cut(report.Message, 1000),
    };

    private static bool IsBuildId(string? text) => text is { Length: 32 } && text.All(char.IsAsciiHexDigitLower);

    private static string? Cut(string? text, int max) => text == null || text.Length <= max ? text : text[..max];

    /// <summary>The sessions of <paramref name="app"/> that reported recently and are not finished.</summary>
    public IReadOnlyList<SessionEntry> Active(string app)
    {
        var cutoff = _time.GetUtcNow() - Stale;
        return _live.Values.Where(s => s.App == app && s.LastSeen >= cutoff).OrderBy(s => s.Started).ToList();
    }

    /// <summary>The newest finished sessions of <paramref name="app"/>, newest first.</summary>
    public IReadOnlyList<SessionEntry> Recent(string app, int count = 50)
    {
        var log = Log(app);
        lock (log)
        {
            return log.Take(count).ToList();
        }
    }

    public void AddServed(string app, long bytes) => _served.AddOrUpdate((app, Today), bytes, (_, v) => v + bytes);

    public long ServedToday(string app) => _served.GetValueOrDefault((app, Today));

    private DateOnly Today => DateOnly.FromDateTime(_time.GetUtcNow().UtcDateTime);

    /// <summary>The app's log, loaded from sessions.jsonl the first time.</summary>
    private List<SessionEntry> Log(string app) => _log.GetOrAdd(app, a =>
    {
        var list = new List<SessionEntry>();
        string path = Path.Combine(_appsDirectory, a, "sessions.jsonl");
        try
        {
            if (File.Exists(path))
            {
                foreach (var line in File.ReadLines(path).Reverse().Take(Kept))
                {
                    try
                    {
                        if (JsonSerializer.Deserialize(line, ServerJson.Default.SessionEntry) is { } e)
                        {
                            list.Add(e with { Report = Clean(e.Report) }); // also what an older server kept
                        }
                    }
                    catch (JsonException)
                    {
                    }
                }
            }
        }
        catch (IOException)
        {
        }

        return list;
    });
}
