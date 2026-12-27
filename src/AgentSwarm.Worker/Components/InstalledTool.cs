namespace AgentSwarm.Worker.Components;

/// <summary>A component as sessions are told of it: <paramref name="Usage"/> is its author's advice on using it.</summary>
public sealed record InstalledTool(string Name, string? Description = null, string? Usage = null);
