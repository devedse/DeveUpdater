using System.Numerics;
using DeveParTools.Core.Hashing;
using DeveParTools.Core.Scanning;
using DeveUpdater.Core.Index;

namespace DeveUpdater.Core.Client;

/// <summary>
/// The blocks a player still needs, in the form <see cref="BlockScanner"/> searches for: a bit filter and a table of
/// rolling checksums for the full-size blocks, and the short last blocks of files by length and strong hash.
/// </summary>
/// <remarks>
/// <para><b>Content ids.</b> Blocks with the same bytes (zeros, padding, an asset that is in two paks) get one content
/// id: finding it once is enough for every place it is needed.</para>
/// <para><b>The filter.</b> In a part of a file that does not match, the scanner moves one byte at a time and asks
/// <see cref="MayMatch"/> at every byte, so that question must be nearly free. It is one bit in a table; the table gets
/// about 32 bits per block (so roughly 3% of the bits are set and 97% of the bytes are rejected right away), capped at
/// 1 MiB so it stays in the processor's cache:</para>
/// <code>
/// blocks       filter        bits set
/// 131,072      512 KiB       ~3%      (8 GB of 64 KiB blocks)
/// 819,200      1 MiB         ~9%      (50 GB)
/// </code>
/// <para>Only on a hit does the scanner look up the checksum table and compute the strong hash of the window.</para>
/// </remarks>
public sealed class BlockMatcher : IBlockMatcher
{
    private readonly RollingCrc64 _roll;
    private readonly ulong[] _filter;
    private readonly ulong _filterMask;
    private readonly Dictionary<ulong, int> _firstByWeak = [];
    private readonly List<int> _nextSameWeak = [];
    private readonly List<UInt128> _strong = [];
    private readonly Dictionary<(int Length, UInt128 Strong), int> _ids = [];
    private readonly IReadOnlyCollection<int> _tails;

    /// <param name="blocks">Every needed block with its length (repeats are fine).</param>
    public BlockMatcher(int blockSize, IEnumerable<(BlockHash Hash, int Length)> blocks)
    {
        BlockSize = blockSize;
        _roll = new RollingCrc64(blockSize);
        var full = new List<(ulong Weak, int Id)>();
        foreach (var (hash, length) in blocks)
        {
            if (_ids.ContainsKey((length, hash.Strong)))
            {
                continue;
            }

            int id = _ids.Count;
            _ids[(length, hash.Strong)] = id;
            _strong.Add(hash.Strong);
            _nextSameWeak.Add(-1);
            if (length == blockSize)
            {
                full.Add((hash.Weak, id));
            }
        }

        int bits = (int)Math.Clamp(BitOperations.RoundUpToPowerOf2((uint)Math.Max(1, full.Count) * 32u), 1u << 16, 1u << 23);
        _filter = new ulong[bits / 64];
        _filterMask = (ulong)bits - 1;
        foreach (var (weak, id) in full)
        {
            ulong bit = weak & _filterMask;
            _filter[bit >> 6] |= 1UL << (int)(bit & 63);
            if (_firstByWeak.TryGetValue(weak, out int first))
            {
                _nextSameWeak[id] = first;
            }

            _firstByWeak[weak] = id;
        }

        _tails = [];
    }

    private BlockMatcher(BlockMatcher other, IReadOnlyCollection<int> tails)
    {
        BlockSize = other.BlockSize;
        _roll = other._roll;
        _filter = other._filter;
        _filterMask = other._filterMask;
        _firstByWeak = other._firstByWeak;
        _nextSameWeak = other._nextSameWeak;
        _strong = other._strong;
        _ids = other._ids;
        _tails = tails;
    }

    public int BlockSize { get; }

    /// <summary>The number of distinct blocks.</summary>
    public int ContentCount => _ids.Count;

    /// <summary>
    /// The same matcher, but also checking the end of each scanned file for a short block of <paramref name="length"/>
    /// bytes (the last block of the file at the same path in the new build: the usual place to find it again).
    /// </summary>
    public IBlockMatcher WithTail(int length) => new BlockMatcher(this, length > 0 && length < BlockSize ? [length] : []);

    /// <summary>The content id of a block, or -1 when it is not one of the needed blocks.</summary>
    public int ContentId(BlockHash hash, int length) => _ids.GetValueOrDefault((length, hash.Strong), -1);

    public ulong Weak(ReadOnlySpan<byte> window) => Crc64Iso.Compute(window);

    public ulong Slide(ulong weak, byte outgoing, byte incoming) => _roll.Slide(weak, outgoing, incoming);

    public bool MayMatch(ulong weak)
    {
        ulong bit = weak & _filterMask;
        return (_filter[bit >> 6] & (1UL << (int)(bit & 63))) != 0;
    }

    public int MatchFull(ulong weak, ReadOnlySpan<byte> window)
    {
        if (!_firstByWeak.TryGetValue(weak, out int id))
        {
            return -1;
        }

        var strong = BlockHash.StrongOf(window);
        for (; id >= 0; id = _nextSameWeak[id])
        {
            if (_strong[id] == strong)
            {
                return id;
            }
        }

        return -1;
    }

    public IReadOnlyCollection<int> TailLengths => _tails;

    public int MatchTail(ReadOnlySpan<byte> data) => _ids.GetValueOrDefault((data.Length, BlockHash.StrongOf(data)), -1);
}
