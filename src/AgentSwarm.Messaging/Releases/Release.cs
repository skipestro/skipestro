using System.Security.Cryptography;
using System.Text.Json;

namespace AgentSwarm.Messaging.Releases;

/// <summary>A file of a release: its name, its SHA-256 in hexadecimal and its size.</summary>
public sealed record ReleaseFile(string Name, string Sha256, long Size);

/// <summary>What a release consists of, as <c>manifest.json</c> says; deploy/publish.ps1 writes and signs it.</summary>
public sealed record ReleaseManifest(string Version, IReadOnlyList<ReleaseFile> Files)
{
    public const string FileName = "manifest.json";
    public const string SignatureName = "manifest.json.sig";

    /// <summary>The worker's build, in the release that comes with a master.</summary>
    public const string Worker = "worker.zip";

    /// <summary>The master's build with that release in it, the command's and the updater's, in a release of the whole.</summary>
    public const string Master = "master.zip";
    public const string Cli = "cli.zip";
    public const string Updater = "AgentSwarm.Updater.exe";

    public ReleaseFile? Find(string name) => Files.FirstOrDefault(f => f.Name == name);
}

/// <summary>A release that is not what it claims to be, or is damaged.</summary>
public sealed class ReleaseException(string message) : Exception(message);

/// <summary>
/// Whose releases a node installs: those signed with the private half of the key built into it. Neither NATS nor the
/// master's API asks anybody who they are, so nothing else tells a release from any other program.
/// </summary>
public sealed class ReleaseTrust(string? publicKey)
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    /// <summary>The key of this build; a build without one installs nothing.</summary>
    public static ReleaseTrust BuiltIn { get; } = new(ReadKey());

    public bool HasKey => publicKey is not null;

    /// <summary>Reads a manifest whose signature holds.</summary>
    /// <param name="signature">ECDSA on P-256 over the manifest's SHA-256, as Base64.</param>
    /// <exception cref="ReleaseException">It is not signed with the key, or makes no sense.</exception>
    public ReleaseManifest Read(byte[] manifest, string signature)
    {
        if (publicKey is null)
        {
            throw new ReleaseException("This build knows no key to check releases with.");
        }

        using var key = ECDsa.Create();
        key.ImportFromPem(publicKey);
        Span<byte> bytes = stackalloc byte[128];
        if (!Convert.TryFromBase64String(signature.Trim(), bytes, out var length)
            || !key.VerifyData(manifest, bytes[..length], HashAlgorithmName.SHA256))
        {
            throw new ReleaseException("The release is not signed with the key this build trusts.");
        }

        var read = JsonSerializer.Deserialize<ReleaseManifest>(manifest, Json);
        return read is { Files: not null } && SemVersion.TryParse(read.Version, out _)
            ? read
            : throw new ReleaseException("The release's manifest names no version or files.");
    }

    /// <summary>Compares a file with what the manifest says of it.</summary>
    public static async Task CheckAsync(ReleaseFile expected, string path, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(expected);
        await using var file = File.OpenRead(path);
        if (file.Length != expected.Size
            || !Convert.ToHexString(await SHA256.HashDataAsync(file, cancellationToken)).Equals(expected.Sha256, StringComparison.OrdinalIgnoreCase))
        {
            throw new ReleaseException($"{expected.Name} is not the file its release was signed with.");
        }
    }

    private static string? ReadKey()
    {
        using var resource = typeof(ReleaseTrust).Assembly.GetManifestResourceStream("release-key.pub.pem");
        if (resource is null)
        {
            return null;
        }

        using var reader = new StreamReader(resource);
        return reader.ReadToEnd();
    }
}
