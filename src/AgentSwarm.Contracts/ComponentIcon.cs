using System.Security.Cryptography;
using System.Text;
using System.Xml;

namespace AgentSwarm.Contracts;

/// <summary>A component's icon, an SVG in its folder that lists of workers show it by.</summary>
public static class ComponentIcon
{
    public const string FileName = "icon.svg";

    /// <summary>The longest an icon may be, in bytes.</summary>
    public const int MaxSize = 32 * 1024;

    /// <summary>What an icon is known by.</summary>
    public static string Hash(string svg) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(svg)));

    /// <summary>What is wrong with an icon; null if nothing is.</summary>
    public static string? Problem(string svg)
    {
        if (Encoding.UTF8.GetByteCount(svg) > MaxSize)
        {
            return $"it is larger than {MaxSize / 1024} KB";
        }

        try
        {
            using var reader = XmlReader.Create(new StringReader(svg), new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit });
            reader.MoveToContent();
            if (reader is not { LocalName: "svg", NamespaceURI: "http://www.w3.org/2000/svg" })
            {
                return "it is no SVG";
            }

            while (reader.Read())
            {
                // To its end, as a file cut short is none either.
            }

            return null;
        }
        catch (XmlException ex)
        {
            return $"it is no SVG: {ex.Message}";
        }
    }
}
