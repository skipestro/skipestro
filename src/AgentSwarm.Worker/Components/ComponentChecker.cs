using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using AgentSwarm.Contracts;
using AgentSwarm.Worker.Hooks;
using Microsoft.Extensions.Options;

namespace AgentSwarm.Worker.Components;

/// <summary>
/// Looks at the components in <see cref="WorkerOptions.ComponentsPath"/>: a folder each, named as repositories ask for it,
/// with a <c>component.json</c> and, unless its being there says enough, a <c>check.ps1</c>. That script tells whether the
/// component can be used now by writing a JSON object: <c>version</c>, <c>problem</c> if it cannot, and
/// <c>environment</c>, the variables sessions and repository hooks reach it by. All of them may be left out. An <c>icon.svg</c>
/// is what lists of workers show it by, and a <c>usage.md</c> what sessions are told about it.
/// </summary>
public sealed class ComponentChecker(IOptions<WorkerOptions> options, IOptions<HcOptions> hc, ILogger<ComponentChecker> logger) : IDisposable
{
    private const string Manifest = "component.json";
    private const string Script = "check.ps1";
    private const string Usage = "usage.md";

    /// <summary>All icons together, in bytes: they go into one NATS message with the rest of the registration.</summary>
    private const int MaxIcons = 128 * 1024;

    private static readonly JsonNodeOptions IgnoreCase = new() { PropertyNameCaseInsensitive = true };

    private readonly SemaphoreSlim _oneAtATime = new(1, 1);
    private volatile IReadOnlyDictionary<string, string>? _environment;

    /// <summary>The icons of the components when last checked, by the hash the components name them by.</summary>
    public IReadOnlyDictionary<string, string> Icons { get; private set; } = new Dictionary<string, string>();

    public void Dispose() => _oneAtATime.Dispose();

    /// <summary>Checks every component, by name. One that cannot be checked has a problem.</summary>
    public async Task<IReadOnlyList<WorkerComponent>> CheckAsync(CancellationToken cancellationToken)
    {
        await _oneAtATime.WaitAsync(cancellationToken);
        try
        {
            return await CheckAllAsync(cancellationToken);
        }
        finally
        {
            _oneAtATime.Release();
        }
    }

    /// <summary>
    /// The variables of the components that were ready when last checked. One that is set in <see cref="HcOptions.Environment"/> has
    /// the value from there, as a person chose it.
    /// </summary>
    public async Task<IReadOnlyDictionary<string, string>> GetEnvironmentAsync(CancellationToken cancellationToken)
    {
        // A task taken up again as the worker starts may be ahead of the first check.
        if (_environment is null)
        {
            await CheckAsync(cancellationToken);
        }

        return _environment!;
    }

    /// <summary>
    /// What is installed, by name, whether it works now or not: sessions keep what they were first told, and a tool that is off
    /// may be back by the next turn.
    /// </summary>
    public IReadOnlyList<InstalledTool> ReadInstalled() =>
        Folders().Where(IsComponent).Select(folder => new InstalledTool(
            Path.GetFileName(folder),
            Text(Parse(Read(Path.Combine(folder, Manifest)) ?? "")?["description"]),
            File.Exists(Path.Combine(folder, Usage)) ? Text(Read(Path.Combine(folder, Usage))) : null)).ToList();

    /// <summary>
    /// The agents and the components as the master is to know them. A component with the name of an agent set up here is
    /// that agent's program: the two are one, ready if both are.
    /// </summary>
    internal static IReadOnlyList<WorkerComponent> Join(IReadOnlyList<WorkerComponent> agents, IReadOnlyList<WorkerComponent> components) =>
    [
        .. agents.Select(agent => components.FirstOrDefault(c => c.Name == agent.Name) is { } program
            ? agent with { Version = program.Version, Problem = program.Problem ?? agent.Problem, Icon = program.Icon }
            : agent),
        .. components.Where(c => agents.All(a => a.Name != c.Name)),
        .. WorkerPlatform.Components,
    ];

    private async Task<IReadOnlyList<WorkerComponent>> CheckAllAsync(CancellationToken cancellationToken)
    {
        // A component may have been installed since the worker started.
        SearchPath.Refresh();

        var root = Root();
        var found = await Task.WhenAll(Folders().Where(IsComponent).Select(folder => CheckOneAsync(folder, cancellationToken)));

        var environment = new Dictionary<string, string>();
        foreach (var (name, value) in found.Where(f => f.Component.Ready).SelectMany(f => f.Environment))
        {
            environment[name] = hc.Value.Environment.GetValueOrDefault(name) ?? value;
        }

        _environment = environment;
        var icons = ReadIcons(found.Select(f => Path.Combine(root, f.Component.Name)));
        Icons = icons.Values.Distinct().ToDictionary(ComponentIcon.Hash);
        return found
            .Select(f => icons.TryGetValue(f.Component.Name, out var icon) ? f.Component with { Icon = ComponentIcon.Hash(icon) } : f.Component)
            .ToList();
    }

