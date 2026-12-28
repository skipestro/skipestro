using System.Text.RegularExpressions;
using Skipestro.Contracts;
using Skipestro.Master.Tasks;

namespace Skipestro.Master.Catalog;

/// <summary>What a catalog has to be like for tasks to work with it.</summary>
internal static partial class CatalogRules
{
    /// <summary>What refers to what is not there, or requires what no component can be called.</summary>
    public static IReadOnlyList<string> Errors(CatalogContent catalog, IReadOnlyCollection<string> forgeTypes)
    {
        var errors = new List<string>();
        foreach (var (name, forge) in catalog.Forges)
        {
            if (!forgeTypes.Contains(forge.Type, StringComparer.OrdinalIgnoreCase))
            {
                errors.Add($"Forge '{name}' is of type '{forge.Type}'; supported: {string.Join(", ", forgeTypes.Order(StringComparer.Ordinal))}.");
            }

            if (!Uri.TryCreate(forge.Url, UriKind.Absolute, out var url) || (url.Scheme != Uri.UriSchemeHttp && url.Scheme != Uri.UriSchemeHttps))
            {
                errors.Add($"Forge '{name}': '{forge.Url}' is not an http or https address.");
            }

            errors.AddRange(AuthorErrors($"Forge '{name}'", forge));
        }

        foreach (var (name, repository) in catalog.Repositories)
        {
            var where = $"Repository '{name}'";
            if (!string.IsNullOrEmpty(repository.Forge))
            {
                if (!catalog.Forges.ContainsKey(repository.Forge))
                {
                    errors.Add($"{where} refers to forge '{repository.Forge}', which is not configured.");
                }

                if (string.IsNullOrEmpty(repository.Project))
                {
                    errors.Add($"{where} is on forge '{repository.Forge}' but names no project.");
                }
            }

            errors.AddRange(RequirementErrors(where, repository.Requires));
            if (!string.IsNullOrWhiteSpace(repository.BranchTemplate))
            {
                errors.AddRange(TemplateErrors($"{where}: branch template", repository.BranchTemplate));
            }
        }

        foreach (var (name, workspace) in catalog.Workspaces)
        {
            errors.AddRange(WorkspaceErrors(catalog, $"Workspace '{name}'", workspace));
        }

        foreach (var (name, project) in catalog.Projects)
        {
            errors.AddRange(project.Repositories.Where(r => !catalog.Repositories.ContainsKey(r)).Select(r => $"Project '{name}': the repository '{r}' is not in the catalog."));
            errors.AddRange(project.Workspaces.Where(w => !catalog.Workspaces.ContainsKey(w)).Select(w => $"Project '{name}': the workspace '{w}' is not in the catalog."));
        }

        return errors;
    }

    /// <summary>What is wrong with a template of branch names.</summary>
    public static IEnumerable<string> TemplateErrors(string where, string template)
    {
        if (string.IsNullOrWhiteSpace(template))
        {
            yield return $"{where} is empty.";
            yield break;
        }

        foreach (var unknown in BranchNames.UnknownPlaceholders(template))
        {
            yield return $"{where}: '{{{unknown}}}' is not a placeholder; use {string.Join(", ", BranchNames.Placeholders.Select(p => $"{{{p}}}"))}.";
        }
    }

    /// <summary>A name is a folder on the workers, a key of their settings and a part of labels.</summary>
    public static bool IsName(string name) => Name().IsMatch(name);

    /// <summary>A project's name is only for people. Without a slash, which separates it from what is in it in Herdr's names, and would in an address.</summary>
    public static bool IsProjectName(string name) =>
        name.Length <= 60 && name == name.Trim() && name.Any(char.IsLetterOrDigit) && !name.Any(c => c is '/' or '\\' || char.IsControl(c));

    /// <summary>Git takes the author as <c>name &lt;address&gt;</c> on one line.</summary>
    private static IEnumerable<string> AuthorErrors(string where, ForgeOptions forge)
    {
        if (string.IsNullOrEmpty(forge.AuthorName) != string.IsNullOrEmpty(forge.AuthorEmail))
        {
            yield return $"{where}: the author of commits needs both a name and an e-mail address.";
        }

        if (forge.AuthorName?.Any(c => c is '<' or '>' || char.IsControl(c)) == true)
        {
            yield return $"{where}: '{forge.AuthorName}' cannot be the name commits are by.";
        }

        if (!string.IsNullOrEmpty(forge.AuthorEmail) && !Email().IsMatch(forge.AuthorEmail))
        {
            yield return $"{where}: '{forge.AuthorEmail}' is not an e-mail address.";
        }
    }

    private static IEnumerable<string> WorkspaceErrors(CatalogContent catalog, string where, CatalogWorkspace workspace)
    {
        if (!catalog.Repositories.ContainsKey(workspace.Root))
        {
            yield return $"{where}: root '{workspace.Root}' is not in the catalog.";
        }

        var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (member, path) in workspace.Members)
        {
            if (!catalog.Repositories.ContainsKey(member))
            {
                yield return $"{where}: member '{member}' is not in the catalog.";
            }

            if (member == workspace.Root)
            {
                yield return $"{where}: the root cannot be a member too.";
            }

            if (!IsInnerPath(path))
            {
                yield return $"{where}: member '{member}' needs a relative folder inside the root, not '{path}'.";
            }
            else if (!paths.Add(path.Replace('\\', '/').Trim('/')))
            {
                yield return $"{where}: two members share the folder '{path}'.";
            }
        }

        foreach (var error in RequirementErrors(where, workspace.Requires))
        {
            yield return error;
        }
    }

    private static IEnumerable<string> RequirementErrors(string where, List<string> requires) =>
        requires
            .Where(component => !ComponentName.IsValid(component))
            .Select(component => $"{where}: '{component}' cannot be the name of a component; use lower-case letters, digits, '.', '_' and '-'.");

    private static bool IsInnerPath(string path) =>
        !string.IsNullOrWhiteSpace(path)
        && !Path.IsPathRooted(path)
        && !path.Replace('\\', '/').Split('/').Any(segment => segment is ".." or ".");

    [GeneratedRegex(@"\A[A-Za-z0-9_][A-Za-z0-9._-]*\z")]
    private static partial Regex Name();

    [GeneratedRegex(@"\A[^\s<>@]+@[^\s<>@]+\z")]
    private static partial Regex Email();
}
