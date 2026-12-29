using System.Text.RegularExpressions;
using Skipestro.Messaging.Releases;

namespace Skipestro.Cli.Upgrades;

/// <summary>The places new versions are taken from, each by a name, one of them in use.</summary>
internal sealed partial class SourceCommands(ITerminal terminal, CliSettings settings, ReleaseTrust trust, HttpClient http, MasterSource master)
{
    public void List()
    {
        var used = settings.ReadSource();
        var sources = settings.ReadSources();
        if (sources.Count == 0)
        {
            terminal.Write("There are no sources.");
        }

        foreach (var source in sources)
        {
            terminal.Write($"{(CliSettings.IsSame(source.Location, used) ? "*" : " ")} {source.Name}  {source.Location}");
        }
    }

    /// <summary>Remembers a source; the first one is used at once.</summary>
    /// <param name="preReleases">Take pre-releases on GitHub too.</param>
    public async Task AddAsync(string name, string location, CancellationToken cancellationToken, bool preReleases = false)
    {
        if (!Name().IsMatch(name))
        {
            throw new CliException($"'{name}' is no name for a source: use letters, digits, '-', '_' and '.'.");
        }

        var sources = settings.ReadSources();
        var source = new NamedSource(name, new ReleaseSource(location, http, preReleases).Location);
        if (sources.FirstOrDefault(s => IsNamed(s, name) || CliSettings.IsSame(s.Location, source.Location)) is { } same)
        {
            throw new CliException($"There is '{same.Name}' already, {same.Location}: remove it first.");
        }

        var used = settings.ReadSource();
        settings.Save([.. sources, source], used ?? source.Location);
        terminal.Write($"Added {name}, {source.Location}.");
        if (used is null)
        {
            await master.TellAsync(cancellationToken);
        }

        // A folder may well be filled only later, so this is no reason to refuse it.
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        limit.CancelAfter(TimeSpan.FromSeconds(20));
        try
        {
            await new ReleaseSource(source.Location, http).Feed(null).ReadAsync(trust, limit.Token);
        }
        catch (ReleaseException ex)
        {
            terminal.Write($"There is no release yet: {ex.Message}");
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            terminal.Write($"There is no release yet: {source.Location} did not answer.");
        }
    }

    public async Task UseAsync(string name, CancellationToken cancellationToken)
    {
        var source = Find(name);
        settings.Save(settings.ReadSources(), source.Location);
        terminal.Write($"New versions come from {source.Name}, {source.Location}.");
        await master.TellAsync(cancellationToken);
    }

    public async Task RemoveAsync(string name, CancellationToken cancellationToken)
    {
        var source = Find(name);
        IReadOnlyList<NamedSource> others = [.. settings.ReadSources().Where(s => s != source)];
        var used = settings.ReadSource();
        var wasUsed = CliSettings.IsSame(source.Location, used);
        if (wasUsed)
        {
            if (others.Count > 0)
            {
                throw new CliException($"'{source.Name}' is in use: choose another with 'skipestro source use <name>' first.");
            }

            used = null;
        }

        settings.Save(others, used);
        terminal.Write($"Removed {source.Name}.");
        if (wasUsed)
        {
            await master.TellAsync(cancellationToken);
        }
    }

    /// <summary>The address or folder a person means by a name or by itself; the one in use if they say nothing.</summary>
    public static string Resolve(CliSettings settings, string? given)
    {
        if (given is null)
        {
            return settings.ReadSource() ?? throw new CliException("There is no source of releases: add one with 'skipestro source add <name> <address or folder>'.");
        }

        return settings.ReadSources().FirstOrDefault(s => IsNamed(s, given))?.Location
            ?? (Name().IsMatch(given) && !Directory.Exists(given) ? throw Unknown(settings, given) : given);
    }

    private NamedSource Find(string name) => settings.ReadSources().FirstOrDefault(s => IsNamed(s, name)) ?? throw Unknown(settings, name);

    private static CliException Unknown(CliSettings settings, string name)
    {
        var names = string.Join(", ", settings.ReadSources().Select(s => s.Name));
        return new CliException($"There is no source '{name}'{(names.Length == 0 ? "" : $", only {names}")}.");
    }

    private static bool IsNamed(NamedSource source, string name) => string.Equals(source.Name, name, StringComparison.OrdinalIgnoreCase);

    [GeneratedRegex(@"^[A-Za-z0-9][A-Za-z0-9._-]*$")]
    private static partial Regex Name();
}
