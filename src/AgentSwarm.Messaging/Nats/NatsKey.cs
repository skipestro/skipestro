using NATS.Client.Core;
using NATS.NKeys;

namespace AgentSwarm.Messaging.Nats;

/// <summary>
/// The key a node shows NATS, in a file on its own machine. The private half never leaves it; the public one lies beside it as
/// <c>.pub</c>, for whoever is to let the node in.
/// </summary>
public sealed record NatsKey(string Seed, string PublicKey)
{
    /// <summary>The key in the file, which is made if there is none. It takes on the rights of its folder.</summary>
    public static NatsKey Load(string path)
    {
        if (!File.Exists(path))
        {
            Create(path);
        }

        var seed = File.ReadAllText(path).Trim();
        string publicKey;
        try
        {
            using var pair = KeyPair.FromSeed(seed);
            publicKey = pair.GetPublicKey();
        }
        catch (Exception ex) when (ex is NKeysException or ArgumentException or FormatException)
        {
            throw new InvalidOperationException($"{path} holds no key for NATS. Remove it, and another is made, which has to be let in anew.", ex);
        }

        var publicPath = path + ".pub";
        if (!File.Exists(publicPath) || File.ReadAllText(publicPath) != publicKey)
        {
            File.WriteAllText(publicPath, publicKey);
        }

        return new NatsKey(seed, publicKey);
    }

    /// <summary>Whether this is the public half of a key a node could have.</summary>
    public static bool IsPublic(string? key)
    {
        try
        {
            return key is not null && KeyPair.IsValidPublicKey(PrefixByte.User, key);
        }
        catch (Exception ex) when (ex is NKeysException or ArgumentException)
        {
            return false;
        }
    }

    /// <summary>
    /// Connects with this key. A server that asks for none is content with it, and one that does not know it yet is asked again:
    /// it may be let in at any time.
    /// </summary>
    public NatsOpts SignIn(NatsOpts options)
    {
        ArgumentNullException.ThrowIfNull(options);
        return options with { AuthOpts = new NatsAuthOpts { NKey = PublicKey, Seed = Seed }, IgnoreAuthErrorAbort = true };
    }

    private static void Create(string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        using var pair = KeyPair.CreatePair(PrefixByte.User);

        // Neither half a key nor one of two made at the same time may be left behind.
        var unfinished = $"{path}.{Guid.NewGuid():N}.new";
        File.WriteAllText(unfinished, pair.GetSeed());
        try
        {
            File.Move(unfinished, path);
        }
        catch (IOException) when (File.Exists(path))
        {
            File.Delete(unfinished);
        }
    }
}
