using System.Diagnostics;
using System.Text;

namespace AgentSwarm.Cli;

internal sealed record ProgramResult(int ExitCode, string Output, string Error);

/// <summary>Runs other programs.</summary>
internal interface IPrograms
{
    /// <summary>Runs a program and returns what it wrote; it can ask nothing.</summary>
    Task<ProgramResult> RunAsync(string program, IReadOnlyList<string> arguments, CancellationToken cancellationToken);

    /// <summary>Hands a program its input and each line it writes, as it comes, to <paramref name="onLine"/>.</summary>
    /// <returns>Without the output.</returns>
    Task<ProgramResult> RunWithInputAsync(
        string program, IReadOnlyList<string> arguments, string input, Action<string> onLine, CancellationToken cancellationToken);

    /// <summary>Runs a program in this terminal, where it can ask the person itself, and returns its exit code.</summary>
    Task<int> RunHereAsync(string program, IReadOnlyList<string> arguments, CancellationToken cancellationToken);
}

internal sealed class SystemPrograms : IPrograms
{
    public async Task<ProgramResult> RunAsync(string program, IReadOnlyList<string> arguments, CancellationToken cancellationToken)
    {
        using var process = Start(program, arguments, captured: true);
        process.StandardInput.Close();
        try
        {
            var output = process.StandardOutput.ReadToEndAsync(cancellationToken);
            var error = process.StandardError.ReadToEndAsync(cancellationToken);
            await process.WaitForExitAsync(cancellationToken);
            return new ProgramResult(process.ExitCode, await output, await error);
        }
        catch (OperationCanceledException)
        {
            Kill(process);
            throw;
        }
    }

    public async Task<ProgramResult> RunWithInputAsync(
        string program, IReadOnlyList<string> arguments, string input, Action<string> onLine, CancellationToken cancellationToken)
    {
        using var process = Start(program, arguments, captured: true);
        try
        {
            // Both are read while the input is written: a program that fails early would wait for its reader otherwise.
            var error = process.StandardError.ReadToEndAsync(cancellationToken);
            var written = WriteAsync(process, input, cancellationToken);
            while (await process.StandardOutput.ReadLineAsync(cancellationToken) is { } line)
            {
                onLine(line);
            }

            await written;
            await process.WaitForExitAsync(cancellationToken);
            return new ProgramResult(process.ExitCode, "", await error);
        }
        catch (OperationCanceledException)
        {
            Kill(process);
            throw;
        }
    }

    public async Task<int> RunHereAsync(string program, IReadOnlyList<string> arguments, CancellationToken cancellationToken)
    {
        using var process = Start(program, arguments, captured: false);
        try
        {
            await process.WaitForExitAsync(cancellationToken);
            return process.ExitCode;
        }
        catch (OperationCanceledException)
        {
            Kill(process);
            throw;
        }
    }

    private static async Task WriteAsync(Process process, string input, CancellationToken cancellationToken)
    {
        try
        {
            await process.StandardInput.WriteAsync(input.AsMemory(), cancellationToken);
            process.StandardInput.Close();
        }
        catch (IOException)
        {
            // It ended without reading all of it; its exit code and what it said tell why.
        }
    }

    private static Process Start(string program, IReadOnlyList<string> arguments, bool captured)
    {
        var start = new ProcessStartInfo(program)
        {
            UseShellExecute = false,
            RedirectStandardInput = captured,
            RedirectStandardOutput = captured,
            RedirectStandardError = captured,
        };
        if (captured)
        {
            start.StandardOutputEncoding = Encoding.UTF8;
            start.StandardErrorEncoding = Encoding.UTF8;
        }

        foreach (var argument in arguments)
        {
            start.ArgumentList.Add(argument);
        }

        try
        {
            return Process.Start(start) ?? throw new CliException($"Could not start {program}.");
        }
        catch (System.ComponentModel.Win32Exception ex)
        {
            throw new CliException($"Could not start {program}: {ex.Message}");
        }
    }

    private static void Kill(Process process)
    {
        try
        {
            process.Kill(entireProcessTree: true);
        }
        catch (InvalidOperationException)
        {
            // Already gone.
        }
    }
}
