namespace AgentSwarm.Worker.Agents;

/// <summary>The agents set up on this worker, section "Agents": by name, each with its <see cref="AgentOptions"/>.</summary>
public sealed class AgentsOptions
{
    public const string Section = "Agents";

    /// <summary>The settings of each agent, by its name in lower case.</summary>
    public Dictionary<string, AgentOptions> ByName { get; } = [];

    /// <summary>Fills these options from a node's configuration.</summary>
    public void Bind(IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);

        // One by one, since the binder leaves out an agent whose section is empty.
        foreach (var section in configuration.GetSection(Section).GetChildren())
        {
            var agent = new AgentOptions();
            section.Bind(agent);
            ByName[section.Key.ToLowerInvariant()] = agent;
        }
    }
}

/// <summary>How one agent is started, what its sessions may do and how it signs in.</summary>
public sealed class AgentOptions
{
    /// <summary>The agent's program, looked up by herdr-core; unset, the agent's usual name on the PATH.</summary>
    public string? Command { get; set; }

    /// <summary>Tools the agent may use without asking, by the agent's own names; without any set, the ones a coding task needs.</summary>
    public List<string> AllowedTools { get; set; } = [];

    /// <summary>The agent's own name for how much it asks; unset, the mode that lets it edit files.</summary>
    public string? PermissionMode { get; set; }

    /// <summary>The model for tasks that name none; unset, the agent's own default.</summary>
    public string? Model { get; set; }

    /// <summary>Extra environment variables for the agent's sessions, its credentials among them.</summary>
    public Dictionary<string, string> Environment { get; set; } = [];
}
