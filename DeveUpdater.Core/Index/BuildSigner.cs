using System.Security.Cryptography;

namespace DeveUpdater.Core.Index;

/// <summary>
/// Signs build indexes on the server and checks them in the downloader, so a downloader only installs builds that
/// come from its own server (ECDSA P-256 with SHA-256, both in .NET itself).
/// </summary>
/// <remarks>
/// <para>The server creates its key on first start and keeps it in its data folder. Every downloader it hands out
/// contains the public half (<see cref="PublicKey"/>). A build index arrives with its signature (64 bytes, r‖s); a
/// downloader that cannot verify it with the key it was built with refuses the build.</para>
/// <para>ECDSA signatures contain a random number, so signing the same index twice gives different signatures. That
/// is why the signature is a separate file and not part of the index: the index (and its fingerprint) stays
/// deterministic.</para>
/// </remarks>
public sealed class BuildSigner : IDisposable
{
    private readonly ECDsa _key;

    private BuildSigner(ECDsa key) => _key = key;

    /// <summary>A new random key.</summary>
    public static BuildSigner Create() => new(ECDsa.Create(ECCurve.NamedCurves.nistP256));

    /// <summary>
    /// The key in <paramref name="path"/> (PKCS#8 PEM). When the file does not exist, a new key is created and saved
    /// there first (readable by the owner only on Linux).
    /// </summary>
    public static BuildSigner LoadOrCreate(string path)
    {
        if (File.Exists(path))
        {
            var key = ECDsa.Create();
            key.ImportFromPem(File.ReadAllText(path));
            return new BuildSigner(key);
        }

        var signer = Create();
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        string temp = path + ".tmp";
        File.WriteAllText(temp, signer._key.ExportPkcs8PrivateKeyPem());
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(temp, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }

        File.Move(temp, path, overwrite: false);
        return signer;
    }

    /// <summary>The public key (SubjectPublicKeyInfo, DER), which downloaders embed.</summary>
    public byte[] PublicKey => _key.ExportSubjectPublicKeyInfo();

    /// <summary>A 64-byte signature of <paramref name="data"/>.</summary>
    public byte[] Sign(ReadOnlySpan<byte> data) => _key.SignData(data, HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation);

    /// <summary>Whether <paramref name="signature"/> is a valid signature of <paramref name="data"/> by the key <paramref name="publicKey"/>.</summary>
    public static bool Verify(ReadOnlySpan<byte> publicKey, ReadOnlySpan<byte> data, ReadOnlySpan<byte> signature)
    {
        try
        {
            using var key = ECDsa.Create();
            key.ImportSubjectPublicKeyInfo(publicKey, out _);
            return key.VerifyData(data, signature, HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
        }
        catch (CryptographicException)
        {
            return false;
        }
    }

    public void Dispose() => _key.Dispose();
}
