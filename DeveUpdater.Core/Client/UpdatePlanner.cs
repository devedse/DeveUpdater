using DeveUpdater.Core.IO;
using DeveUpdater.Core.Scanning;
using DeveUpdater.Core.Index;

namespace DeveUpdater.Core.Client;

/// <summary>
/// Works out what an update needs: looks at the player's files, finds every block of the new build that is already
/// somewhere on their disk, and plans the rest as downloads.
/// </summary>
/// <remarks>
/// <para><b>1. Unchanged files.</b> A file whose size and last write time are what they were right after the last
/// install, and whose hash in the new build is the same, is skipped without reading it (see <see cref="InstallState"/>).
/// With "check all files", every file is read instead.</para>
/// <para><b>2. Moved or renamed files.</b> A new file with the same hash as a file the player already has (or as one of
/// the <c>copies</c> the caller knows of) is copied from that file.</para>
/// <para><b>3. Changed files.</b> The rest are searched for: the old version of each changed file, the old files that
/// the new build no longer has (content often moves between files), and whatever an interrupted update had already
/// downloaded. <see cref="BlockScanner"/> slides a rolling checksum over every byte of them, so a block is found even
/// when an insert has shifted it, or when it now lives in another file:</para>
/// <code>
/// old Game.pak   [A][B][C][D][E]
/// new Game.pak   [A][B][x][C][D][E][F]       x inserted, F appended
///                 =  =  ↓  ←  ←  ←  ↓        = in place, ← found at another offset, ↓ downloaded
/// </code>
/// <para>A changed file whose blocks are all found at their own places is not changed at all (it only looked changed,
/// e.g. because there was no cache yet) and is left alone.</para>
/// <para><b>4. The rest is downloaded</b>, each distinct block once: a block that is needed in several places is
/// downloaded at the first and copied to the others.</para>
/// </remarks>
public static class UpdatePlanner
{
    /// <param name="extraSources">More files to search (what an interrupted update had downloaded).</param>
    /// <param name="scanned">Progress: bytes searched so far and in total.</param>
    /// <param name="keep">Files of the old build that stay even though the new build does not have them (the app's ignore list: the game's own files).</param>
    /// <param name="copies">More whole files whose content is known (hash → full path): a new file with that hash is copied from it.</param>
    /// <param name="staging">
    /// Where the new files are put together. A file there from an earlier, interrupted run, with the size of the new
    /// file it is for, is finished in place: its blocks that are already right are planned as "local" blocks at their
    /// own place (see <see cref="BlockAssembly.CopyLocalBlocks"/>, which only checks those), so trying again needs no
    /// second copy on the disk.
    /// </param>
    /// <param name="ignoreCase">Whether the install folder's file system ignores the case of names; null: find out (see <see cref="IgnoresCase"/>).</param>
    public static UpdatePlan Plan(BuildIndex index, byte[] indexBytes, byte[] signature, string installDirectory, InstallState state, IReadOnlyList<string> extraSources, bool checkAllFiles, int threads = 0, Action<long, long>? scanned = null, CancellationToken token = default, Func<string, bool>? keep = null, IReadOnlyDictionary<string, string>? copies = null, string? staging = null, bool? ignoreCase = null)
    {
        threads = threads > 0 ? threads : Environment.ProcessorCount;
        int blockSize = index.BlockSize;
        var pathComparer = ignoreCase ?? IgnoresCase(installDirectory) ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
        var cached = new Dictionary<string, InstalledFile>(StringComparer.Ordinal);
        foreach (var file in state.Files)
        {
            cached.TryAdd(file.Path, file);
        }

        // 1. Unchanged files, and a hash → file table of the cached files that are still as installed.
        var needs = new List<int>();
        var validByHash = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var file in state.Files)
        {
            string full = BuildPaths.Combine(installDirectory, file.Path);
            if (!checkAllFiles && StillAsInstalled(file, full))
            {
                validByHash.TryAdd(file.Hash, full);
            }
        }

        for (int i = 0; i < index.Files.Count; i++)
        {
            var file = index.Files[i];
            string full = BuildPaths.Combine(installDirectory, file.Path);
            bool unchanged = !checkAllFiles && cached.TryGetValue(file.Path, out var c) && c.Hash == file.HashHex && c.Size == file.Size && StillAsInstalled(c, full);
            if (!unchanged)
            {
                needs.Add(i);
            }
        }

        var sources = new List<string>();
        var sourceIndex = new Dictionary<string, int>(pathComparer);
        int AddSource(string full)
        {
            if (!sourceIndex.TryGetValue(full, out int s))
            {
                sourceIndex[full] = s = sources.Count;
                sources.Add(full);
            }

            return s;
        }

