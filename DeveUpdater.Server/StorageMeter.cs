using System.Collections.Concurrent;
using DeveUpdater.Core.Publishing;

namespace DeveUpdater.Server;

/// <summary>
/// How much disk space each game's builds take, for the dashboard: measured on disk (data that several builds share
/// through hard links counts once; see <see cref="SharedFiles"/>). A published build never changes, so a measurement
/// is kept until one of the game's builds is replaced.
/// </summary>
public sealed class StorageMeter
{
    private readonly ConcurrentDictionary<string, (string Key, GameStorage Storage)> _measured = new(StringComparer.Ordinal);

    /// <summary>The disk space of <paramref name="game"/>'s published builds; null when it has none.</summary>
    public GameStorage? For(GameView game)
    {
        var builds = game.Published.Select(s => s.Store.Current).OfType<PublishedBuild>().ToList();
        if (builds.Count == 0)
        {
            return null;
        }

        string key = string.Join('|', builds.Select(b => b.BuildDirectory + "#" + b.Fingerprint));
        if (_measured.TryGetValue(game.Name, out var known) && known.Key == key)
        {
            return known.Storage;
        }

        var use = SharedFiles.Measure(builds);
        var storage = new GameStorage(use, builds.Select((b, i) => (b.BuildDirectory, use.SharedPerBuild[i])).ToDictionary(x => x.BuildDirectory, x => x.Item2, StringComparer.Ordinal));
        _measured[game.Name] = (key, storage);
        return storage;
    }
}

/// <summary>A game's disk space, and per build (by <see cref="PublishedBuild.BuildDirectory"/>) the bytes it shares with the others.</summary>
public sealed record GameStorage(StorageUse Use, IReadOnlyDictionary<string, long> SharedByBuild)
{
    public long SharedBytesOf(PublishedBuild? build) => build != null ? SharedByBuild.GetValueOrDefault(build.BuildDirectory) : 0;
}
