using AgentSwarm.Contracts;

namespace AgentSwarm.Messaging.Tests;

public class ContractsTests
{
    [Fact]
    public void Envelope_round_trips_with_its_payload()
    {
        var payload = new TaskResult("t1", TaskOutcome.Succeeded, [new RepositoryChange("app", "agent/t1", "abc123")]);
        var envelope = new Envelope(
            Guid.NewGuid(),
            "worker-a",
            "t1",
            3,
            MessageTypes.TaskResult,
            Protocol.Version,
            DateTimeOffset.UtcNow,
            ProtocolJson.ToElement(payload));

        var copy = ProtocolJson.Deserialize<Envelope>(ProtocolJson.Serialize(envelope));

        Assert.Equal(envelope.MessageId, copy.MessageId);
        Assert.Equal(3, copy.Seq);
        // Records compare lists by reference, so the changes are compared on their own.
        var result = copy.PayloadAs<TaskResult>();
        Assert.Equal(payload with { Changes = null }, result with { Changes = null });
        Assert.Equal(payload.Changes, result.Changes);
    }

    [Fact]
    public void Enums_are_written_as_snake_case_strings()
    {
        var json = System.Text.Encoding.UTF8.GetString(
            ProtocolJson.Serialize(new TaskProgress("t1", ProgressKind.SessionStarted)));

        Assert.Contains("\"kind\":\"session_started\"", json, StringComparison.Ordinal);
    }

    [Fact]
    public void Event_subjects_start_with_the_worker_id()
    {
        Assert.Equal("swarm.evt.worker-a.t1", Subjects.TaskEvents("worker-a", "t1"));
        Assert.Equal("swarm.worker.worker-a.cmd", Subjects.WorkerCommands("worker-a"));
    }

    [Fact]
    public void Subjects_a_worker_writes_to_name_it()
    {
        Assert.Equal("worker-a", Subjects.EventSender(Subjects.TaskEvents("worker-a", "t1")));
        Assert.Equal("worker-a", Subjects.RequestSender(Subjects.Registration("worker-a")));
        Assert.Equal("worker-a", Subjects.RequestSender(Subjects.Check("worker-a")));
        Assert.Null(Subjects.EventSender("swarm.evt.worker-a.t1.more"));
        Assert.Null(Subjects.EventSender(Subjects.Registration("worker-a")));
        Assert.Null(Subjects.RequestSender("swarm.master.register"));
    }

    [Fact]
    public void Heartbeat_subject_names_its_worker()
    {
        Assert.Equal("swarm.worker.worker-a.hb", Subjects.WorkerHeartbeat("worker-a"));
        Assert.Equal("worker-a", Subjects.HeartbeatSender(Subjects.WorkerHeartbeat("worker-a")));
        Assert.Null(Subjects.HeartbeatSender(Subjects.WorkerCommands("worker-a")));
        Assert.Null(Subjects.HeartbeatSender("swarm.worker.a.b.hb"));
    }

    [Theory]
    [InlineData("a.b")]
    [InlineData("a b")]
    [InlineData("*")]
    [InlineData(">")]
    [InlineData("")]
    public void Ids_that_would_break_a_subject_are_rejected(string id)
    {
        Assert.False(Subjects.IsValidToken(id));
        Assert.Throws<ArgumentException>(() => Subjects.WorkerCommands(id));
    }
}
