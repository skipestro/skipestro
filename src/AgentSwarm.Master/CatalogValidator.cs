using AgentSwarm.Contracts;
using Microsoft.Extensions.Options;

namespace AgentSwarm.Master;

/// <summary>Refuses to start with a catalog whose workspaces refer to what is not there, or that requires what no component can be called.</summary>
public sealed class CatalogValidator : IValidateOptions<MasterOptions>
{
    public ValidateOptionsResult Validate(string? name, MasterOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        var errors = new List<string>();
        foreach (var (workspaceName, workspace) in options.Workspaces)
        {
            var where = $"Workspace '{workspaceName}'";
            if (!options.Repositories.ContainsKey(workspace.Root))
            {
                errors.Add($"{where}: root '{workspace.Root}' is not in the catalog.");
            }

            var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var (member, path) in workspace.Members)
            {
                if (!options.Repositories.ContainsKey(member))
                {
                    errors.Add($"{where}: member '{member}' is not in the catalog.");
                }

                if (member == workspace.Root)
                {
                    errors.Add($"{where}: the root cannot be a member too.");
                }

                if (!IsInnerPath(path))
                {
                    errors.Add($"{where}: member '{member}' needs a relative folder inside the root, not '{path}'.");
                }
                else if (!paths.Add(path.Replace('\\', '/').Trim('/')))
                {
                    errors.Add($"{where}: two members share the folder '{path}'.");
                }
            }

            errors.AddRange(RequirementErrors(where, workspace.Requires));
            errors.AddRange(workspace.DefaultMembers
                .Where(m => !workspace.Members.ContainsKey(m))
                .Select(m => $"{where}: default member '{m}' is not a member."));
            foreach (var (member, needs) in workspace.TestDependencies)
            {
                errors.AddRange(needs.Prepend(member)
                    .Where(m => !workspace.Members.ContainsKey(m))
                    .Select(m => $"{where}: test dependency '{m}' is not a member."));
            }
        }

        errors.AddRange(TemplateErrors("Master:BranchTemplate", options.BranchTemplate));
        foreach (var (repositoryName, repository) in options.Repositories)
        {
            errors.AddRange(RequirementErrors($"Repository '{repositoryName}'", repository.Requires));
            if (!string.IsNullOrWhiteSpace(repository.BranchTemplate))
            {
                errors.AddRange(TemplateErrors($"Repository '{repositoryName}': branch template", repository.BranchTemplate));
            }

            if (string.IsNullOrWhiteSpace(repository.Workspace))
            {
                continue;
            }

            if (!options.Workspaces.TryGetValue(repository.Workspace, out var home))
            {
                errors.Add($"Repository '{repositoryName}': workspace '{repository.Workspace}' does not exist.");
            }
            else if (home.Root != repositoryName && !home.Members.ContainsKey(repositoryName))
            {
                errors.Add($"Repository '{repositoryName}' is neither the root nor a member of its workspace '{repository.Workspace}'.");
            }
        }

        return errors.Count > 0 ? ValidateOptionsResult.Fail(errors) : ValidateOptionsResult.Success;
    }

    private static IEnumerable<string> RequirementErrors(string where, List<string> requires) =>
        requires
            .Where(component => !ComponentName.IsValid(component))
            .Select(component => $"{where}: '{component}' cannot be the name of a component; use lower-case letters, digits, '.', '_' and '-'.");

    private static IEnumerable<string> TemplateErrors(string where, string template)
    {
        if (string.IsNullOrWhiteSpace(template))
        {
            yield return $"{where} is empty.";
            yield break;
        }

        foreach (var unknown in Tasks.BranchNames.UnknownPlaceholders(template))
        {
            yield return $"{where}: '{{{unknown}}}' is not a placeholder; use {string.Join(", ", Tasks.BranchNames.Placeholders.Select(p => $"{{{p}}}"))}.";
        }
    }

    private static bool IsInnerPath(string path) =>
        !string.IsNullOrWhiteSpace(path)
        && !Path.IsPathRooted(path)
        && !path.Replace('\\', '/').Split('/').Any(segment => segment is ".." or ".");
}
