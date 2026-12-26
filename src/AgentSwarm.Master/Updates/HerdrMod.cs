using System.Security.Cryptography;
using System.Text;

namespace AgentSwarm.Master.Updates;

/// <summary>
/// The mod of the Herdr app as it was when this master was built. It is installed by hand, so the overview compares its own
/// revision with this one; a version would differ after every update, whether or not the mod changed.
/// </summary>
internal static class HerdrMod
{
    private const string Prefix = "herdr-mod/";

    /// <summary>A hash of the mod's files, made as deploy/install-herdr-mod.ps1 makes it.</summary>
    public static string Revision { get; } = Hash();

    private static string Hash()
    {
        var assembly = typeof(HerdrMod).Assembly;
        var all = new StringBuilder();
        foreach (var name in assembly.GetManifestResourceNames().Where(n => n.StartsWith(Prefix, StringComparison.Ordinal)).Order(StringComparer.Ordinal))
        {
            using var reader = new StreamReader(assembly.GetManifestResourceStream(name)!);
            all.Append(name[Prefix.Length..]).Append('\n').Append(reader.ReadToEnd().ReplaceLineEndings("\n")).Append('\n');
        }

        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(all.ToString())))[..12];
    }
}