    /// <summary>The icons by component. One that cannot be used is left out, as the component works without.</summary>
    private Dictionary<string, string> ReadIcons(IEnumerable<string> folders)
    {
        var icons = new Dictionary<string, string>();
        var size = 0L;
        foreach (var file in folders.Select(f => new FileInfo(Path.Combine(f, ComponentIcon.FileName))).Where(f => f.Exists))
        {
            try
            {
                var svg = file.Length > ComponentIcon.MaxSize || size + file.Length > MaxIcons ? null : File.ReadAllText(file.FullName);
                if (svg is not null && ComponentIcon.Problem(svg) is null)
                {
                    icons[file.Directory!.Name] = svg;
                    size += file.Length;
                    continue;
                }

                logger.LogDebug("{Icon} is left out: it is no SVG or too large.", file.FullName);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                logger.LogDebug(ex, "{Icon} cannot be read.", file.FullName);
            }
        }

        return icons;
    }

    private string Root() =>
        Path.GetFullPath(options.Value.ComponentsPath
            ?? Path.Combine(Path.GetDirectoryName(Path.GetFullPath(options.Value.DatabasePath))!, "components"));

    private List<string> Folders() =>
        Directory.Exists(Root()) ? Directory.GetDirectories(Root()).Order(StringComparer.Ordinal).ToList() : [];

    /// <summary>The text of a component's file; null if it cannot be read, as a session can do without.</summary>
    private string? Read(string file)
    {
        try
        {
            return File.ReadAllText(file);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            logger.LogWarning(ex, "{File} cannot be read; sessions are not told what it says.", file);
            return null;
        }
    }

    private bool IsComponent(string folder)
    {
        var name = Path.GetFileName(folder);
        if (!File.Exists(Path.Combine(folder, Manifest)))
        {
            logger.LogWarning("{Folder} is no component: it has no {Manifest}.", folder, Manifest);
            return false;
        }

        if (!ComponentName.IsValid(name) || WorkerPlatform.Components.Any(c => c.Name == name))
        {
            logger.LogWarning("The component in {Folder} is left out: it cannot be called '{Name}'.", folder, name);
            return false;
        }

        return true;
    }

    private async Task<(WorkerComponent Component, IReadOnlyDictionary<string, string> Environment)> CheckOneAsync(string folder, CancellationToken cancellationToken)
    {
        var component = new WorkerComponent(Path.GetFileName(folder), WorkerComponent.ToolKind);
        var none = new Dictionary<string, string>();
        try
        {
            var about = Parse(await File.ReadAllTextAsync(Path.Combine(folder, Manifest), cancellationToken))
                ?? throw new ComponentException($"its {Manifest} is no JSON object");
            component = component with { Detail = Text(about["description"]) };
            if (!File.Exists(Path.Combine(folder, Script)))
            {
                return (component, none);
            }

            var answer = Parse(await RunAsync(folder, cancellationToken))
                ?? throw new ComponentException($"its {Script} did not answer with a JSON object");
            var environment = (answer["environment"] as JsonObject ?? [])
                .Where(v => v.Value is not null)
                .ToDictionary(v => v.Key, v => v.Value!.ToString());
            return (component with { Version = Text(answer["version"]), Problem = Text(answer["problem"]) }, environment);
        }
        catch (Exception ex) when (ex is ComponentException or IOException or UnauthorizedAccessException)
        {
            return (component with { Problem = ex.Message }, none);
        }
    }

    /// <summary>Runs the check and returns what it wrote; throws a <see cref="ComponentException"/> if it failed or took too long.</summary>
    private async Task<string> RunAsync(string folder, CancellationToken cancellationToken)
    {
        var start = new ProcessStartInfo("pwsh")
        {
            WorkingDirectory = folder,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        foreach (var argument in new[] { "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-File", Path.Combine(folder, Script) })
        {
            start.ArgumentList.Add(argument);
        }

        Process process;
        try
        {
            process = Process.Start(start)!;
        }
        catch (System.ComponentModel.Win32Exception ex)
        {
            throw new ComponentException($"PowerShell 7 (pwsh) could not be started for its {Script}: {ex.Message}");
        }

        using (process)
        {
            var output = process.StandardOutput.ReadToEndAsync(CancellationToken.None);
            var error = process.StandardError.ReadToEndAsync(CancellationToken.None);
            var timeout = options.Value.ComponentCheckTimeout;
            try
            {
                // The output too: a program the check left running may hold it open.
                await Task.WhenAll(output, error, process.WaitForExitAsync(CancellationToken.None)).WaitAsync(timeout, cancellationToken);
            }
            catch (Exception ex) when (ex is TimeoutException or OperationCanceledException)
            {
                process.Kill(entireProcessTree: true);

                // Until it is gone it holds the component's folder. Not WaitForExitAsync, which returns as soon as there is an exit code,
                // while Windows still takes the process down.
                process.WaitForExit();
                cancellationToken.ThrowIfCancellationRequested();
                throw new ComponentException($"its {Script} did not finish within {timeout.TotalSeconds:0.#} s");
            }

            if (process.ExitCode != 0)
            {
                // The message is at the end, behind the mark PowerShell puts before the lines of an error.
                var said = RepositoryHooks.WithoutColours(await error).Split('\n').Select(l => l.Trim(' ', '|', '\r')).LastOrDefault(l => l.Length > 0);
                throw new ComponentException($"its {Script} failed with exit code {process.ExitCode}{(said is null ? "" : $": {said}")}");
            }

            return await output;
        }
    }

    private static JsonObject? Parse(string text)
    {
        try
        {
            return JsonNode.Parse(text, IgnoreCase) as JsonObject;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static string? Text(JsonNode? value) => Text(value?.ToString());

    private static string? Text(string? value) => value?.Trim() is { Length: > 0 } text ? text : null;

    private sealed class ComponentException(string message) : Exception(message);
}
