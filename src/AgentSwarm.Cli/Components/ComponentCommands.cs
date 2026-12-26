namespace AgentSwarm.Cli.Components;

/// <summary>Publishes the components workers can be given, and shows what is published.</summary>
internal sealed class ComponentCommands(ITerminal terminal, ComponentLibrary library, ComponentKeys keys, TimeProvider timeProvider)
{
    public async Task PublishAsync(string folder, bool yes, CancellationToken cancellationToken)
    {
        var packages = ComponentPackage.ReadAll(folder);
        ComponentIndex? before = null;
        try
        {
            before = await library.ReadAsync(cancellationToken);
        }
        catch (CliException ex)
        {
            terminal.Write(ex.Message);
            Confirm("Put yours in their place?");
        }

        var gone = (before?.Components ?? []).Where(c => packages.All(p => p.Component.Name != c.Name)).Select(c => c.Name).ToList();
        if (gone.Count > 0)
        {
            terminal.Write($"Published now, but not in {folder}: {string.Join(", ", gone)}.");
            Confirm("Take them out?");
        }

        await library.PublishAsync(
            packages,
            timeProvider.GetUtcNow(),
            key => terminal.Write($"Made the key components are signed with: {key}. Whoever has it can run programs on your workers; keep a copy in a safe place."),
            cancellationToken);
        foreach (var (component, _) in packages)
        {
            var known = before?.Find(component.Name);
            terminal.Write($"{component.Name}: {(known is null ? "new" : known.Sha256 == component.Sha256 ? "unchanged" : "changed")}");
        }

        void Confirm(string question)
        {
            if (!yes && !terminal.Confirm(question))
            {
                throw new CliException("Nothing was published; --yes answers for you.");
            }
        }
    }

    public async Task ListAsync(CancellationToken cancellationToken)
    {
        if (await library.ReadAsync(cancellationToken) is not { } index)
        {
            terminal.Write("No components are published: do so with 'agentswarm components publish <folder>'.");
            return;
        }

        terminal.Write($"Published {index.PublishedAt.ToLocalTime():yyyy-MM-dd HH:mm}:");
        var width = index.Components.Max(c => c.Name.Length);
        foreach (var component in index.Components)
        {
            terminal.Write($"  {component.Name.PadRight(width)}  {component.Definition.Description}".TrimEnd());
            foreach (var (name, parameter) in component.Definition.AllParameters)
            {
                var kind = parameter.Secret ? "asked for" : parameter.Default is { } value ? $"default {value}" : parameter.Optional ? "optional" : "required";
                terminal.Write($"  {new string(' ', width)}    {name} ({kind}) {parameter.Description}".TrimEnd());
            }
        }
    }

    public void Trust(string file) => terminal.Write($"Components signed with this key are trusted from now on: {keys.Trust(file)}");
}
