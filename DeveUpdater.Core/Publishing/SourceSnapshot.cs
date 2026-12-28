using System.Buffers.Binary;
using System.Text;
using DeveUpdater.Core.Hashing;
using DeveUpdater.Core.Index;

namespace DeveUpdater.Core.Publishing;

/// <summary>One file as the folder listing sees it: path, size and last write time (no content).</summary>
public readonly record struct SourceEntry(string Path, long Size, long ModifiedTicks);

/// <summary>
/// The sizes and times of every file in a folder at one moment. Two snapshots with the same <see cref="Hash"/> mean
/// that nothing was added, removed, grown or rewritten in between; that is how the server tells that a copy into
/// incoming/ has finished ("no changes for a while") and that a build did not change while it was read.
/// </summary>
public sealed class SourceSnapshot
{
    private SourceSnapshot(IReadOnlyList<SourceEntry> entries)
    {
        Entries = entries;
        var hasher = new Blake3Hasher();
        Span<byte> number = stackalloc byte[16];
        foreach (var e in entries)
        {
            hasher.Update(Encoding.UTF8.GetBytes(e.Path));
            BinaryPrimitives.WriteInt64LittleEndian(number, e.Size);
            BinaryPrimitives.WriteInt64LittleEndian(number[8..], e.ModifiedTicks);
            hasher.Update(number);
        }

        Hash = Convert.ToHexStringLower(hasher.Finalize());
    }

    public IReadOnlyList<SourceEntry> Entries { get; }

    /// <summary>A hash of all paths, sizes and times.</summary>
    public string Hash { get; }

    public bool IsEmpty => Entries.Count == 0;

    public long TotalSize => Entries.Sum(e => e.Size);

    /// <summary>Lists <paramref name="root"/> (empty when it does not exist). Files that vanish while listing are skipped.</summary>
    /// <param name="leaveOut">Files that do not count (the app's ignore list): a log the game writes there is no change.</param>
    public static SourceSnapshot Take(string root, Func<string, bool>? leaveOut = null)
    {
        if (!Directory.Exists(root))
        {
            return new SourceSnapshot([]);
        }

        var options = new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = 0, IgnoreInaccessible = true };
        var entries = new List<SourceEntry>();
        foreach (var file in new DirectoryInfo(root).EnumerateFiles("*", options))
        {
            try
            {
                string path = BuildPaths.Relative(root, file.FullName);
                if (BuildPaths.IsStateFolder(path) || leaveOut?.Invoke(path) == true || BuildIndexer.IsDanglingLink(file))
                {
                    continue;
                }

                entries.Add(new SourceEntry(path, file.Length, file.LastWriteTimeUtc.Ticks));
            }
            catch (FileNotFoundException)
            {
                // Deleted between listing and reading its size: the next snapshot will show the folder as changed.
            }
        }

        entries.Sort((a, b) => BuildPaths.Compare(a.Path, b.Path));
        return new SourceSnapshot(entries);
    }
}
