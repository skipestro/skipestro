using AgentSwarm.Contracts;
using AgentSwarm.Master.Scheduling;
using AgentSwarm.Master.Tasks;
using AgentSwarm.Master.Updates;
using AgentSwarm.Master.Workers;
using AgentSwarm.Messaging;
using AgentSwarm.Messaging.Tests;
using AgentSwarm.Tests.Shared;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace AgentSwarm.Master.Tests;

public sealed class WorkerUpdatesTests : IAsyncLifetime
{
    private static readonly DateTimeOffset FailedAt = new(2026, 1, 2, 3, 4, 5, TimeSpan.Zero);

    private readonly ManualClock _clock = new();
    private readonly WorkerRelease _release = new(new Messaging.Releases.ReleaseTrust(null), NullLogger<WorkerRelease>.Instance) { Version = "2.0.0" };
    private TestDatabase _db = null!;
    private WorkerRegistry _registry = null!;
    private Scheduler _scheduler = null!;
    private TaskStore _tasks = null!;
    private WorkerUpdates _updates = null!;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        _db = await TestDatabase.CreateAsync([.. MasterSchema.Migrations]);
        var options = Options.Create(new MasterOptions { Repositories = { ["app"] = new CatalogRepository { Url = "ssh://git@forge/app.git" } } });
        _registry = new WorkerRegistry(_db.Database, options, _clock);
        _tasks = new TaskStore(_db.Database, TimeProvider.System);
        _scheduler = new Scheduler(
            _db.Database, new Outbox("master", TimeProvider.System), new FakeForges([]), options, _clock, NullLogger<Scheduler>.Instance);
        _updates = new WorkerUpdates(_db.Database, _release);
    }

    public async ValueTask DisposeAsync() => await _db.DisposeAsync();

    [Fact]
    public async Task Every_outdated_worker_is_told_to_change_until_it_has()
    {
        await RegisterAsync("w1", "1.0.0");
        await RegisterAsync("w2", "1.0.0");

        Assert.Equal(new UpdateReply("2.0.0"), await AskAsync("w1"));
        Assert.Equal(new UpdateReply("2.0.0"), await AskAsync("w2"));
        Assert.All(await _registry.ListAsync(Ct), w => Assert.Equal(new WorkerUpdateView("2.0.0", false, null), w.Update));

        Assert.Equal(new UpdateReply(null), await AskAsync("w1", "2.0.0+abc"));
        Assert.Null((await _registry.ListAsync(Ct)).Single(w => w.Id == "w1").Update);
    }

    [Fact]
    public async Task Failed_worker_is_not_told_again_until_a_person_asks_and_holds_nobody_back()
    {
        await RegisterAsync("w1", "1.0.0");
        await AskAsync("w1");

        Assert.Equal(new UpdateReply(null), await AskFailedAsync(FailedAt));
        Assert.Equal(new UpdateReply(null), await AskFailedAsync(FailedAt));
        Assert.Equal(new WorkerUpdateView("2.0.0", false, "Broken."), Assert.Single(await _registry.ListAsync(Ct)).Update);
        Assert.Equal(new UpdateReply("2.0.0"), await AskAsync("w2"));

        Assert.True(await _updates.ForceAsync("w1", Ct));

        // The worker still tells of the last failure, which is no news.
        Assert.Equal(new UpdateReply("2.0.0", Now: true), await AskFailedAsync(FailedAt));
        Assert.Equal(new UpdateReply(null), await AskFailedAsync(FailedAt.AddMinutes(1)));
    }

    [Fact]
    public async Task Failure_of_a_past_version_does_not_count_for_the_next()
    {
        await RegisterAsync("w1", "1.0.0");
        await AskFailedAsync(FailedAt);

        _release.Version = "2.1.0";
        await _updates.ForgetOthersAsync(Ct);

        Assert.Equal(new UpdateReply("2.1.0"), await AskFailedAsync(FailedAt));
    }

    [Fact]
    public async Task Worker_told_to_change_is_given_no_tasks()
    {
        await RegisterAsync("w1", "1.0.0");
        await _tasks.CreateAsync("app", "First", "", Ct);
        await AskAsync("w1");
        Assert.Equal(0, await _scheduler.AssignQueuedAsync(Ct));

        // Back at its last version, it works on.
        await AskFailedAsync(FailedAt);
        Assert.Equal(1, await _scheduler.AssignQueuedAsync(Ct));
    }

    [Fact]
    public async Task Worker_is_left_alone_without_a_release_or_with_a_newer_build()
    {
        Assert.Equal(new UpdateReply(null), await AskAsync("w1", "3.0.0"));
        _release.Version = null;
        Assert.Equal(new UpdateReply(null), await AskAsync("w1"));
        Assert.False(await _updates.ForceAsync("w1", Ct));
    }

    private Task<UpdateReply> AskAsync(string worker, string version = "1.0.0+abc") =>
        _updates.AnswerAsync(new UpdateRequest(worker, version), Ct);

    private Task<UpdateReply> AskFailedAsync(DateTimeOffset at) =>
        _updates.AnswerAsync(new UpdateRequest("w1", "1.0.0", "2.0.0", at, "Broken."), Ct);

    private Task<RegisterReply> RegisterAsync(string id, string version) =>
        _registry.RegisterAsync(new RegisterRequest(id, Protocol.Version, ["app"], [new WorkerAgent("claude")], version), Ct);
}
