using DeveUpdater.Core.Index;

namespace DeveUpdater.Core.Client;

/// <summary>Where the bytes of one block of the new build come from.</summary>
public enum BlockSourceKind : byte
{
    /// <summary>Downloaded from the server.</summary>
    Download,

    /// <summary>Copied from a file the player already has (<see cref="BlockSource.Index"/> is in <see cref="UpdatePlan.LocalSources"/>).</summary>
    Local,

    /// <summary>
    /// Copied from another block of the new build that is downloaded first (the same bytes are needed twice;
    /// <see cref="BlockSource.Index"/> is a file in <see cref="UpdatePlan.Files"/>, <see cref="BlockSource.Offset"/> a block number).
    /// </summary>
    Copy,
}

/// <param name="Index">The local source file (<see cref="BlockSourceKind.Local"/>) or the planned file (<see cref="BlockSourceKind.Copy"/>).</param>
/// <param name="Offset">The byte offset in the local file, or the block number in the planned file.</param>
public readonly record struct BlockSource(BlockSourceKind Kind, int Index, long Offset);

/// <summary>A file of the new build that has to be (re)built, and where each of its blocks comes from.</summary>
public sealed record FilePlan(IndexedFile File, BlockSource[] Blocks)
{
    /// <summary>The whole file is this local source (in <see cref="UpdatePlan.LocalSources"/>): it has the same hash.</summary>
    public int? CopyOf { get; init; }
}

/// <summary>
/// What an update will do: which files of the new build must be built and from what, which old files go away, and how
/// much has to be downloaded. Made by <see cref="UpdatePlanner"/>, carried out by <see cref="UpdateEngine.ApplyAsync"/>.
/// </summary>
public sealed class UpdatePlan
{
    internal UpdatePlan(BuildIndex index, byte[] indexBytes, byte[] signature, string? fromFingerprint, IReadOnlyList<FilePlan> files, IReadOnlyList<string> deletes, IReadOnlyList<string> localSources)
    {
        Index = index;
        IndexBytes = indexBytes;
        Signature = signature;
        Fingerprint = index.Fingerprint;
        FromFingerprint = fromFingerprint;
        Files = files;
        Deletes = deletes;
        LocalSources = localSources;
        foreach (var file in files)
        {
            for (int b = 0; b < file.Blocks.Length; b++)
            {
                long length = file.File.BlockLength(b, index.BlockSize);
                if (file.Blocks[b].Kind == BlockSourceKind.Download)
                {
                    DownloadBlocks++;
                    DownloadBytes += length;
                }
                else
                {
                    LocalBlocks++;
                    LocalBytes += length;
                }
            }
        }
    }

    public BuildIndex Index { get; }

    internal byte[] IndexBytes { get; }

    internal byte[] Signature { get; }

    /// <summary>The build being installed.</summary>
    public string Fingerprint { get; }

    /// <summary>The build that was installed before, or null.</summary>
    public string? FromFingerprint { get; }

    /// <summary>The files that are new or changed.</summary>
    public IReadOnlyList<FilePlan> Files { get; }

    /// <summary>Files of the old build that the new build no longer has (relative paths).</summary>
    public IReadOnlyList<string> Deletes { get; }

    /// <summary>The player's files that blocks are copied from (full paths).</summary>
    public IReadOnlyList<string> LocalSources { get; }

    public long DownloadBytes { get; }

    public int DownloadBlocks { get; }

    /// <summary>Bytes of the new and changed files that come from the player's own files.</summary>
    public long LocalBytes { get; }

    public int LocalBlocks { get; }

    /// <summary>Made by a dry run: it shows what would happen and cannot be applied.</summary>
    public bool IsDryRun { get; internal set; }

    /// <summary>Nothing to download, build or delete: the install folder already is the build.</summary>
    public bool NothingToDo => Files.Count == 0 && Deletes.Count == 0;

    /// <summary>"412 MB to download (of 8.1 GB)".</summary>
    public string Summary => NothingToDo
        ? "Everything is up to date."
        : DownloadBytes == 0
            ? $"Nothing to download: {Files.Count:N0} files are put together from what you already have."
            : $"{Format.Bytes(DownloadBytes)} to download (of {Format.Bytes(Index.TotalSize)}); {Format.Bytes(LocalBytes)} comes from files you already have.";
}
