using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using AgentSwarm.Messaging.Releases;

namespace AgentSwarm.Tests.Shared;

/// <summary>A signed release of a worker that consists of one text file, or of the files of a folder.</summary>
internal sealed class TestRelease : IDisposable
{
    private readonly ECDsa _key = ECDsa.Create(ECCurve.NamedCurves.nistP256);

    public TestRelease(string version, string? program = null)
    {
        Trust = new ReleaseTrust(_key.ExportSubjectPublicKeyInfoPem());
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

        var content = File.ReadAllBytes(path);
        Manifest = JsonSerializer.SerializeToUtf8Bytes(
            new ReleaseManifest(version, [new ReleaseFile(ReleaseManifest.Worker, Convert.ToHexString(SHA256.HashData(content)), content.Length)]),
            JsonSerializerOptions.Web);
        Signature = Convert.ToBase64String(_key.SignData(Manifest, HashAlgorithmName.SHA256));
        File.WriteAllBytes(Path.Combine(Folder, ReleaseManifest.FileName), Manifest);
        File.WriteAllText(Path.Combine(Folder, ReleaseManifest.SignatureName), Signature);
    }

    public static IReadOnlyList<string> Files { get; } = [ReleaseManifest.Worker, ReleaseManifest.SignatureName, ReleaseManifest.FileName];

    public string Folder { get; } = Path.Combine(Path.GetTempPath(), $"agentswarm-release-{Guid.NewGuid():N}");

    public ReleaseTrust Trust { get; }

    public byte[] Manifest { get; }

    public string Signature { get; }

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
