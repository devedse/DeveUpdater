using System.Buffers;
using System.Collections.Concurrent;
using DeveUpdater.Core.IO;
using DeveUpdater.Core.Index;
using Microsoft.Win32.SafeHandles;

namespace DeveUpdater.Core.Client;

/// <summary>
/// The new files of an <see cref="UpdatePlan"/> while they are being put together in a staging folder, with one write
/// handle per file (positional writes from several threads are fine).
/// </summary>
public sealed class StagedFiles : IDisposable
{
    private readonly SafeFileHandle?[] _handles;
    private int[]? _remaining;
    private int[][]? _ready;
    private Action<int>? _complete;

    private StagedFiles(string[] paths)
    {
        Paths = paths;
        _handles = new SafeFileHandle?[paths.Length];
    }

    /// <summary>The staging file of each file in <see cref="UpdatePlan.Files"/>.</summary>
    public IReadOnlyList<string> Paths { get; }

    /// <summary>
    /// The staging files of <paramref name="plan"/> below <paramref name="directory"/>, created with their final sizes.
    /// Files that already exist with the right size are kept (an upload that is resumed).
    /// </summary>
    public static StagedFiles Create(UpdatePlan plan, string directory, bool keepExisting = false)
    {
        var paths = plan.Files.Select(f => BuildPaths.Combine(directory, f.File.Path)).ToArray();
        for (int i = 0; i < paths.Length; i++)
        {
            if (keepExisting && File.Exists(paths[i]) && new FileInfo(paths[i]).Length == plan.Files[i].File.Size)
            {
                continue;
            }

            Directory.CreateDirectory(Path.GetDirectoryName(paths[i])!);
            using var handle = File.OpenHandle(paths[i], FileMode.Create, FileAccess.Write);
            RandomAccess.SetLength(handle, plan.Files[i].File.Size);
        }

        return new StagedFiles(paths);
    }

    public SafeFileHandle this[int file]
    {
        get
        {
            lock (_handles)
            {
                return _handles[file] ??= File.OpenHandle(Paths[file], FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite);
            }
        }
    }

    /// <summary>
    /// Writes every staged file through to the disk (except those <paramref name="done"/> says were already). Done
    /// before they are installed: after a power cut, a file that was only in the disk cache could otherwise have the
    /// right size and time but zeros in it, and be trusted.
    /// </summary>
    public void FlushToDisk(Func<int, bool>? done = null)
    {
        for (int i = 0; i < Paths.Count; i++)
        {
            if (done?.Invoke(i) != true)
            {
                RandomAccess.FlushToDisk(this[i]);
            }
        }
    }

    /// <summary>
    /// Calls <paramref name="complete"/> (from the thread that wrote the last block) once all blocks of a file are in
    /// place: downloaded, copied, or found already there. Files with blocks that repeat others (copied at the very end)
    /// and empty files are not reported.
    /// </summary>
    public void WhenComplete(UpdatePlan plan, Action<int> complete)
    {
        _ready = plan.Files.Select(f => new int[f.Blocks.Length]).ToArray();
        _remaining = plan.Files.Select(f => f.Blocks.Any(b => b.Kind == BlockSourceKind.Copy) ? -1 : f.Blocks.Length).ToArray();
        _complete = complete;
    }

    /// <summary>Notes that block <paramref name="block"/> of file <paramref name="file"/> is in place (see <see cref="WhenComplete"/>).</summary>
    public void BlockReady(int file, int block)
    {
        if (_remaining is not { } remaining || remaining[file] < 0 || Interlocked.Exchange(ref _ready![file][block], 1) == 1)
        {
            return;
        }

        if (Interlocked.Decrement(ref remaining[file]) == 0)
        {
            _complete!(file);
        }
    }

    public void Dispose()
    {
        lock (_handles)
        {
            for (int i = 0; i < _handles.Length; i++)
            {
                _handles[i]?.Dispose();
                _handles[i] = null;
            }
        }
    }
}

/// <summary>
/// Puts the new files of an <see cref="UpdatePlan"/> together: the blocks that already exist somewhere are copied (and
/// checked), the blocks that arrive (downloaded by a player, uploaded to the server) are checked and written, and
/// blocks that occur more than once are copied from where they were written. Used by the downloader and by the
/// server for uploads.
/// </summary>
public static class BlockAssembly
{
    /// <summary>Writes block <paramref name="block"/> of file <paramref name="file"/> when its hash matches; false (nothing written) when it does not.</summary>
    public static bool WriteVerified(UpdatePlan plan, StagedFiles staged, int file, int block, ReadOnlySpan<byte> data)
    {
        if (!IsBlock(plan, file, block, data))
        {
            return false;
        }

        RandomAccess.Write(staged[file], data, (long)block * plan.Index.BlockSize);
        staged.BlockReady(file, block);
        return true;
    }

    /// <summary>Whether <paramref name="data"/> is block <paramref name="block"/> of file <paramref name="file"/> (its length and hash).</summary>
    private static bool IsBlock(UpdatePlan plan, int file, int block, ReadOnlySpan<byte> data)
    {
        var f = plan.Files[file].File;
        return data.Length == f.BlockLength(block, plan.Index.BlockSize) && BlockHash.StrongOf(data) == f.Blocks[block].Strong;
    }

