using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;

namespace AgentSwarm.Cli.Components;

/// <summary>
/// The keys components are signed with and trusted by, in the person's folder. NATS asks nobody who they are, and every
/// worker's machine reaches it, so nothing but the signature tells a component from what an agent put there.
/// </summary>
internal sealed class ComponentKeys(string folder)
{
    private string PrivateKey => Path.Combine(folder, "component-key.pem");

    private string Trusted => Path.Combine(folder, "component-keys");

    /// <summary>Signs with the person's own key, which is made, and trusted, when first needed.</summary>
    /// <param name="made">Called with the key's file if it was made.</param>
    public byte[] Sign(byte[] content, Action<string> made)
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        if (File.Exists(PrivateKey))
        {
            key.ImportFromPem(File.ReadAllText(PrivateKey));
        }
        else
        {
            Directory.CreateDirectory(folder);
            WritePrivate(PrivateKey, key.ExportPkcs8PrivateKeyPem());
            made(PrivateKey);
        }

        Directory.CreateDirectory(Trusted);
        File.WriteAllText(Path.Combine(Trusted, "own.pub.pem"), key.ExportSubjectPublicKeyInfoPem());
        return key.SignData(content, HashAlgorithmName.SHA256);
    }

    /// <summary>Whether one of the trusted keys made the signature.</summary>
    public bool Verify(byte[] content, byte[] signature)
    {
        if (!Directory.Exists(Trusted))
        {
            return false;
        }

        foreach (var file in Directory.GetFiles(Trusted, "*.pem"))
        {
            using var key = Read(file);
            if (key.VerifyData(content, signature, HashAlgorithmName.SHA256))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>Trusts the public key in a file from now on, and returns where it is kept.</summary>
    public string Trust(string file)
    {
        if (!File.Exists(file))
        {
            throw new CliException($"There is no file {file}.");
        }

        // Written anew, so that a private key given by mistake leaves only its public half here.
        using var key = Read(file);
        var publicKey = key.ExportSubjectPublicKeyInfo();
        Directory.CreateDirectory(Trusted);
        var target = Path.Combine(Trusted, $"{Convert.ToHexStringLower(SHA256.HashData(publicKey))[..16]}.pub.pem");
        File.WriteAllText(target, key.ExportSubjectPublicKeyInfoPem());
        return target;
    }

    private static ECDsa Read(string file)
    {
        var key = ECDsa.Create();
        try
        {
            key.ImportFromPem(File.ReadAllText(file));
            return key;
        }
        catch (Exception ex) when (ex is ArgumentException or CryptographicException)
        {
            key.Dispose();
            throw new CliException($"{file} holds no ECDSA key: {ex.Message}");
        }
    }

    /// <summary>Writes a file nobody but this user can read, closed to others before anything is in it.</summary>
    private static void WritePrivate(string path, string text)
    {
        using var file = OperatingSystem.IsWindows()
            ? CreateForWindows(path)
            : new FileStream(path, new FileStreamOptions
            {
                Mode = FileMode.CreateNew,
                Access = FileAccess.Write,
                UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite,
            });
        using var writer = new StreamWriter(file);
        writer.Write(text);
    }

    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    private static FileStream CreateForWindows(string path)
    {
        using var user = WindowsIdentity.GetCurrent();
        var security = new FileSecurity();
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        security.AddAccessRule(new FileSystemAccessRule(user.User!, FileSystemRights.FullControl, AccessControlType.Allow));
        return new FileInfo(path).Create(FileMode.CreateNew, FileSystemRights.FullControl, FileShare.None, 4096, FileOptions.None, security);
    }
}
