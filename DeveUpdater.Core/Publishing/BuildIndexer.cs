using System.Buffers;
using System.Collections.Concurrent;
using DeveUpdater.Core.Index;
using Microsoft.Win32.SafeHandles;

namespace DeveUpdater.Core.Publishing;

/// <summary>
/// Reads every file of a build folder once, computes the hashes of all its blocks, and (optionally) writes a copy of
/// the folder at the same time.
/// </summary>
/// <remarks>
/// <para>The work is split into chunks of about 4 MiB (a whole number of blocks) and spread over all cores, so a build
/// with one huge pak file is hashed as fast as one with many small files:</para>
/// <code>
/// Game.pak  [chunk 0][chunk 1][chunk 2] …     each chunk: read once → hash its blocks → write it to the copy
/// a.ini     [chunk 0]
/// </code>
/// <para>When a copy is made, the hashes describe exactly the bytes that were written, even if the source is changed
/// while it is read. Whether the source changed is checked by the caller (<see cref="SourceSnapshot"/>).</para>
/// </remarks>
public static class BuildIndexer
{
    private const int ChunkTarget = 4 << 20;

    /// <summary>Hashes (and copies) the files below <paramref name="source"/>.</summary>
    /// <param name="copyTo">A folder to copy the build to (must not exist yet), or null to only hash.</param>
    /// <param name="progress">Called with the number of further bytes done (from several threads).</param>
    /// <exception cref="SourceChangedException">A file became shorter while it was read, or disappeared.</exception>
    /// <param name="leaveOut">Files (build paths) that are not part of the build, besides the .deveupdater folder.</param>
    public static IReadOnlyList<IndexedFile> HashFolder(string source, string? copyTo, int blockSize, int threads = 0, Action<long>? progress = null, CancellationToken token = default, Func<string, bool>? leaveOut = null)
    {
        threads = threads > 0 ? threads : Environment.ProcessorCount;
        var entries = ListFiles(source, leaveOut);
        int chunk = Math.Max(1, ChunkTarget / blockSize) * blockSize;
        var blocks = new BlockHash[entries.Count][];
        var executable = new bool[entries.Count];
        var work = new List<(int File, long Offset)>();
        for (int i = 0; i < entries.Count; i++)
        {
            blocks[i] = new BlockHash[(entries[i].Size + blockSize - 1) / blockSize];
            for (long offset = 0; offset < entries[i].Size; offset += chunk)
            {
                work.Add((i, offset));
            }

            if (copyTo != null)
            {
                string target = BuildPaths.Combine(copyTo, entries[i].Path);
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                using var handle = File.OpenHandle(target, FileMode.CreateNew, FileAccess.Write, FileShare.None, FileOptions.None, entries[i].Size);
                RandomAccess.SetLength(handle, entries[i].Size);
            }
        }

        var remaining = new int[entries.Count];
        foreach (var item in work)
        {
            remaining[item.File]++;
        }

        var targets = new Dictionary<int, SafeFileHandle>();
        try
        {
            Parallel.ForEach(
                System.Collections.Concurrent.Partitioner.Create(work, EnumerablePartitionerOptions.NoBuffering),
                new ParallelOptions { MaxDegreeOfParallelism = threads, CancellationToken = token },
                item =>
                {
                    var entry = entries[item.File];
                    int length = (int)Math.Min(chunk, entry.Size - item.Offset);
                    byte[] buffer = ArrayPool<byte>.Shared.Rent(length);
                    try
                    {
                        var data = buffer.AsSpan(0, length);
                        ReadExactly(entry.FullPath, item.Offset, data);
                        if (item.Offset == 0)
                        {
                            executable[item.File] = ExecutableDetector.LooksExecutable(data);
                        }

                        int first = (int)(item.Offset / blockSize);
                        for (int b = 0; b * blockSize < length; b++)
                        {
                            blocks[item.File][first + b] = BlockHash.Of(data.Slice(b * blockSize, Math.Min(blockSize, length - (b * blockSize))));
                        }

                        if (copyTo != null)
                        {
                            Write(copyTo, item.File, data, item.Offset);
                        }

                        progress?.Invoke(length);
                    }
                    finally
                    {
                        ArrayPool<byte>.Shared.Return(buffer);
                    }
                });
        }
        catch (AggregateException e)
        {
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(e.InnerExceptions[0]).Throw();
            throw;
        }
        finally
        {
            foreach (var handle in targets.Values)
            {
                handle.Dispose();
            }
        }

        // One handle per file being copied, closed after its last chunk (a build can have tens of thousands of files).
        void Write(string root, int file, ReadOnlySpan<byte> data, long offset)
        {
            SafeFileHandle? handle;
            lock (targets)
            {
                if (!targets.TryGetValue(file, out handle))
                {
                    targets[file] = handle = File.OpenHandle(BuildPaths.Combine(root, entries[file].Path), FileMode.Open, FileAccess.Write, FileShare.Write);
                }
            }

            RandomAccess.Write(handle, data, offset);
            lock (targets)
            {
                if (--remaining[file] == 0 && targets.Remove(file, out var done))
                {
                    done.Dispose();
                }
            }
        }

        return entries.Select((e, i) => new IndexedFile(e.Path, e.Size, executable[i], blocks[i])).ToList();
    }

