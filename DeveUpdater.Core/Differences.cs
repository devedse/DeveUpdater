using DeveUpdater.Core.Client;

namespace DeveUpdater.Core;

/// <summary>What happens to one file in an update or upload.</summary>
public enum FileChange
{
    /// <summary>Not there before.</summary>
    New,

    /// <summary>There before, with other content.</summary>
    Changed,

    /// <summary>The same as before.</summary>
    Unchanged,

    /// <summary>There before, not in the new build: removed.</summary>
    Deleted,

    /// <summary>In the folder, but left out by the app's ignore list (.dupignore): not part of the build.</summary>
    Ignored,
}

/// <summary>One file of a dry run: what changes, how big it is, how much of it has to be sent and how much is reused.</summary>
/// <param name="Size">The file's size in the new build (for a deleted file: its old size).</param>
/// <param name="TransferBytes">Bytes to send (upload) or download.</param>
/// <param name="ReusedBytes">Bytes that come from what is already there (the server's build, the player's files).</param>
public sealed record FileDifference(string Path, FileChange Change, long Size, long TransferBytes, long ReusedBytes);

/// <summary>Turns an <see cref="UpdatePlan"/> into a per-file report.</summary>
public static class Differences
{
    /// <summary>
    /// Every file of the plan's build (new, changed or unchanged, with the bytes to transfer), plus the deleted ones;
    /// changed and new files first (most to transfer first), then deleted, then unchanged.
    /// </summary>
    /// <param name="existedBefore">Whether a path was there before (changed rather than new).</param>
    public static List<FileDifference> Of(UpdatePlan plan, Func<string, bool> existedBefore, IEnumerable<(string Path, long Size)> deleted)
    {
        int blockSize = plan.Index.BlockSize;
        var planned = plan.Files.ToDictionary(f => f.File.Path, StringComparer.Ordinal);
        var list = new List<FileDifference>();
        foreach (var file in plan.Index.Files)
        {
            if (planned.TryGetValue(file.Path, out var p))
            {
                long transfer = 0;
                for (int k = 0; k < p.Blocks.Length; k++)
                {
                    if (p.Blocks[k].Kind == BlockSourceKind.Download)
                    {
                        transfer += p.File.BlockLength(k, blockSize);
                    }
                }

                list.Add(new FileDifference(file.Path, existedBefore(file.Path) ? FileChange.Changed : FileChange.New, file.Size, transfer, file.Size - transfer));
            }
            else
            {
                list.Add(new FileDifference(file.Path, FileChange.Unchanged, file.Size, 0, file.Size));
            }
        }

        list.AddRange(deleted.Select(d => new FileDifference(d.Path, FileChange.Deleted, d.Size, 0, 0)));
        return list
            .OrderBy(d => d.Change switch { FileChange.Changed or FileChange.New => 0, FileChange.Deleted => 1, FileChange.Ignored => 3, _ => 2 })
            .ThenByDescending(d => d.TransferBytes)
            .ThenBy(d => d.Path, Index.BuildPaths.Comparer)
            .ToList();
    }
}
