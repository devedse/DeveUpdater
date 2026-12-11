using System.Collections.Concurrent;
using Microsoft.Win32.SafeHandles;

namespace DeveUpdater.Core.IO;

/// <summary>
/// Thread-safe cache of open read-only file handles for positional (pread-style) reads via
/// <see cref="RandomAccess"/>. Positional reads need no shared file position, so many threads can read the same
/// handle concurrently.
/// </summary>
public sealed class FileHandleCache : IDisposable
{
    private readonly ConcurrentDictionary<string, SafeFileHandle> _handles = new(StringComparer.Ordinal);
    private readonly Lock _opening = new();

    /// <summary>The open handle for <paramref name="path"/>; the first call opens it.</summary>
    /// <remarks>Opening happens under a lock: with a plain GetOrAdd, threads that ask at the same time can each open the
    /// file, and the handles that lose stay open (keeping the file locked) until they are garbage collected. A failed
    /// open is not remembered: the next call tries again.</remarks>
    public SafeFileHandle Get(string path)
    {
        if (_handles.TryGetValue(path, out var handle))
        {
            return handle;
        }

        lock (_opening)
        {
            if (!_handles.TryGetValue(path, out handle))
            {
                handle = File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, FileOptions.RandomAccess);
                _handles[path] = handle;
            }

            return handle;
        }
    }

    /// <summary>
    /// Reads as many bytes as available at <paramref name="offset"/> into <paramref name="destination"/> and
    /// zero-fills the rest. Returns the number of real bytes read.
    /// </summary>
    public int ReadPadded(string path, long offset, Span<byte> destination) => ReadPadded(Get(path), offset, destination);

    public static int ReadPadded(SafeFileHandle handle, long offset, Span<byte> destination)
    {
        int total = 0;
        while (total < destination.Length)
        {
            int n = RandomAccess.Read(handle, destination[total..], offset + total);
            if (n <= 0)
            {
                break;
            }

            total += n;
        }

        destination[total..].Clear();
        return total;
    }

    /// <summary>Close one cached handle (e.g. before the file is replaced).</summary>
    public void Close(string path)
    {
        if (_handles.TryRemove(path, out var h))
        {
            h.Dispose();
        }
    }

    public void Dispose()
    {
        foreach (var h in _handles.Values)
        {
            h.Dispose();
        }

        _handles.Clear();
    }
}
