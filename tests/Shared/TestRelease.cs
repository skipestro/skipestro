using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using AgentSwarm.Messaging.Releases;

namespace AgentSwarm.Tests.Shared;

/// <summary>A signed release: by default of a worker that consists of one text file, or of the files of a folder.</summary>
internal sealed class TestRelease : IDisposable
{
    private readonly ECDsa _key = ECDsa.Create(ECCurve.NamedCurves.nistP256);

    /// <param name="files">The files of the release, by name.</param>
    public TestRelease(string version, IReadOnlyDictionary<string, byte[]> files)
    {
        Directory.CreateDirectory(Folder);
        foreach (var (name, content) in files)
        {
            File.WriteAllBytes(Path.Combine(Folder, name), content);
        }

        (Trust, Manifest, Signature) = Sign(version, files.Keys);
    }

    public TestRelease(string version, string? program = null)
    {
        Directory.CreateDirectory(Folder);
        var path = Path.Combine(Folder, ReleaseManifest.Worker);
        if (program is not null)
        {
            ZipFile.CreateFromDirectory(program, path, CompressionLevel.NoCompression, includeBaseDirectory: false);
        }
        else
        {
            using var archive = ZipFile.Open(path, ZipArchiveMode.Create);
            using var writer = new StreamWriter(archive.CreateEntry("program.txt").Open());
            writer.Write(version);
        }

        (Trust, Manifest, Signature) = Sign(version, [ReleaseManifest.Worker]);
    }

    public static IReadOnlyList<string> Files { get; } = [ReleaseManifest.Worker, ReleaseManifest.SignatureName, ReleaseManifest.FileName];

    public string Folder { get; } = Path.Combine(Path.GetTempPath(), $"agentswarm-release-{Guid.NewGuid():N}");

    public ReleaseTrust Trust { get; }

    public byte[] Manifest { get; }

    public string Signature { get; }

    private (ReleaseTrust Trust, byte[] Manifest, string Signature) Sign(string version, IEnumerable<string> names)
    {
        var files = names.Select(name =>
        {
            var content = File.ReadAllBytes(Path.Combine(Folder, name));
            return new ReleaseFile(name, Convert.ToHexString(SHA256.HashData(content)), content.Length);
        });
        var manifest = JsonSerializer.SerializeToUtf8Bytes(new ReleaseManifest(version, [.. files]), JsonSerializerOptions.Web);
        var signature = Convert.ToBase64String(_key.SignData(manifest, HashAlgorithmName.SHA256));
        File.WriteAllBytes(Path.Combine(Folder, ReleaseManifest.FileName), manifest);
        File.WriteAllText(Path.Combine(Folder, ReleaseManifest.SignatureName), signature);
        return (new ReleaseTrust(_key.ExportSubjectPublicKeyInfoPem()), manifest, signature);
    }

    /// <summary>Changes the worker after the release was signed.</summary>
    public void Tamper()
    {
        using var file = File.OpenWrite(Path.Combine(Folder, ReleaseManifest.Worker));
        file.WriteByte(0);
    }

    public void Dispose()
    {
        _key.Dispose();
        Directory.Delete(Folder, recursive: true);
    }
}
