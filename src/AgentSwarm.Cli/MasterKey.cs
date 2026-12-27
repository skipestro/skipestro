using System.Text.Json;
using AgentSwarm.Contracts;

namespace AgentSwarm.Cli;

/// <summary>The key of the master's API, as this person may read it.</summary>
internal sealed class MasterKey(string path)
{
    public string Path => path;

    /// <summary>Why there was no key to read, after <see cref="Read"/>.</summary>
    public string? Problem { get; private set; }

    /// <summary>The key, or null where there is none to read: a master from before it had one is content without.</summary>
    public string? Read()
    {
        try
        {
            Problem = null;
            return File.ReadAllText(path).Trim();
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            Problem = $"The master needs a key, and there is none in {path}: run agentswarm master install, or name the file with --key-file.";
        }
        catch (UnauthorizedAccessException)
        {
            Problem = $"You may not read the master's key, {path}: have an administrator run agentswarm master install --user {Environment.UserName}.";
        }

        return null;
    }

    /// <summary>The headers an MCP client has to send, as Claude Code's <c>headersHelper</c> takes them.</summary>
    public string Headers() => JsonSerializer.Serialize(new Dictionary<string, string>
    {
        ["Authorization"] = $"{ApiKeyFile.Scheme} {Read() ?? throw new CliException(Problem!)}",
    });
}
