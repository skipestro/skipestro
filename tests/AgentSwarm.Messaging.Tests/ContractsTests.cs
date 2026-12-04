using AgentSwarm.Contracts;

namespace AgentSwarm.Messaging.Tests;

public class ContractsTests
{
    [Fact]
    public void Envelope_round_trips_with_its_payload()
    {
        var payload = new TaskResult("t1", TaskOutcome.Succeeded, Branch: "agent/t1", CostUsd: 0.42m);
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
        Assert.Equal(payload, copy.PayloadAs<TaskResult>());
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
