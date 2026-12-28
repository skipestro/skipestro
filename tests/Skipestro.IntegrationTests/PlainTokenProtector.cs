using System.Text;
using Skipestro.Master.Catalog;

namespace Skipestro.IntegrationTests;

/// <summary>Keeps tokens as they are: Windows denies DPAPI to an agent on a worker, whose user came by SSH with a key.</summary>
internal sealed class PlainTokenProtector : TokenProtector
{
    public override string? Unavailable => null;

    public override byte[] Protect(string token) => Encoding.UTF8.GetBytes(token);

    public override string? Unprotect(byte[] kept) => Encoding.UTF8.GetString(kept);
}
