using System.Security.Cryptography;
using System.Text;

namespace AgentSwarm.HerdrMods;

/// <summary>
/// The mod of the Herdr app as it was when this program was built. The overview compares the revision of the installed one with
/// the master's; a version would differ after every update, whether or not the mod changed.
/// </summary>
internal static class HerdrMod
{
    private const string Prefix = "herdr-mod/";

    /// <summary>The mod's files by their names, in the order of these.</summary>
    public static IReadOnlyList<KeyValuePair<string, string>> Files { get; } = Read();

    /// <summary>A hash of the files, whatever ends their lines.</summary>
    public static string Revision { get; } = Hash();

    private static List<KeyValuePair<string, string>> Read()
    {
        var assembly = typeof(HerdrMod).Assembly;
        var files = new List<KeyValuePair<string, string>>();
        foreach (var name in assembly.GetManifestResourceNames().Where(n => n.StartsWith(Prefix, StringComparison.Ordinal)).Order(StringComparer.Ordinal))
        {
            using var reader = new StreamReader(assembly.GetManifestResourceStream(name)!);
            files.Add(new(name[Prefix.Length..], reader.ReadToEnd().ReplaceLineEndings("\n")));
        }

        return files;
    }

    private static string Hash()
    {
        var all = string.Concat(Files.Select(f => $"{f.Key}\n{f.Value}\n"));
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(all)))[..12];
    }
}