    /// <summary>
    /// Copies every <see cref="BlockSourceKind.Local"/> block from where the plan found it, checking each against its
    /// hash. Returns the blocks that could not be copied (the source changed or is gone); they have to come another way.
    /// A block that the plan found at its own place in its own staged file (left there by an interrupted run) is
    /// already where it belongs: it is only checked, not written again.
    /// </summary>
    /// <param name="progress">Called with the number of further bytes copied (from several threads).</param>
    /// <param name="skip">Files (in <see cref="UpdatePlan.Files"/>) that are put in place another way.</param>
    public static List<(int File, int Block)> CopyLocalBlocks(UpdatePlan plan, StagedFiles staged, int threads, Action<long>? progress = null, CancellationToken token = default, Func<int, bool>? skip = null)
    {
        int blockSize = plan.Index.BlockSize;
        var failed = new ConcurrentBag<(int File, int Block)>();
        var sourceOf = new Dictionary<string, int>(StringComparer.Ordinal);
        for (int s = 0; s < plan.LocalSources.Count; s++)
        {
            sourceOf.TryAdd(plan.LocalSources[s], s);
        }

        var ownSource = staged.Paths.Select(p => sourceOf.GetValueOrDefault(p, -1)).ToArray();
        var local = plan.Files.SelectMany((f, i) => f.Blocks.Select((b, k) => (i, k, b))).Where(x => x.b.Kind == BlockSourceKind.Local && skip?.Invoke(x.i) != true).ToList();
        using (var sources = new FileHandleCache())
        {
            Parallel.ForEach(local, new ParallelOptions { MaxDegreeOfParallelism = Math.Max(1, threads), CancellationToken = token }, x =>
            {
                var file = plan.Files[x.i].File;
                int length = file.BlockLength(x.k, blockSize);
                bool alreadyThere = x.b.Index == ownSource[x.i] && x.b.Offset == (long)x.k * blockSize;
                byte[] buffer = ArrayPool<byte>.Shared.Rent(length);
                try
                {
                    var data = buffer.AsSpan(0, length);
                    int read = alreadyThere ? FileHandleCache.ReadPadded(staged[x.i], x.b.Offset, data) : sources.ReadPadded(plan.LocalSources[x.b.Index], x.b.Offset, data);
                    if (read != length || !(alreadyThere ? IsBlock(plan, x.i, x.k, data) : WriteVerified(plan, staged, x.i, x.k, data)))
                    {
                        failed.Add((x.i, x.k));
                    }
                    else if (alreadyThere)
                    {
                        staged.BlockReady(x.i, x.k);
                    }
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                {
                    failed.Add((x.i, x.k));
                }
                finally
                {
                    ArrayPool<byte>.Shared.Return(buffer);
                }

                progress?.Invoke(length);
            });
        }

        return failed.OrderBy(f => f.File).ThenBy(f => f.Block).ToList();
    }

    /// <summary>Copies every <see cref="BlockSourceKind.Copy"/> block from the block of the new build it repeats (which must be written by now).</summary>
    public static void CopyRepeatedBlocks(UpdatePlan plan, StagedFiles staged)
    {
        int blockSize = plan.Index.BlockSize;
        for (int f = 0; f < plan.Files.Count; f++)
        {
            var file = plan.Files[f];
            for (int k = 0; k < file.Blocks.Length; k++)
            {
                if (file.Blocks[k].Kind == BlockSourceKind.Copy)
                {
                    var from = file.Blocks[k];
                    var data = new byte[file.File.BlockLength(k, blockSize)];
                    RandomAccess.Read(staged[from.Index], data, from.Offset * blockSize);
                    RandomAccess.Write(staged[f], data, (long)k * blockSize);
                }
            }
        }
    }

    /// <summary>The blocks of a kind (usually <see cref="BlockSourceKind.Download"/>), in file and block order.</summary>
    public static IEnumerable<(int File, int Block)> BlocksOf(UpdatePlan plan, BlockSourceKind kind)
        => plan.Files.SelectMany((f, i) => f.Blocks.Select((b, k) => (i, k, b.Kind))).Where(x => x.Kind == kind).Select(x => (x.i, x.k));

    /// <summary>Runs of consecutive blocks of one file, at most <paramref name="maxBytes"/> long, for one request each.</summary>
    public static List<(int File, int First, int Count)> Ranges(UpdatePlan plan, IEnumerable<(int File, int Block)> blocks, int maxBytes)
    {
        int maxBlocks = Math.Max(1, maxBytes / plan.Index.BlockSize);
        var ranges = new List<(int File, int First, int Count)>();
        foreach (var (file, block) in blocks)
        {
            if (ranges.Count > 0 && ranges[^1] is var last && last.File == file && last.First + last.Count == block && last.Count < maxBlocks)
            {
                ranges[^1] = (file, last.First, last.Count + 1);
            }
            else
            {
                ranges.Add((file, block, 1));
            }
        }

        return ranges;
    }
}
