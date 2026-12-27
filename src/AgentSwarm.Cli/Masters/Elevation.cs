using System.ComponentModel;
using System.Diagnostics;
using System.IO.Pipes;
using System.Security.Principal;
using System.Text.Json;

namespace AgentSwarm.Cli.Masters;

/// <summary>Has this command do something with an administrator's rights.</summary>
internal interface IElevation
{
    /// <summary>Runs the command with these arguments; throws with its reason if it fails.</summary>
    /// <param name="report">Is given what it tells.</param>
    Task RunAsync(IReadOnlyList<string> arguments, Action<string> report, CancellationToken cancellationToken);
}

/// <summary>The person did not give an administrator's rights, so nothing was begun with them.</summary>
internal sealed class NotElevatedException(string message) : CliException(message);

/// <summary>
/// Windows asks the person and starts the command anew. That process has no terminal to write to, so what it tells comes through
/// a pipe: a file would have an administrator write where the person says. It is a process of its own even for an administrator, so
/// that Ctrl+C in the terminal does not end it half-way.
/// </summary>
/// <param name="program">This command.</param>
internal sealed class Elevation(string program) : IElevation
{
    public const string PipeOption = "--pipe";

    private const int Declined = 1223;

    public async Task RunAsync(IReadOnlyList<string> arguments, Action<string> report, CancellationToken cancellationToken)
    {
        var name = $"agentswarm-{Guid.NewGuid():n}";
        await using var pipe = new NamedPipeServerStream(name, PipeDirection.In, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
        var start = new ProcessStartInfo(program)
        {
            UseShellExecute = true,
            WindowStyle = ProcessWindowStyle.Hidden,
            Verb = Environment.IsPrivilegedProcess ? "" : "runas",
        };
        foreach (var argument in (IEnumerable<string>)[.. arguments, PipeOption, name])
        {
            start.ArgumentList.Add(argument);
        }

        using var process = Start(start);
        try
        {
            using var ended = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            var connected = pipe.WaitForConnectionAsync(ended.Token);
            if (await Task.WhenAny(connected, process.WaitForExitAsync(ended.Token)) != connected && !pipe.IsConnected)
            {
                cancellationToken.ThrowIfCancellationRequested();
                await ended.CancelAsync();
                throw new CliException("What was started as an administrator ended without a word.");
            }

            await connected;
            await ReadAsync(pipe, report, cancellationToken);
        }
        catch (OperationCanceledException)
        {
            throw new CliException("What was started as an administrator goes on by itself; `agentswarm versions` shows what came of it.");
        }
    }

    /// <summary>Does the work on the administrator's side and tells the other what comes of it.</summary>
    public static async Task<int> AnswerAsync(string pipeName, Func<Action<string>, Task> run)
    {
        // Whoever has the other end must not act as this administrator.
        await using var pipe = new NamedPipeClientStream(".", pipeName, PipeDirection.Out, PipeOptions.None, TokenImpersonationLevel.Identification);
        await pipe.ConnectAsync(10_000);
        await using var writer = new StreamWriter(pipe) { AutoFlush = true };
        void Tell(Message message)
        {
            try
            {
                writer.WriteLine(JsonSerializer.Serialize(message));
            }
            catch (IOException)
            {
                // Nobody listens any more, which is no reason to stop half-way.
            }
        }

        try
        {
            await run(text => Tell(new Message(Text: text)));
            Tell(new Message(Done: true));
            return 0;
        }
        catch (Exception ex)
        {
            Tell(new Message(Error: ex.Message));
            return 1;
        }
    }

    /// <summary>Passes on what is told until the end. Exposed for tests.</summary>
    internal static async Task ReadAsync(Stream pipe, Action<string> report, CancellationToken cancellationToken)
    {
        using var reader = new StreamReader(pipe);
        while (await reader.ReadLineAsync(cancellationToken) is { } line)
        {
            var message = JsonSerializer.Deserialize<Message>(line)!;
            if (message.Done)
            {
                return;
            }

            if (message.Error is { } error)
            {
                throw new CliException(error);
            }

            report(message.Text ?? "");
        }

        throw new CliException("What was started as an administrator was cut short. Run the command again.");
    }

    private static Process Start(ProcessStartInfo start)
    {
        try
        {
            return Process.Start(start)!;
        }
        catch (Win32Exception ex) when (ex.NativeErrorCode == Declined)
        {
            throw new NotElevatedException("The master takes an administrator's rights, which were not given. Run the command again to go on.");
        }
        catch (Win32Exception ex)
        {
            throw new CliException($"The command could not be started as an administrator: {ex.Message}");
        }
    }

    private sealed record Message(string? Text = null, string? Error = null, bool Done = false);
}
