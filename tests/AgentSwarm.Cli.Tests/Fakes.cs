using System.Text;
using System.Text.Json;
using AgentSwarm.Contracts;

namespace AgentSwarm.Cli.Tests;

/// <summary>A terminal whose person says yes, or nobody at all.</summary>
internal sealed class FakeTerminal : ITerminal
{
    public bool Interactive { get; set; } = true;

    public string Answer { get; set; } = "";

    public List<string> Lines { get; } = [];

    public void Write(string text) => Lines.Add(text);

    public string AskSecret(string question)
    {
        Lines.Add(question);
        return Interactive ? Secret : "";
    }

    public string Secret { get; set; } = "";

    public string Ask(string question) => Interactive ? Answer : "";

    /// <summary>What is chosen from a list, by the first word of its question; what is selected already where it has nothing.</summary>
    public Dictionary<string, string[]> Chosen { get; } = [];

    /// <summary>The lists that were shown.</summary>
    public List<IReadOnlyList<Choice>> Lists { get; } = [];

    public IReadOnlyList<string> Choose(string question, IReadOnlyList<Choice> choices)
    {
        Lists.Add(choices);
        return Chosen.GetValueOrDefault(question.Split(' ')[0]) ?? [.. choices.Where(c => c.Selected).Select(c => c.Name)];
    }

    /// <summary>What is picked from a list to pick one from, by the first word of its question; its first choice where it has nothing.</summary>
    public Dictionary<string, string> One { get; } = [];

    public string ChooseOne(string question, IReadOnlyList<Choice> choices) => One.GetValueOrDefault(question.Split(' ')[0]) ?? choices[0].Name;

    public bool Confirm(string question) => Interactive;
}

/// <summary>A master that connects a tunnel, and sees a worker, once the worker's machine is ready for it.</summary>
internal sealed class FakeMaster(FakeMachine machine) : IMaster
{
    public const string Key = "ssh-ed25519 AAAAmaster agentswarm-master";

    public Dictionary<string, TunnelInfo> Tunnels { get; } = [];

    public string? TunnelError { get; set; }

    public string State { get; set; } = "Idle";

    /// <summary>What goes down with the worker.</summary>
    public Action? Stopped { get; set; }

    public Task<string> GetKeyAsync(CancellationToken cancellationToken) => Task.FromResult(Key);

    public Task<IReadOnlyList<TunnelInfo>> GetTunnelsAsync(CancellationToken cancellationToken) =>
        Task.FromResult<IReadOnlyList<TunnelInfo>>([.. Tunnels.Values]);

    public Task SaveTunnelAsync(string name, string target, IReadOnlyList<string> hostKeys, IReadOnlyList<int> ports, CancellationToken cancellationToken)
    {
        machine.Steps.Add($"tunnel {name} {target} [{string.Join(',', hostKeys)}] [{string.Join(',', ports)}]");
        var state = TunnelError is null && machine.KeyLetIn ? "Connected" : "Down";
        Tunnels[name] = new TunnelInfo(name, target, [2222, 4222, .. ports], ports, state, DateTimeOffset.UtcNow, TunnelError);
        return Task.CompletedTask;
    }

    public Task SetNatsKeyAsync(string name, string publicKey, CancellationToken cancellationToken)
    {
        machine.Steps.Add($"let {name} into NATS with {publicKey}");
        return Task.CompletedTask;
    }

    public Task RemoveTunnelAsync(string name, CancellationToken cancellationToken)
    {
        machine.Steps.Add($"remove tunnel {name}");
        Tunnels.Remove(name);
        return Task.CompletedTask;
    }

    public Task<IReadOnlyList<WorkerInfo>> GetWorkersAsync(CancellationToken cancellationToken) =>
        Task.FromResult<IReadOnlyList<WorkerInfo>>(
            machine.Installed ? [new WorkerInfo("laptop-7", machine.Running, State, "1.2.0+abc", ["app"], machine.LastSeenAt, machine.Reported)] : []);

    public Task<IReadOnlyList<TaskInfo>> GetTasksAsync(CancellationToken cancellationToken) => Task.FromResult<IReadOnlyList<TaskInfo>>([]);

    public Task<IReadOnlyList<string>> GetRepositoriesAsync(CancellationToken cancellationToken) =>
        Task.FromResult<IReadOnlyList<string>>(["app", "docs"]);

    public Task<IReadOnlyList<string>> GetWorkspacesAsync(CancellationToken cancellationToken) =>
        Task.FromResult<IReadOnlyList<string>>(["shop"]);

    public Task ControlWorkerAsync(string name, bool run, CancellationToken cancellationToken)
    {
        machine.Steps.Add($"{(run ? "start" : "stop")} {name}");
        machine.Running = run;
        if (!run)
        {
            Stopped?.Invoke();
        }

        machine.LastSeenAt = run ? DateTimeOffset.UtcNow : machine.LastSeenAt;
        return Task.CompletedTask;
    }
}