    /// <summary>
    /// The files of the build below <paramref name="root"/> (hidden ones included), in build order: everything except
    /// the .deveupdater folder (<see cref="BuildPaths.IsStateFolder"/>) and what <paramref name="leaveOut"/> says.
    /// </summary>
    public static List<(string Path, string FullPath, long Size)> ListFiles(string root, Func<string, bool>? leaveOut = null)
    {
        var options = new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = 0, IgnoreInaccessible = false };
        return new DirectoryInfo(root).EnumerateFiles("*", options)
            .Where(f => !IsDanglingLink(f))
            .Select(f => (Path: BuildPaths.Relative(root, f.FullName), f.FullName, Size: f.Length))
            .Where(f => !BuildPaths.IsStateFolder(f.Path) && leaveOut?.Invoke(f.Path) != true)
            .OrderBy(f => f.Path, BuildPaths.Comparer)
            .ToList();
    }

    /// <summary>
    /// A symbolic link to something that is not there (any more): it has no content, so it is not part of a build. (It
    /// cannot be opened; counting it would make the folder look changed on every try, and publish it again forever.)
    /// </summary>
    internal static bool IsDanglingLink(FileInfo file)
    {
        try
        {
            return file.LinkTarget != null && file.ResolveLinkTarget(returnFinalTarget: true) is not { Exists: true };
        }
        catch (IOException)
        {
            return true; // a loop of links
        }
    }

    private static void ReadExactly(string path, long offset, Span<byte> destination)
    {
        try
        {
            using var handle = File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            int total = 0;
            while (total < destination.Length)
            {
                int n = RandomAccess.Read(handle, destination[total..], offset + total);
                if (n <= 0)
                {
                    throw new SourceChangedException($"{path} became shorter while it was read.");
                }

                total += n;
            }
        }
        catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException)
        {
            throw new SourceChangedException($"{path} disappeared while it was read.", e);
        }
    }
}

/// <summary>The build folder changed while it was being read: the copy is not finished yet.</summary>
public sealed class SourceChangedException : IOException
{
    public SourceChangedException(string message)
        : base(message)
    {
    }

    public SourceChangedException(string message, Exception inner)
        : base(message, inner)
    {
    }
}

/// <summary>Tells programs and scripts (which need the executable mark on Linux and macOS) from other files by their first bytes.</summary>
public static class ExecutableDetector
{
    /// <summary>
    /// True for ELF programs and libraries (Linux), Mach-O programs (macOS) and scripts starting with "#!". Decided by
    /// content, not by the file's permissions, which are lost when a build is copied from Windows.
    /// </summary>
    public static bool LooksExecutable(ReadOnlySpan<byte> start)
    {
        if (start.Length >= 2 && start[0] == '#' && start[1] == '!')
        {
            return true;
        }

        if (start.Length < 4)
        {
            return false;
        }

        uint magic = (uint)((start[0] << 24) | (start[1] << 16) | (start[2] << 8) | start[3]);
        return magic is 0x7F454C46 // ELF
            or 0xFEEDFACE or 0xFEEDFACF or 0xCEFAEDFE or 0xCFFAEDFE; // Mach-O 32/64-bit, both byte orders
    }
}