        // 2. Moved or renamed files: copy them whole from the file with the same hash.
        var blocks = new Dictionary<int, (BlockSource[] Blocks, int Source)>();
        var search = new List<int>();
        foreach (int i in needs)
        {
            var file = index.Files[i];
            if (file.Size > 0 && (validByHash.TryGetValue(file.HashHex, out var from) || copies?.TryGetValue(file.HashHex, out from) == true))
            {
                int s = AddSource(from!);
                blocks[i] = (Enumerable.Range(0, file.Blocks.Count).Select(k => new BlockSource(BlockSourceKind.Local, s, (long)k * blockSize)).ToArray(), s);
            }
            else
            {
                search.Add(i);
            }
        }

        // 3. Files to search: old versions of changed files, old files that are going away, interrupted downloads.
        var samePath = new Dictionary<int, int>(); // source → file of the new build at the same path
        var stagedFor = new Dictionary<int, int>(); // source → file of the new build that it is the staged copy of
        var stagedAt = new Dictionary<int, int>(); // file of the new build → its staged copy (a source)
        foreach (int i in search)
        {
            var file = index.Files[i];
            string full = BuildPaths.Combine(installDirectory, file.Path);
            if (File.Exists(full))
            {
                samePath[AddSource(full)] = i;
            }

            string? staged = staging == null ? null : BuildPaths.Combine(staging, file.Path);
            if (file.Size > 0 && staged != null && SizeOf(staged) == file.Size)
            {
                int s = AddSource(staged);
                stagedAt[i] = s;
                stagedFor[s] = i;
            }
        }

        // On a file system that ignores case, the old "Data/Foo.pak" is the new build's "Data/foo.pak": deleting it would delete the new file.
        var newPaths = index.Files.Select(f => f.Path).ToHashSet(pathComparer);
        var deletes = new List<string>();
        foreach (var file in state.Files)
        {
            string full = BuildPaths.Combine(installDirectory, file.Path);
            if (!newPaths.Contains(file.Path) && File.Exists(full) && keep?.Invoke(file.Path) != true)
            {
                deletes.Add(file.Path);
                AddSource(full);
            }
        }

        foreach (var extra in extraSources.Where(File.Exists))
        {
            AddSource(extra);
        }

        var matcher = new BlockMatcher(blockSize, search.SelectMany(i => index.Files[i].Blocks.Select((b, k) => (b, index.Files[i].BlockLength(k, blockSize)))));
        var content = new Dictionary<int, int[]>();
        foreach (int i in search)
        {
            var file = index.Files[i];
            content[i] = file.Blocks.Select((b, k) => matcher.ContentId(b, file.BlockLength(k, blockSize))).ToArray();
        }

