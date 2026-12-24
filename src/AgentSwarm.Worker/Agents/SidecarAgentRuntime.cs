using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Options;

namespace AgentSwarm.Worker.Agents;

/// <summary>
/// Runs a session in a sidecar process: writes a start request to its stdin and reads
/// one JSON event per line from its stdout. Cancelling sends a cancel request and kills
/// the process if it does not stop within the grace period.
/// </summary>
public sealed class SidecarAgentRuntime(
    IOptions<SidecarOptions> options,
    IOptions<AgentOptions> agentOptions,
    ILogger<SidecarAgentRuntime> logger) : IAgentRuntime
{
    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.SnakeCaseLower) },
    };

    public async IAsyncEnumerable<AgentEvent> RunAsync(
        AgentRunRequest request,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        var settings = options.Value;
        var agent = agentOptions.Value;

        using var process = Start(settings, agent);
        var stderr = PumpStderrAsync(process);

        await process.StandardInput.WriteLineAsync(JsonSerializer.Serialize(
            new StartRequest(
                "start",
                request.Prompt,
                request.WorkingDirectory,
                agent.AllowedTools,
                agent.PermissionMode,
                settings.MaxTurns,
                settings.MaxBudgetUsd,
                request.Model ?? agent.Model,
                AgentRules.Unattended,
                request.ResumeSessionId,
                request.UnnamedBranches?.Select(b => new UnnamedBranch(b.Key, b.Value)).ToList()),
            Json));
        await process.StandardInput.FlushAsync(CancellationToken.None);

        using var onCancel = cancellationToken.Register(() => RequestCancel(process, settings.CancelGracePeriod));

        var sawFinal = false;
        while (await process.StandardOutput.ReadLineAsync(CancellationToken.None) is { } line)
        {
            var agentEvent = Parse(line);
            if (agentEvent is null)
            {
                continue;
            }

            yield return agentEvent;
            if (agentEvent.IsFinal)
            {
                sawFinal = true;
                break;
            }
        }

        process.StandardInput.Close();
        await WaitForExitAsync(process, settings.CancelGracePeriod);
        await stderr;

        if (!sawFinal)
        {
            yield return new AgentEvent(
                AgentEvent.Error,
                Message: $"The sidecar exited with code {process.ExitCode} without reporting a result.");
        }
    }

    private Process Start(SidecarOptions settings, AgentOptions agent)
    {
        var start = new ProcessStartInfo(settings.Command)
        {
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            StandardInputEncoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false),
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        foreach (var argument in settings.Arguments)
        {
            start.ArgumentList.Add(argument);
        }

        start.Environment["PYTHONUNBUFFERED"] = "1";
        start.Environment["PYTHONIOENCODING"] = "utf-8";
        foreach (var (name, value) in agent.Environment)
        {
            start.Environment[name] = value;
        }

        logger.LogInformation("Starting sidecar: {Command} {Arguments}", settings.Command, string.Join(' ', settings.Arguments));
        return Process.Start(start) ?? throw new InvalidOperationException($"Could not start '{settings.Command}'.");
    }

    private async Task PumpStderrAsync(Process process)
    {
        while (await process.StandardError.ReadLineAsync() is { } line)
        {
            logger.LogInformation("sidecar: {Line}", line);
        }
    }

    private AgentEvent? Parse(string line)
    {
        try
        {
            var agentEvent = JsonSerializer.Deserialize<AgentEvent>(line, Json);
            if (agentEvent is { Type.Length: > 0 })
            {
                return agentEvent;
            }
        }
        catch (JsonException)
        {
            // Logged below.
        }

        logger.LogWarning("Ignoring a sidecar line that is not an event: {Line}", line);
        return null;
    }

    private void RequestCancel(Process process, TimeSpan gracePeriod)
    {
        try
        {
            process.StandardInput.WriteLine("""{"type":"cancel"}""");
            process.StandardInput.Flush();
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or ObjectDisposedException)
        {
            // The process already closed its input; the kill below still applies.
        }

        _ = Task.Delay(gracePeriod).ContinueWith(
            _ => Kill(process),
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
    }

    private async Task WaitForExitAsync(Process process, TimeSpan gracePeriod)
    {
        using var timeout = new CancellationTokenSource(gracePeriod);
        try
        {
            await process.WaitForExitAsync(timeout.Token);
        }
        catch (OperationCanceledException)
        {
            Kill(process);
            await process.WaitForExitAsync(CancellationToken.None);
        }
    }

    private void Kill(Process process)
    {
        try
        {
            if (!process.HasExited)
            {
                logger.LogWarning("Killing sidecar process {Pid}.", process.Id);
                process.Kill(entireProcessTree: true);
            }
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            // Already gone.
        }
    }

    private sealed record StartRequest(
        string Type,
        string Prompt,
        string Cwd,
        IReadOnlyList<string> AllowedTools,
        string? PermissionMode,
        int? MaxTurns,
        decimal? MaxBudgetUsd,
        string? Model,
        string SystemPromptAppend,
        string? ResumeSessionId,
        IReadOnlyList<UnnamedBranch>? UnnamedBranches);

    private sealed record UnnamedBranch(string Repository, string Reason);
}
