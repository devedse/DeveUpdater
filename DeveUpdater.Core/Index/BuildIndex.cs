using System.Buffers;
using System.Buffers.Binary;
using System.Text;
using DeveParTools.Core.Hashing;

namespace DeveUpdater.Core.Index;

/// <summary>The hashes of one block: a cheap rolling checksum to find it, and a strong hash to be sure.</summary>
/// <param name="Weak">CRC-64-ISO of the block's bytes. It can "roll" one byte at a time (see <see cref="RollingCrc64"/>).</param>
/// <param name="Strong">The first 16 bytes of the block's BLAKE3, read as a little-endian number.</param>
public readonly record struct BlockHash(ulong Weak, UInt128 Strong)
{
    /// <summary>The hashes of <paramref name="block"/> (a full block, or the shorter last block of a file).</summary>
    public static BlockHash Of(ReadOnlySpan<byte> block) => new(Crc64Iso.Compute(block), StrongOf(block));

    /// <summary>The first 16 bytes of BLAKE3, as a number (cheap to compare and to use as a dictionary key).</summary>
    public static UInt128 StrongOf(ReadOnlySpan<byte> block)
    {
        Span<byte> digest = stackalloc byte[16];
        Blake3.Hash(block, digest);
        return BinaryPrimitives.ReadUInt128LittleEndian(digest);
    }
}

/// <summary>One file of a build: where it goes, how big it is, and the hashes of its blocks.</summary>
/// <param name="Path">Relative path with '/' separators, e.g. "Game/Content/Paks/pakchunk0-Windows.pak".</param>
/// <param name="Executable">Whether the file must be marked executable on Linux and macOS (an ELF or Mach-O program, or a "#!" script).</param>
/// <param name="Blocks">The file's blocks in order; all have the build's block size except the last, which is shorter (or absent when the size divides evenly).</param>
public sealed record IndexedFile(string Path, long Size, bool Executable, IReadOnlyList<BlockHash> Blocks)
{
    /// <summary>
    /// The file's hash: BLAKE3 of its size and the strong hashes of all its blocks. Two files with the same hash have the
    /// same content. Computed from the block hashes, so neither the server nor the client reads a file twice.
    /// </summary>
    public byte[] Hash { get; } = HashOf(Size, Blocks);

    /// <summary><see cref="Hash"/> as lowercase hex (the form kept in the client's install state).</summary>
    public string HashHex => Convert.ToHexStringLower(Hash);

    /// <summary>Length of block <paramref name="index"/>: the block size, except for the last block.</summary>
    public int BlockLength(int index, int blockSize) => (int)Math.Min(blockSize, Size - ((long)index * blockSize));

    internal static byte[] HashOf(long size, IReadOnlyList<BlockHash> blocks)
    {
        var hasher = new Blake3Hasher();
        Span<byte> buffer = stackalloc byte[16];
        hasher.Update("DeveUpdater.File.v1"u8);
        BinaryPrimitives.WriteInt64LittleEndian(buffer, size);
        hasher.Update(buffer[..8]);
        foreach (var block in blocks)
        {
            BinaryPrimitives.WriteUInt128LittleEndian(buffer, block.Strong);
            hasher.Update(buffer);
        }

        return hasher.Finalize();
    }
}

/// <summary>
/// Everything a client needs to know about the current build of an app: its files, the hashes of every block, and
/// which program to start. The server publishes it together with a signature (see <see cref="BuildSigner"/>).
/// </summary>
/// <remarks>
/// <para><b>Blocks.</b> Every file is cut into blocks of <see cref="BlockSize"/> bytes, starting at offset 0; the last
/// block of a file is shorter. Block k of a file is therefore always bytes <c>k·B</c> to <c>(k+1)·B</c>, so a client can
/// fetch any run of blocks with an ordinary HTTP Range request on the file:</para>
/// <code>
/// Game.pak (200 KiB, B = 64 KiB):   [ block 0 | block 1 | block 2 | b3 ]
///                                    0        64K       128K      192K 200K
/// blocks 1–2  →  Range: bytes=65536-196607
/// </code>
/// <para><b>Deterministic.</b> The same files with the same block size and launch settings give the same bytes from
/// <see cref="ToBytes"/>, and so the same <see cref="Fingerprint"/>, on any machine: files are in a fixed order
/// (<see cref="BuildPaths.Compare"/>), and nothing about the server is included (no times, no permissions, no host
/// names). Copying an identical build to the server again therefore changes nothing for players.</para>
/// <para><b>Format</b> (little-endian, see <see cref="ToBytes"/>):</para>
/// <code>
/// "DeveUpdaterIndex"   16 bytes
/// u32 format (1)       u32 block size
/// str launch           str launch arguments          (str = u32 byte length + UTF-8)
/// u32 file count
/// per file:  str path   u64 size   u8 flags (1 = executable)   u32 block count
///            per block: u64 weak   u128 strong
/// </code>
/// </remarks>
public sealed class BuildIndex
{
    /// <summary>The format written by this version.</summary>
    public const int FormatVersion = 1;

