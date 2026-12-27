using System.Net;

namespace AgentSwarm.Cli.Tests;

public sealed class MasterClientTests : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("cli-key").FullName;
    private readonly HttpListener _listener = new();
    private readonly Uri _address;

    public MasterClientTests()
    {
        // A port nobody has: asked of the system, as HttpListener cannot.
        using var probe = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        _address = new Uri($"http://localhost:{((IPEndPoint)probe.LocalEndpoint).Port}/");
        probe.Stop();
        _listener.Prefixes.Add(_address.ToString());
        _listener.Start();
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose()
    {
        _listener.Close();
        Directory.Delete(_folder, recursive: true);
    }

    [Fact]
    public async Task Key_is_sent_and_a_refusal_tells_what_to_do()
    {
        var file = Path.Combine(_folder, "api-key");
        await File.WriteAllTextAsync(file, "right\n", Ct);
        var key = new MasterKey(file);
        Assert.Equal("""{"Authorization":"Bearer right"}""", key.Headers());
        using var master = new MasterClient(_address, key);

        Assert.Empty(await AnswerAsync(master.GetWorkersAsync(Ct)));

        await File.WriteAllTextAsync(file, "wrong", Ct);
        var refused = await Assert.ThrowsAsync<CliException>(() => AnswerAsync(master.GetWorkersAsync(Ct)));
        Assert.Contains("does not take the key", refused.Message, StringComparison.Ordinal);

        File.Delete(file);
        var missing = await Assert.ThrowsAsync<CliException>(() => AnswerAsync(master.GetWorkersAsync(Ct)));
        Assert.Contains("agentswarm master install", missing.Message, StringComparison.Ordinal);
        Assert.Throws<CliException>(key.Headers);
    }

    /// <summary>Answers one request as a master with the key "right" does.</summary>
    private async Task<T> AnswerAsync<T>(Task<T> asked)
    {
        var context = await _listener.GetContextAsync().WaitAsync(Ct);
        context.Response.StatusCode = context.Request.Headers["Authorization"] == "Bearer right" ? 200 : 401;
        context.Response.ContentType = "application/json";
        context.Response.Close("[]"u8.ToArray(), willBlock: true);
        return await asked;
    }
}
