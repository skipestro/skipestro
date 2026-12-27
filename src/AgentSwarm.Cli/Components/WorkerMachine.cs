using System.Text;
using System.Text.Json;

namespace AgentSwarm.Cli.Components;

/// <summary>A component on a worker's machine, as recorded when it was installed.</summary>
/// <param name="Adopted">Whether it was there before AgentSwarm installed it, so that it is not AgentSwarm's to remove.</param>
/// <param name="Pending">Whether its installation did not come to its end.</param>
internal sealed record InstalledComponent(string Name, string Hash, bool Adopted, bool Pending, IReadOnlyDictionary<string, string> Parameters);

/// <summary>What a worker's machine has now.</summary>
/// <param name="Values">The settings asked for that have a value.</param>
/// <param name="Present">Those asked for by their presence only, such as secrets.</param>
internal sealed record InstalledWorker(
    string WorkerId,
    bool Running,
    IReadOnlyList<string> Repositories,
    IReadOnlyList<string> Workspaces,
    IReadOnlyList<InstalledComponent> Components,
    IReadOnlyDictionary<string, string> Values,
    IReadOnlyList<string> Present);

/// <summary>A component to be installed. Settings hold what goes into the worker's settings, secrets that were just entered among it.</summary>
/// <param name="Secrets">The settings of all its secrets: one that is there already stays.</param>
/// <param name="Found">Whether it was there before its first installation.</param>
internal sealed record ComponentToInstall(
    string Name,
    string Hash,
    byte[] Package,
    IReadOnlyDictionary<string, string> Parameters,
    IReadOnlyDictionary<string, string> Settings,
    IReadOnlyList<string> Secrets,
    bool Found = false);

/// <summary>Runs <c>worker-components.ps1</c> on machines, handing it everything through ssh's input: no secret gets onto a command line or a disk on the way.</summary>
internal sealed class WorkerMachine(IPrograms programs, ITerminal terminal)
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

    private static readonly string Script = ReadScript();

    public async Task<InstalledWorker> InspectAsync(string target, IEnumerable<string> values, IEnumerable<string> present, CancellationToken cancellationToken) =>
        (await AskAsync(target, new { action = "inspect", values, present }, batch: true, cancellationToken))
            .Deserialize<InstalledWorker>(Json) ?? throw new CliException($"{target} did not tell what it has.");

    /// <summary>The names of those components that the machine has already, by their own checks. Changes nothing.</summary>
    public async Task<IReadOnlyList<string>> FindAsync(string target, IEnumerable<ComponentToInstall> components, CancellationToken cancellationToken) =>
        (await AskAsync(
            target,
            new { action = "find", components = components.Select(c => new { c.Name, c.Package, c.Parameters }) },
            batch: true,
            cancellationToken)).GetProperty("found").Deserialize<List<string>>(Json)!;

    public Task ApplyAsync(
        string target,
        IReadOnlyList<string> remove,
        IReadOnlyList<ComponentToInstall> install,
        IReadOnlyList<string> repositories,
        IReadOnlyList<string> workspaces,
        bool purge,
        CancellationToken cancellationToken) =>
        AskAsync(target, new { action = "apply", remove, install, repositories, workspaces, purge }, batch: true, cancellationToken);

    /// <summary>Runs a component's <see cref="ComponentPackage.PrepareScript"/>; ssh may ask the administrator for a password.</summary>
    public Task PrepareAsync(string target, byte[] package, IReadOnlyDictionary<string, string> parameters, CancellationToken cancellationToken) =>
        AskAsync(target, new { action = "prepare", package, parameters }, batch: false, cancellationToken);

    private async Task<JsonElement> AskAsync(string target, object request, bool batch, CancellationToken cancellationToken)
    {
        var sent = Convert.ToBase64String(JsonSerializer.SerializeToUtf8Bytes(new { script = Script, request }, Json));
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
        var told = document.RootElement.Clone();
        if (told.TryGetProperty("error", out var error))
        {
            var component = told.GetProperty("component").GetString();
            throw new WorkerMachineException(
                component is null ? $"{target}: {error.GetString()}." : $"'{component}' on {target}: {error.GetString()}.",
                told.GetProperty("administrator").GetBoolean() ? component : null);
        }

        return told;
    }

    private static string ReadScript()
    {
        using var resource = typeof(WorkerMachine).Assembly.GetManifestResourceStream("worker-components.ps1")!;
        using var reader = new StreamReader(resource, Encoding.UTF8);
        return reader.ReadToEnd();
    }
}

/// <summary>A machine did not do what it was told.</summary>
/// <param name="toPrepare">The component an administrator has to prepare the machine for, if that is what is missing.</param>
internal sealed class WorkerMachineException(string message, string? toPrepare) : CliException(message)
{
    public string? ToPrepare => toPrepare;
}