/// <summary>A worker's machine behind ssh, hc and the installer; <see cref="Steps"/> has what was changed, in order.</summary>
internal sealed class FakeMachine : IPrograms
{
    public List<string> Steps { get; } = [];

    public bool Reachable { get; set; } = true;

    public bool Administrator { get; set; }

    public bool InHerdr { get; set; }

    public bool KeyLetIn { get; set; }

    public bool Installed { get; set; }

    public bool Running { get; set; }

    public bool Controlled { get; set; } = true;

    public string Version { get; set; } = "1.2.0+abc";

    public string? NatsKey { get; set; } = "UWORKER";

    public string? InstallerFailure { get; set; }

    public Task<ProgramResult> RunAsync(string program, IReadOnlyList<string> arguments, CancellationToken cancellationToken) =>
        Task.FromResult((program, arguments[0]) switch
        {
            ("ssh", "-G") => Ok("user agent\nhostname 192.168.1.7\nport 2200\nidentityfile ~/.ssh/id_rsa\n"),
            ("ssh-keygen", "-F") when arguments[1] == "[192.168.1.7]:2200" =>
                Ok("# Host found: line 1\n|1|abc=|def= ssh-ed25519 AAAAhost\n@revoked * ssh-rsa AAAAold\n"),
            ("ssh-keygen", "-F") => new ProgramResult(1, "", ""),
            ("ssh", _) when !Reachable => new ProgramResult(255, "", "ssh: connect to host laptop port 22: Connection timed out"),
            ("ssh", _) => Remote(Encoding.Unicode.GetString(Convert.FromBase64String(arguments[^1].Split(' ')[^1]))),
            ("hc", "machine") => Ok(InHerdr ? """{"machines":[{"name":"lap","target":"agent@laptop"}]}""" : """{"machines":[]}"""),
            _ => throw new InvalidOperationException($"{program} {string.Join(' ', arguments)}"),
        });

    public DateTimeOffset? LastSeenAt { get; set; }

    /// <summary>The worker's folder there; its components' script runs here for real, on this one.</summary>
    public string? LocalAppData { get; set; }

    public IReadOnlyList<WorkerComponent> Reported { get; set; } = [];

    public Task<ProgramResult> RunWithInputAsync(
        string program, IReadOnlyList<string> arguments, string input, Action<string> onLine, CancellationToken cancellationToken)
    {
        if (LocalAppData is null)
        {
            // A worker with nothing but its repositories.
            onLine("""##agentswarm {"workerId":"laptop-7","running":false,"repositories":["app"],"workspaces":[],"components":[],"values":{},"present":[]}""");
            return Task.FromResult(Ok(""));
        }

        var bootstrap = Encoding.Unicode.GetString(Convert.FromBase64String(arguments[^1].Split(' ')[^1]));
        var script = $"$env:LOCALAPPDATA = {RemoteScripts.Quote(LocalAppData)}\n{bootstrap}";
        return new SystemPrograms().RunWithInputAsync(
            "pwsh",
            ["-NoProfile", "-NonInteractive", "-OutputFormat", "Text", "-EncodedCommand", Convert.ToBase64String(Encoding.Unicode.GetBytes(script))],
            input,
            // No worker's process is there for the script to find.
            line => onLine(Running ? line.Replace("\"running\":false", "\"running\":true", StringComparison.Ordinal) : line),
            cancellationToken);
    }

    public Task<int> RunHereAsync(string program, IReadOnlyList<string> arguments, CancellationToken cancellationToken)
    {
        if (program == "hc")
        {
            Steps.Add("add to herdr");
            InHerdr = true;
            return Task.FromResult(0);
        }

        Steps.Add($"install {string.Join(' ', arguments.SkipWhile(a => a != "-Target").Where(a => !a.Contains("cli-tests", StringComparison.Ordinal)))}");
        if (InstallerFailure is not null)
        {
            return Task.FromResult(1);
        }

        Installed = true;
        return Task.FromResult(0);
    }

    private static ProgramResult Ok(string output) => new(0, output, "");

    private ProgramResult Remote(string script)
    {
        if (script.Contains("ConvertTo-Json", StringComparison.Ordinal))
        {
            return Ok(JsonSerializer.Serialize(new RemoteMachine(
                "agent",
                Administrator,
                "LAPTOP.7",
                Installed ? "laptop-7" : null,
                Installed ? Version : null,
                Running,
                Installed ? "ssh-ed25519 AAAAworker" : null,
                Controlled: Controlled,
                NatsKey: Installed ? NatsKey : null)));
        }

        KeyLetIn = script.Contains("permitlisten", StringComparison.Ordinal);
        Steps.Add(KeyLetIn ? "let the key in" : "take the key off");
        return Ok("");
    }
}
