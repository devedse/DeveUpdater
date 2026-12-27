using DeveUpdater.Core.Index;
using DeveUpdater.Core.Uploading;

namespace DeveUpdater.Core.Publishing;

/// <summary>
/// The files of a game's published builds by content. A file that is the same in several builds (most of a game's data
/// is the same for Windows and Windows on ARM) is stored once: the builds hold hard links to the same data. A published
/// build never changes, so sharing its files is safe, and deleting one build leaves the others intact.
/// </summary>
public sealed class SharedFiles
{
    private readonly Dictionary<string, List<(string Path, string Full)>> _byHash = new(StringComparer.Ordinal);

    public SharedFiles(IEnumerable<PublishedBuild> builds)
    {
        foreach (var build in builds)
        {
            foreach (var file in build.Index.Files.Where(f => f.Size > 0))
            {
                if (!_byHash.TryGetValue(file.HashHex, out var list))
                {
                    _byHash[file.HashHex] = list = [];
                }

                list.Add((file.Path, BuildPaths.Combine(build.FilesDirectory, file.Path)));
            }
        }
    }

    /// <summary>One file per content (hash → full path), for <see cref="Client.UpdatePlanner"/>.</summary>
    public IReadOnlyDictionary<string, string> ByHash => _byHash.ToDictionary(x => x.Key, x => x.Value[0].Full, StringComparer.Ordinal);

    /// <summary>The files with the content of <paramref name="file"/> (full paths), those at the same path first.</summary>
    public IEnumerable<string> CopiesOf(IndexedFile file)
        => _byHash.TryGetValue(file.HashHex, out var list) ? list.OrderBy(x => x.Path == file.Path ? 0 : 1).Select(x => x.Full) : [];

    /// <summary>
    /// Puts a link to a file with the same content in place of <paramref name="path"/> (or a copy where links are not
    /// possible, with <paramref name="orCopy"/>). False when none of them is there any more.
    /// </summary>
    public bool TryLink(IndexedFile file, string path, bool orCopy, string? first = null)
    {
        foreach (var from in (first == null ? CopiesOf(file) : CopiesOf(file).Prepend(first)).Distinct(StringComparer.Ordinal))
        {
            if (FileLinks.IdentityOf(from) is { } theirs && theirs.Size != file.Size)
            {
                continue; // not what its build's file list says: leave it alone
            }

            if (FileLinks.TryReplaceWithLink(from, path, orCopy))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Replaces the files of a new build (in <paramref name="filesDirectory"/>, before it goes live) that are the same as
    /// a file of the other builds with links to it, so that the data is stored once. A file that cannot be linked stays
    /// a copy. Returns the bytes of the new build that are now stored together with another build.
    /// </summary>
    public long LinkInto(string filesDirectory, IEnumerable<IndexedFile> files)
    {
        long shared = 0;
        foreach (var file in files.Where(f => f.Size > 0 && _byHash.ContainsKey(f.HashHex)))
        {
            string path = BuildPaths.Combine(filesDirectory, file.Path);
            var mine = FileLinks.IdentityOf(path);
            if (mine is { } m && CopiesOf(file).Any(c => FileLinks.IdentityOf(c) is { } theirs && theirs.SameAs(m)))
            {
                shared += file.Size; // already one of them
            }
            else if (TryLink(file, path, orCopy: false))
            {
                shared += file.Size;
            }
        }

        return shared;
    }

    /// <summary>
    /// How much disk space <paramref name="builds"/> take: data that several builds (or several files) share counts
    /// once. Reads only file information, not the files.
    /// </summary>
    public static StorageUse Measure(IReadOnlyList<PublishedBuild> builds)
    {
        var files = builds.Select(b => b.Index.Files.Where(f => f.Size > 0).Select(f => (f.Size, Id: FileLinks.IdentityOf(BuildPaths.Combine(b.FilesDirectory, f.Path)))).ToList()).ToList();
        var users = new Dictionary<(ulong Device, ulong File), (long Size, int Build, bool Shared)>();
        for (int b = 0; b < files.Count; b++)
        {
            foreach (var (_, id) in files[b].Where(f => f.Id != null))
            {
                var key = (id!.Value.Device, id.Value.File);
                users[key] = users.TryGetValue(key, out var known) ? known with { Shared = known.Shared || known.Build != b } : (id.Value.Size, b, false);
            }
        }

        long total = files.Sum(list => list.Sum(f => f.Size));
        long stored = users.Values.Sum(x => x.Size) + files.Sum(list => list.Where(f => f.Id == null).Sum(f => f.Size));
        bool measured = files.All(list => list.All(f => f.Id != null));
        var sharedPerBuild = files.Select(list => list.Where(f => f.Id is { } id && users[(id.Device, id.File)].Shared).Sum(f => f.Size)).ToList();
        return new StorageUse(total, stored, measured, sharedPerBuild);
    }
}

/// <summary>The disk space of a game's builds (see <see cref="SharedFiles.Measure"/>).</summary>
/// <param name="BuildBytes">The builds' sizes added up: what they would take as separate copies.</param>
/// <param name="StoredBytes">What they take on disk, with shared data counted once.</param>
/// <param name="Measured">False when file identities could not be read (an operating system without them): then nothing counts as shared.</param>
/// <param name="SharedPerBuild">Per build (in the order given): the bytes of its files whose data another build also uses.</param>
public sealed record StorageUse(long BuildBytes, long StoredBytes, bool Measured, IReadOnlyList<long> SharedPerBuild)
{
    public long SavedBytes => BuildBytes - StoredBytes;
}
