using System.Text;
using System.Text.Json;

namespace AgentSwarm.Cli;

/// <summary>
/// Runs a script that is within this program on workers' machines, handing it everything through ssh's input: no secret gets onto a
/// command line or a disk on the way, and the script lies nowhere there. What it writes goes to the person, but for its answer.
/// </summary>
/// <param name="name">The script, which gets the request as its argument and answers with a line of JSON behind a mark.</param>
internal sealed class RemoteScript(IPrograms programs, ITerminal terminal, string name)
{
    private const string AnswerMark = "##agentswarm ";

    private const string Bootstrap =
        """
        $ProgressPreference = 'SilentlyContinue'
        $ErrorActionPreference = 'Stop'
        try { [Console]::OutputEncoding = [Text.UTF8Encoding]::new($false) } catch { }
        $sent = [Text.Encoding]::UTF8.GetString([Convert]::FromBase64String([Console]::In.ReadToEnd())) | ConvertFrom-Json -AsHashtable
        & ([scriptblock]::Create($sent.script)) $sent.request
        """;

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private readonly string _script = Read(name);

    /// <param name="batch">Whether ssh is to fail rather than ask for a password.</param>
    public async Task<JsonElement> AskAsync(string target, object request, bool batch, CancellationToken cancellationToken)
    {
        var sent = Convert.ToBase64String(JsonSerializer.SerializeToUtf8Bytes(new { script = _script, request }, Json));
        string? answer = null;
        var result = await programs.RunWithInputAsync(
            "ssh",
            Ssh.PowerShellArguments(target, Bootstrap, batch),
            sent,
            line =>
            {
                if (line.StartsWith(AnswerMark, StringComparison.Ordinal))
                {
                    answer = line[AnswerMark.Length..];
                }
                else if (line.Length > 0)
                {
                    terminal.Write(line);
                }
            },
            cancellationToken);
        if (answer is null)
        {
            throw new CliException($"{target} gave no answer (exit code {result.ExitCode}): {result.Error.Trim()}");
        }

        using var document = JsonDocument.Parse(answer);
        return document.RootElement.Clone();
    }

    private static string Read(string name)
    {
        using var resource = typeof(RemoteScript).Assembly.GetManifestResourceStream(name)!;
        using var reader = new StreamReader(resource, Encoding.UTF8);
        return reader.ReadToEnd();
    }
}
