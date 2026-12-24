using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Options;

namespace AgentSwarm.Worker.Agents.Hc;

/// <summary>herdr-core refused a call or could not be reached; <see cref="Kind"/> is its own word for why.</summary>
public sealed class HcException(string message, string? kind = null, Exception? inner = null) : Exception(message, inner)
{
    public const string NotFound = "not_found";

    public string? Kind { get; } = kind;
}

/// <summary>What the worker needs to know of a terminal.</summary>
internal sealed record HcTerminal(string Address, bool Live, int? ExitCode, string? Reason);

/// <summary>
/// Talks to herdr-core on this machine: JSON-RPC, one message per line, over the stdin and stdout of
/// <c>hc connect</c>, which starts the core if none runs. The connection is opened when first needed and again
/// after it broke; the call it broke in is not repeated, since it may have taken effect.
/// </summary>
internal sealed class HcClient(IOptions<HcOptions> options, ILogger<HcClient> logger) : IAsyncDisposable
{
    private static readonly TimeSpan CallTimeout = TimeSpan.FromSeconds(30);

    private readonly SemaphoreSlim _gate = new(1, 1);
    private Process? _process;
    private long _lastId;

    /// <summary>Starts a program in a new terminal and returns the terminal's address.</summary>
    public async Task<string> RunAsync(
        IReadOnlyList<string> command,
        string workingDirectory,
        IReadOnlyDictionary<string, string> environment,
        IReadOnlyDictionary<string, string> labels,
        CancellationToken cancellationToken)
    {
        var result = await CallAsync(
            "terminal.run",
            new { argv = command, cwd = workingDirectory, env = environment, labels, no_parent = true, no_notify = true },
            cancellationToken);
        return (string?)result?["address"] ?? throw new HcException("herdr-core started a terminal without an address.");
    }

    public async Task<HcTerminal> GetAsync(string terminal, CancellationToken cancellationToken) =>
        ToTerminal((await CallAsync("terminal.get", new { terminal }, cancellationToken))!);

    /// <summary>The live terminals that carry a label.</summary>
    public async Task<IReadOnlyList<HcTerminal>> ListAsync(string label, string value, CancellationToken cancellationToken)
    {
        var result = await CallAsync("terminal.list", new { }, cancellationToken);
        return (result?["terminals"]?.AsArray() ?? [])
            .Where(t => (string?)t!["labels"]?[label] == value)
            .Select(t => ToTerminal(t!))
            .Where(t => t.Live)
            .ToList();
    }

    /// <summary>What the terminal's screen shows now.</summary>
    public async Task<string> ReadScreenAsync(string terminal, CancellationToken cancellationToken) =>
        (string?)(await CallAsync("terminal.read", new { terminal, lines = 0 }, cancellationToken))?["text"] ?? "";

    /// <summary>Ends the terminal's program and removes the terminal; does nothing for one that is gone.</summary>
    public async Task CloseAsync(string terminal, CancellationToken cancellationToken)
    {
        foreach (var method in new[] { "terminal.kill", "terminal.rm" })
        {
            try
            {
                await CallAsync(method, new { terminal }, cancellationToken);
            }
            catch (HcException ex) when (ex.Kind is HcException.NotFound or "finished")
            {
                // Closed by a person, or ended on its own.
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        await _gate.WaitAsync();
        Disconnect();
        _gate.Dispose();
    }

    private static HcTerminal ToTerminal(JsonNode terminal) => new(
        (string)terminal["address"]!,
        (string?)terminal["state"] == "live",
        (int?)terminal["exit_code"],
        (string?)terminal["reason"]);

    private async Task<JsonNode?> CallAsync(string method, object parameters, CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(CallTimeout);
            try
            {
                return await ExchangeAsync(method, parameters, timeout.Token);
            }
            catch (Exception ex) when (ex is not HcException)
            {
                // The answer may still come, and would be taken for the next call's.
                Disconnect();
                cancellationToken.ThrowIfCancellationRequested();
                throw new HcException($"herdr-core did not answer {method}: {ex.Message}", inner: ex);
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task<JsonNode?> ExchangeAsync(string method, object parameters, CancellationToken cancellationToken)
    {
        if (_process is null or { HasExited: true })
        {
            Disconnect();
            _process = Connect();
        }

        var id = ++_lastId;
        var request = JsonSerializer.Serialize(new { jsonrpc = "2.0", id, method, @params = parameters });
        await _process.StandardInput.WriteLineAsync(request.AsMemory(), cancellationToken);
        await _process.StandardInput.FlushAsync(cancellationToken);

        while (await _process.StandardOutput.ReadLineAsync(cancellationToken) is { } line)
        {
            var message = JsonNode.Parse(line);
            if ((long?)message?["id"] != id)
            {
                continue;
            }

            return message["error"] is { } error
                ? throw new HcException($"herdr-core refused {method}: {(string?)error["message"]}", (string?)error["data"]?["kind"])
                : message["result"];
        }

        throw new IOException("the connection was closed");
    }

    private Process Connect()
    {
        var settings = options.Value;
        var start = new ProcessStartInfo(settings.Command)
        {
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            StandardInputEncoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false),
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        foreach (var argument in settings.Arguments)
        {
            start.ArgumentList.Add(argument);
        }

        start.ArgumentList.Add("connect");
        var process = Process.Start(start) ?? throw new InvalidOperationException($"could not start '{settings.Command}'");
        process.ErrorDataReceived += (_, line) =>
        {
            if (!string.IsNullOrWhiteSpace(line.Data))
            {
                logger.LogInformation("hc: {Line}", line.Data);
            }
        };
        process.BeginErrorReadLine();
        return process;
    }

    private void Disconnect()
    {
        if (_process is not { } process)
        {
            return;
        }

        _process = null;
        try
        {
            // Only the connection: the core and its terminals are processes of their own.
            process.Kill();
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            // Already gone.
        }

        process.Dispose();
    }
}
