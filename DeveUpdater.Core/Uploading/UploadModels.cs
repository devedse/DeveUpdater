namespace DeveUpdater.Core.Uploading;

/// <summary>What an uploader needs to know before it hashes a build: <c>GET /api/admin/info</c>.</summary>
public sealed record ServerInfo
{
    public required string Version { get; init; }

    /// <summary>The block size the server uses; the uploader hashes the build with it.</summary>
    public int BlockSize { get; init; }
}

/// <summary>Where an upload is.</summary>
public enum UploadState
{
    /// <summary>Waiting for the blocks the server does not have.</summary>
    Receiving,

    /// <summary>All blocks are there; the server is putting the build together and publishing it.</summary>
    Finishing,

    /// <summary>The new build is live.</summary>
    Published,

    /// <summary>Something went wrong (see <see cref="UploadStatus.Message"/>); start the upload again to resume.</summary>
    Failed,
}

/// <summary>A run of blocks of one file that the server still needs.</summary>
/// <param name="File">The file's number in the upload (stable for the whole upload).</param>
public sealed record UploadRange(int File, string Path, int First, int Count);

/// <summary>An upload as the server sees it (the answer to starting it, and to asking how it is going).</summary>
public sealed record UploadStatus
{
    public required string Id { get; init; }

    public UploadState State { get; init; }

    /// <summary>Size of the whole new build.</summary>
    public long BuildBytes { get; init; }

    /// <summary>Bytes the server did not have and needs from the uploader.</summary>
    public long NeededBytes { get; init; }

    public long ReceivedBytes { get; init; }

    /// <summary>Bytes of the new build the server takes from the build it already has.</summary>
    public long ReusedBytes { get; init; }

    /// <summary>Progress of putting the build together while <see cref="UploadState.Finishing"/>.</summary>
    public long FinishDone { get; init; }

    public long FinishTotal { get; init; }

    /// <summary>The build id once it is published.</summary>
    public string? Fingerprint { get; init; }

    /// <summary>The blocks still needed, as runs of at most a few MB (empty when everything is there).</summary>
    public List<UploadRange> Missing { get; init; } = [];

    /// <summary>What is happening or what went wrong, in words.</summary>
    public string? Message { get; init; }
}

/// <summary>
/// What an upload would do, without doing it (<c>deveupdater upload --dry-run</c>): every file of the new build with
/// what changes and how much would be sent. Nothing is changed on the server.
/// </summary>
public sealed record UploadPreview
{
    public required string App { get; init; }

    /// <summary>Whether the app has a build already (otherwise the upload would create it).</summary>
    public bool AppExists { get; init; }

    public string? CurrentFingerprint { get; init; }

    /// <summary>
    /// When this system has no build yet: the system whose build the upload is compared with instead ("Default",
    /// "Windows", …), so that what they share is not sent.
    /// </summary>
    public string? ComparedWith { get; init; }

    /// <summary>The upload would change nothing: the build is identical to the current one.</summary>
    public bool Identical { get; init; }

    public long BuildBytes { get; init; }

    /// <summary>Bytes that would be sent (before compression).</summary>
    public long NeededBytes { get; init; }

    /// <summary>Bytes the server would take from what it already has.</summary>
    public long ReusedBytes { get; init; }

    /// <summary>The program the downloaders would start, or null when it cannot tell (see <see cref="LaunchProblem"/>).</summary>
    public string? Launch { get; init; }

    public string? LaunchProblem { get; init; }

    public List<FileDifference> Files { get; init; } = [];
}