        var foundAt = new (int Source, long Offset)[matcher.ContentCount];
        Array.Fill(foundAt, (-1, 0L));
        var inPlace = search.ToDictionary(i => i, i => new bool[index.Files[i].Blocks.Count]);
        var alreadyStaged = stagedAt.Keys.ToDictionary(i => i, i => new bool[index.Files[i].Blocks.Count]);
        var toScan = sources.Select((path, s) => (Path: path, Source: s, Size: SizeOf(path)))
            .Where(x => x.Size > 0 && search.Count > 0)
            .OrderByDescending(x => x.Size)
            .ToList();
        long total = toScan.Sum(x => x.Size), done = 0;
        using (var handles = new FileHandleCache())
        {
            void Scan((string Path, int Source, long Size) item, int scanThreads)
            {
                token.ThrowIfCancellationRequested();
                int target = samePath.GetValueOrDefault(item.Source, -1), stagedTarget = stagedFor.GetValueOrDefault(item.Source, -1);
                int tailOf = target >= 0 ? target : stagedTarget;
                var withTail = tailOf >= 0 ? matcher.WithTail(index.Files[tailOf].BlockLength(index.Files[tailOf].Blocks.Count - 1, blockSize)) : matcher;
                List<FoundBlock> found;
                try
                {
                    // Opened here, so that a file that is gone or locked fails here and not in the scanner's threads.
                    handles.Get(item.Path);
                    found = BlockScanner.Scan(item.Path, withTail, handles, scanThreads, token, n => scanned?.Invoke(Interlocked.Add(ref done, n), total));
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                {
                    return; // gone or locked: its blocks are simply downloaded
                }
                finally
                {
                    handles.Close(item.Path);
                }

                // Whether a found block is the block that file i of the new build needs at that offset.
                bool BelongsAt(int i, FoundBlock f) => f.Offset % blockSize == 0 && f.Offset / blockSize < content[i].Length && content[i][f.Offset / blockSize] == f.BlockIndex;

                lock (foundAt)
                {
                    foreach (var f in found)
                    {
                        // A staged file is written to while the update is built: only its blocks that are already where
                        // they belong stay as they are, so only those can be used.
                        if (stagedTarget >= 0 && !BelongsAt(stagedTarget, f))
                        {
                            continue;
                        }

                        if (foundAt[f.BlockIndex].Source < 0)
                        {
                            foundAt[f.BlockIndex] = (item.Source, f.Offset);
                        }

                        if (stagedTarget >= 0)
                        {
                            alreadyStaged[stagedTarget][f.Offset / blockSize] = true;
                        }
                        else if (target >= 0 && BelongsAt(target, f))
                        {
                            inPlace[target][f.Offset / blockSize] = true;
                        }
                    }
                }
            }

            // Big files one at a time with all threads (the scanner splits them), small ones side by side.
            const long Big = 64L << 20;
            foreach (var item in toScan.Where(x => x.Size >= Big))
            {
                Scan(item, threads);
            }

            Parallel.ForEach(toScan.Where(x => x.Size < Big), new ParallelOptions { MaxDegreeOfParallelism = threads, CancellationToken = token }, item => Scan(item, 1));
        }

        // 4. Every block: in place (file unchanged), found locally, or downloaded once and copied where it repeats.
        var plans = new List<FilePlan>();
        var downloadedAt = new Dictionary<int, (int Plan, int Block)>();
        foreach (int i in needs)
        {
            var file = index.Files[i];
            if (blocks.TryGetValue(i, out var whole))
            {
                plans.Add(new FilePlan(file, whole.Blocks) { CopyOf = whole.Source });
                continue;
            }

            string full = BuildPaths.Combine(installDirectory, file.Path);
            if (inPlace[i].All(x => x) && File.Exists(full) && SizeOf(full) == file.Size)
            {
                continue; // already exactly the new file
            }

            var plan = new BlockSource[file.Blocks.Count];
            var staged = alreadyStaged.GetValueOrDefault(i);
            for (int k = 0; k < plan.Length; k++)
            {
                int c = content[i][k];
                if (staged?[k] == true)
                {
                    plan[k] = new BlockSource(BlockSourceKind.Local, stagedAt[i], (long)k * blockSize); // already there
                }
                else if (foundAt[c].Source >= 0)
                {
                    plan[k] = new BlockSource(BlockSourceKind.Local, foundAt[c].Source, foundAt[c].Offset);
                }
                else if (downloadedAt.TryGetValue(c, out var first))
                {
                    plan[k] = new BlockSource(BlockSourceKind.Copy, first.Plan, first.Block);
                }
                else
                {
                    downloadedAt[c] = (plans.Count, k);
                    plan[k] = new BlockSource(BlockSourceKind.Download, 0, 0);
                }
            }

            plans.Add(new FilePlan(file, plan));
        }

        return new UpdatePlan(index, indexBytes, signature, state.Fingerprint, plans, deletes, sources);
    }

    /// <summary>
    /// Whether the file system of <paramref name="directory"/> takes names that differ only in case for the same name
    /// (as Windows and macOS do, and FAT and exFAT drives on Linux). Found out by looking for the folder, or the
    /// nearest parent that exists, under its name in other case; when no name on the way has letters, the system's
    /// usual is assumed.
    /// </summary>
    internal static bool IgnoresCase(string directory)
    {
        for (var folder = new DirectoryInfo(Path.GetFullPath(directory)); folder.Parent != null; folder = folder.Parent)
        {
            string name = folder.Name, other = SwapCase(name);
            if (other != name && folder.Exists)
            {
                return Directory.Exists(Path.Combine(folder.Parent.FullName, other));
            }
        }

        return OperatingSystem.IsWindows() || OperatingSystem.IsMacOS();
    }

    private static string SwapCase(string name) => string.Create(name.Length, name, (span, s) =>
    {
        for (int i = 0; i < s.Length; i++)
        {
            span[i] = char.IsAsciiLetterUpper(s[i]) ? char.ToLowerInvariant(s[i]) : char.IsAsciiLetterLower(s[i]) ? char.ToUpperInvariant(s[i]) : s[i];
        }
    });

    /// <summary>Whether a file still has the size and time it had right after it was installed.</summary>
    internal static bool StillAsInstalled(InstalledFile file, string fullPath)
    {
        var info = new FileInfo(fullPath);
        return info.Exists && info.Length == file.Size && info.LastWriteTimeUtc.Ticks == file.Modified;
    }

    private static long SizeOf(string path)
    {
        var info = new FileInfo(path);
        return info.Exists ? info.Length : -1;
    }
}
