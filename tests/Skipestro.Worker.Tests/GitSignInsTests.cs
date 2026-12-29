using Microsoft.Extensions.Options;
using NATS.Client.Core;
using Skipestro.Contracts;
using Skipestro.Messaging.Tests;
using Skipestro.Worker.Workspaces;

namespace Skipestro.Worker.Tests;

/// <summary>What git signs in with where the master has it from the forge.</summary>
internal sealed class FakeSignIns(GitSignIn? signIn = null) : IGitSignIns
{
    public List<(string TaskId, string Repository, string RemoteUrl)> Asked { get; } = [];

    public Task<GitSignIn?> FindAsync(string taskId, string repository, string remoteUrl, CancellationToken cancellationToken)
    {
        Asked.Add((taskId, repository, remoteUrl));
        return Task.FromResult(signIn);
    }
}

[Trait("Needs", "Docker")]
public sealed class GitSignInsTests : IAsyncLifetime
{
    private const string Remote = "https://forge.example/team/app.git";

    private readonly NatsServer _nats = new();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public ValueTask InitializeAsync() => _nats.InitializeAsync();

    public ValueTask DisposeAsync() => _nats.DisposeAsync();

    [Fact]
    public async Task Master_is_asked_each_time_and_its_answer_tells_what_to_do()
    {
        await using var master = _nats.Connect();
        await using var worker = _nats.Connect();
        var signIns = new MasterGitSignIns(worker, Options.Create(new WorkerOptions { Id = "w1" }));

        // For another way than HTTPS the worker has its own key; and nobody is there to answer yet.
        Assert.Null(await signIns.FindAsync("t1", "app", "git@forge.example:team/app.git", Ct));
        await Assert.ThrowsAsync<RemoteUnreachableException>(() => signIns.FindAsync("t1", "app", Remote, Ct));

        var asked = new List<GitSignInRequest>();
        var answers = new Queue<GitSignInReply>(
        [
            new("https://forge.example", "bot", "one"), new("https://forge.example", "bot", "two"), new(), new(Refusal: "not yours"), new(Unavailable: "forge is down"),
        ]);
        await using var requests = await master.SubscribeCoreAsync(Subjects.AllGitSignIns, serializer: NatsRawSerializer<byte[]>.Default, cancellationToken: Ct);
        await master.PingAsync(Ct);
        var answering = Task.Run(
            async () =>
            {
                while (answers.TryDequeue(out var answer))
                {
                    var request = await requests.Msgs.ReadAsync(Ct);
                    asked.Add(ProtocolJson.Deserialize<GitSignInRequest>(request.Data ?? []));
                    await request.ReplyAsync(ProtocolJson.Serialize(answer), serializer: NatsRawSerializer<byte[]>.Default, cancellationToken: Ct);
                }
            },
            Ct);

        Assert.Equal(new GitSignIn("https://forge.example", "bot", "one"), await signIns.FindAsync("t1", "app", Remote, Ct));
        Assert.Equal("two", (await signIns.FindAsync("t1", "app", Remote, Ct))!.Password);
        Assert.Null(await signIns.FindAsync("t1", "app", Remote, Ct));
        var refused = await Assert.ThrowsAsync<InvalidOperationException>(() => signIns.FindAsync("t1", "app", Remote, Ct));
        Assert.Contains("not yours", refused.Message, StringComparison.Ordinal);
        var later = await Assert.ThrowsAsync<RemoteUnreachableException>(() => signIns.FindAsync("t1", "app", Remote, Ct));
        Assert.Contains("forge is down", later.Message, StringComparison.Ordinal);
        await answering;
        Assert.All(asked, r => Assert.Equal(new GitSignInRequest("t1", "app"), r));
    }
}
