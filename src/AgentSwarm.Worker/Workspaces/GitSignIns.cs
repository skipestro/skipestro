using AgentSwarm.Contracts;
using Microsoft.Extensions.Options;
using NATS.Client.Core;

namespace AgentSwarm.Worker.Workspaces;

/// <summary>A user name and a password for git at the addresses under <paramref name="Site"/>.</summary>
public sealed record GitSignIn(string Site, string UserName, string Password)
{
    /// <summary>Without the password, so that it gets into no log.</summary>
    public override string ToString() => $"{UserName} at {Site}";
}

/// <summary>Knows what git signs in with where it is not the worker's own SSH key.</summary>
public interface IGitSignIns
{
    /// <summary>What to sign in with for the next command, or null to go by what the worker has. It is not to be kept.</summary>
    /// <exception cref="RemoteUnreachableException">There is none for now.</exception>
    Task<GitSignIn?> FindAsync(string taskId, string repository, string remoteUrl, CancellationToken cancellationToken);
}

/// <summary>Asks the master, for remotes reached by HTTPS.</summary>
public sealed class MasterGitSignIns(INatsConnection nats, IOptions<WorkerOptions> options) : IGitSignIns
{
    // The master asks the forge meanwhile.
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(30);

    public async Task<GitSignIn?> FindAsync(string taskId, string repository, string remoteUrl, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(remoteUrl);
        if (!remoteUrl.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        GitSignInReply reply;
        try
        {
            var answer = await nats.RequestAsync(
                Subjects.GitSignIn(options.Value.Id),
                ProtocolJson.Serialize(new GitSignInRequest(taskId, repository)),
                requestSerializer: NatsRawSerializer<byte[]>.Default,
                replySerializer: NatsRawSerializer<byte[]>.Default,
                replyOpts: new NatsSubOpts { Timeout = Timeout },
                cancellationToken: cancellationToken);
            reply = ProtocolJson.Deserialize<GitSignInReply>(answer.Data ?? []);
        }
        catch (NatsException ex)
        {
            throw new RemoteUnreachableException($"The master was asked for a token and did not answer ({ex.GetBaseException().Message}).");
        }

        return reply switch
        {
            { Refusal: { } refusal } => throw new InvalidOperationException($"The master gives no token for '{repository}': {refusal}"),
            { Unavailable: { } reason } => throw new RemoteUnreachableException($"The master has no token for '{repository}' now: {reason}"),
            { Site: { } site, UserName: { } user, Password: { } password } => new GitSignIn(site, user, password),
            _ => null,
        };
    }
}
