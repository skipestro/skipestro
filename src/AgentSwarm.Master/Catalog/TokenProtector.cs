using System.Security.Cryptography;
using System.Text;

namespace AgentSwarm.Master.Catalog;

/// <summary>
/// Encrypts the forges' tokens for the account the master runs as, with Windows' DPAPI: the database can be read by others on
/// the machine, and its backups travel. Elsewhere there is nothing of the kind, and tokens stay in the settings.
/// </summary>
public class TokenProtector
{
    /// <summary>Why a token cannot be kept, or null if it can.</summary>
    public virtual string? Unavailable => OperatingSystem.IsWindows() ? null : "The master can keep tokens on Windows only; elsewhere the token stays in its settings, under Master:Forges.";

    public virtual byte[] Protect(string token) =>
        OperatingSystem.IsWindows()
            ? ProtectedData.Protect(Encoding.UTF8.GetBytes(token), null, DataProtectionScope.CurrentUser)
            : throw new PlatformNotSupportedException(Unavailable);

    /// <summary>The token, or null if this account on this machine cannot read it.</summary>
    public virtual string? Unprotect(byte[] kept)
    {
        if (!OperatingSystem.IsWindows())
        {
            return null;
        }

        try
        {
            return Encoding.UTF8.GetString(ProtectedData.Unprotect(kept, null, DataProtectionScope.CurrentUser));
        }
        catch (CryptographicException)
        {
            return null;
        }
    }
}
