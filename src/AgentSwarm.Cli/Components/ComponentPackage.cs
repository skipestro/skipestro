using System.IO.Compression;
using System.Security.Cryptography;
using AgentSwarm.Contracts;

namespace AgentSwarm.Cli.Components;

/// <summary>A component's folder as one file, ready to be published.</summary>
internal sealed record ComponentPackage(PublishedComponent Component, byte[] Content)
{
    /// <summary>What an administrator has to run on a machine before the component can be installed there.</summary>
    public const string PrepareScript = "install-admin.ps1";

    /// <summary>Written beside the component's files on a worker, so a component cannot bring them.</summary>
    private static readonly string[] Reserved = ["parameters.json", "installed.json", "settings.json"];

    // The same for the same files, so that a package's hash tells whether anything changed.
    private static readonly DateTimeOffset NoTime = new(2000, 1, 1, 0, 0, 0, TimeSpan.Zero);

    /// <summary>Reads the components in a folder, each in a folder of its own; others, such as <c>.git</c>, are left out.</summary>
    public static IReadOnlyList<ComponentPackage> ReadAll(string folder)
    {
        if (!Directory.Exists(folder))
        {
            throw new CliException($"There is no folder {folder}.");
        }

        var packages = Directory.GetDirectories(folder)
            .Where(f => File.Exists(Path.Combine(f, ComponentDefinition.FileName)))
            .Order(StringComparer.Ordinal)
            .Select(Read)
            .ToList();
        return packages.Count > 0
            ? packages
            : throw new CliException($"{folder} holds no components: each is a folder with a {ComponentDefinition.FileName}.");
    }

    private static ComponentPackage Read(string folder)
    {
        var name = Path.GetFileName(folder);
        if (!ComponentName.IsValid(name))
        {
            throw new CliException($"'{name}' cannot be the name of a component; use lower-case letters, digits, '.', '_' and '-'.");
        }

        var definition = ComponentJson.ReadDefinition(name, File.ReadAllText(Path.Combine(folder, ComponentDefinition.FileName)));
        var files = Directory.GetFiles(folder, "*", SearchOption.AllDirectories)
            .Select(f => (Path: f, Name: Path.GetRelativePath(folder, f).Replace('\\', '/')))
            .OrderBy(f => f.Name, StringComparer.Ordinal)
            .ToList();
        if (files.Select(f => f.Name).FirstOrDefault(f => Reserved.Contains(f, StringComparer.OrdinalIgnoreCase)) is { } taken)
        {
            throw new CliException($"'{name}' has a file {taken}, which a worker writes itself.");
        }

        if (files.Any(f => f.Name == ComponentIcon.FileName)
            && ComponentIcon.Problem(File.ReadAllText(Path.Combine(folder, ComponentIcon.FileName))) is { } problem)
        {
            throw new CliException($"The {ComponentIcon.FileName} of '{name}' cannot be used: {problem}.");
        }

        using var content = new MemoryStream();
        using (var zip = new ZipArchive(content, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (var file in files)
            {
                // Not compressed, as another version of the compressor would change the hash.
                var entry = zip.CreateEntry(file.Name, CompressionLevel.NoCompression);
                entry.LastWriteTime = NoTime;
                using var target = entry.Open();
                target.Write(File.ReadAllBytes(file.Path));
            }
        }

        var bytes = content.ToArray();
        return new ComponentPackage(
            new PublishedComponent(name, Hash(bytes), definition, files.Any(f => f.Name == PrepareScript)),
            bytes);
    }

    public static string Hash(byte[] content) => Convert.ToHexStringLower(SHA256.HashData(content));
}