    /// <summary>The block size used unless the server is configured otherwise: 64 KiB.</summary>
    public const int DefaultBlockSize = 64 * 1024;

    /// <summary>The smallest and largest block sizes accepted.</summary>
    public const int MinBlockSize = 256, MaxBlockSize = 64 * 1024 * 1024;

    private static ReadOnlySpan<byte> Magic => "DeveUpdaterIndex"u8;

    private byte[]? _bytes;
    private Dictionary<string, IndexedFile>? _byPath;

    /// <param name="files">The files, in any order (they are sorted here).</param>
    /// <param name="launch">The program to start after updating (a path from <paramref name="files"/>), or null when unknown.</param>
    public BuildIndex(int blockSize, IEnumerable<IndexedFile> files, string? launch = null, string arguments = "")
    {
        if (blockSize is < MinBlockSize or > MaxBlockSize)
        {
            throw new ArgumentOutOfRangeException(nameof(blockSize), blockSize, $"The block size must be between {MinBlockSize} and {MaxBlockSize} bytes.");
        }

        BlockSize = blockSize;
        Files = files.OrderBy(f => f.Path, BuildPaths.Comparer).ToList();
        Launch = string.IsNullOrEmpty(launch) ? null : launch;
        Arguments = arguments;
        for (int i = 0; i < Files.Count; i++)
        {
            var file = Files[i];
            BuildPaths.Validate(file.Path);
            long expected = (file.Size + blockSize - 1) / blockSize;
            if (file.Size < 0 || file.Blocks.Count != expected)
            {
                throw new InvalidDataException($"{file.Path}: {file.Blocks.Count} blocks for {file.Size} bytes; expected {expected}.");
            }

            if (i > 0 && BuildPaths.Compare(Files[i - 1].Path, file.Path) == 0)
            {
                throw new InvalidDataException($"{file.Path} is listed twice.");
            }
        }

        if (Launch != null && Find(Launch) == null)
        {
            throw new InvalidDataException($"The program to start ({Launch}) is not part of the build.");
        }
    }

    public int BlockSize { get; }

    /// <summary>The files, sorted by <see cref="BuildPaths.Compare"/>.</summary>
    public IReadOnlyList<IndexedFile> Files { get; }

    /// <summary>The program to start after updating, relative to the install folder; null when the server could not tell which one.</summary>
    public string? Launch { get; }

    /// <summary>Command-line arguments for <see cref="Launch"/>.</summary>
    public string Arguments { get; }

    public long TotalSize => Files.Sum(f => f.Size);

    public int TotalBlocks => Files.Sum(f => f.Blocks.Count);

    /// <summary>The file at <paramref name="path"/>, or null.</summary>
    public IndexedFile? Find(string path)
    {
        _byPath ??= Files.ToDictionary(f => f.Path, StringComparer.Ordinal);
        return _byPath.GetValueOrDefault(path);
    }

    /// <summary>
    /// The build's identity: the first 16 bytes of BLAKE3 over <see cref="ToBytes"/>, as 32 hex characters. It changes
    /// whenever anything a client would install changes, and only then.
    /// </summary>
    public string Fingerprint => FingerprintOf(ToBytes());

    /// <summary>The fingerprint of serialized index bytes.</summary>
    public static string FingerprintOf(ReadOnlySpan<byte> indexBytes)
    {
        Span<byte> digest = stackalloc byte[16];
        Blake3.Hash(indexBytes, digest);
        return Convert.ToHexStringLower(digest);
    }

    /// <summary>A copy with other launch settings (the files and their hashes stay the same).</summary>
    public BuildIndex WithLaunch(string? launch, string arguments) => new(BlockSize, Files, launch, arguments);

    /// <summary>The index in its binary form (cached; the index is immutable).</summary>
    public byte[] ToBytes() => _bytes ??= Serialize();

    private byte[] Serialize()
    {
        var w = new ArrayBufferWriter<byte>(64 + (Files.Count * 64) + (TotalBlocks * 24));
        w.Write(Magic);
        WriteUInt32(w, FormatVersion);
        WriteUInt32(w, (uint)BlockSize);
        WriteString(w, Launch ?? string.Empty);
        WriteString(w, Arguments);
        WriteUInt32(w, (uint)Files.Count);
        foreach (var file in Files)
        {
            WriteString(w, file.Path);
            var span = w.GetSpan(13);
            BinaryPrimitives.WriteInt64LittleEndian(span, file.Size);
            span[8] = file.Executable ? (byte)1 : (byte)0;
            BinaryPrimitives.WriteUInt32LittleEndian(span[9..], (uint)file.Blocks.Count);
            w.Advance(13);
            foreach (var block in file.Blocks)
            {
                span = w.GetSpan(24);
                BinaryPrimitives.WriteUInt64LittleEndian(span, block.Weak);
                BinaryPrimitives.WriteUInt128LittleEndian(span[8..], block.Strong);
                w.Advance(24);
            }
        }

        return w.WrittenSpan.ToArray();
    }

    /// <summary>Reads an index written by <see cref="ToBytes"/>.</summary>
    /// <exception cref="InvalidDataException">The bytes are not a valid index (damaged, or a newer format).</exception>
    public static BuildIndex Parse(ReadOnlySpan<byte> data)
    {
        var r = new Reader(data);
        if (!r.Take(Magic.Length).SequenceEqual(Magic))
        {
            throw new InvalidDataException("This is not a DeveUpdater build index.");
        }

        uint format = r.UInt32();
        if (format != FormatVersion)
        {
            throw new InvalidDataException($"The build index has format {format}; this version reads format {FormatVersion}. Update the downloader.");
        }

        int blockSize = (int)Math.Min(r.UInt32(), int.MaxValue);
        string launch = r.String();
        string arguments = r.String();
        uint count = r.UInt32();
        var files = new List<IndexedFile>((int)Math.Min(count, 1 << 20));
        for (uint i = 0; i < count; i++)
        {
            string path = r.String();
            long size = r.Int64();
            byte flags = r.Byte();
            uint blocks = r.UInt32();
            if (blocks > r.Remaining / 24)
            {
                throw new InvalidDataException("The build index is damaged (it ends early).");
            }

            var hashes = new BlockHash[blocks];
            for (int b = 0; b < hashes.Length; b++)
            {
                hashes[b] = new BlockHash(r.UInt64(), r.UInt128());
            }

            files.Add(new IndexedFile(path, size, (flags & 1) != 0, hashes));
        }

        if (r.Remaining != 0)
        {
            throw new InvalidDataException("The build index is damaged (extra bytes at the end).");
        }

        try
        {
            var index = new BuildIndex(blockSize, files, launch, arguments);
            index._bytes = data.ToArray();
            return index;
        }
        catch (ArgumentException e)
        {
            throw new InvalidDataException("The build index is damaged: " + e.Message, e);
        }
    }

    private static void WriteUInt32(ArrayBufferWriter<byte> w, uint value)
    {
        BinaryPrimitives.WriteUInt32LittleEndian(w.GetSpan(4), value);
        w.Advance(4);
    }

    private static void WriteString(ArrayBufferWriter<byte> w, string value)
    {
        int length = Encoding.UTF8.GetByteCount(value);
        WriteUInt32(w, (uint)length);
        Encoding.UTF8.GetBytes(value, w.GetSpan(length));
        w.Advance(length);
    }

    /// <summary>Bounds-checked little-endian reads; anything short is "damaged".</summary>
    private ref struct Reader(ReadOnlySpan<byte> data)
    {
        private readonly ReadOnlySpan<byte> _data = data;
        private int _position;

        public readonly int Remaining => _data.Length - _position;

        public ReadOnlySpan<byte> Take(int length)
        {
            if (length < 0 || length > Remaining)
            {
                throw new InvalidDataException("The build index is damaged (it ends early).");
            }

            var span = _data.Slice(_position, length);
            _position += length;
            return span;
        }

        public byte Byte() => Take(1)[0];

        public uint UInt32() => BinaryPrimitives.ReadUInt32LittleEndian(Take(4));

        public long Int64() => BinaryPrimitives.ReadInt64LittleEndian(Take(8));

        public ulong UInt64() => BinaryPrimitives.ReadUInt64LittleEndian(Take(8));

        public UInt128 UInt128() => BinaryPrimitives.ReadUInt128LittleEndian(Take(16));

        public string String()
        {
            uint length = UInt32();
            return Encoding.UTF8.GetString(Take((int)Math.Min(length, int.MaxValue)));
        }
    }
}
