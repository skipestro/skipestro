using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace AgentSwarm.Master.Tasks;

/// <summary>Why a task branch got no name from its template, or why a given name was refused.</summary>
public enum BranchNameProblem
{
    /// <summary>The template has a placeholder the task has no value for, such as <c>{issue}</c> of a task without one.</summary>
    MissingPlaceholder,

    /// <summary>More than half of the title's letters are not Latin, so its slug would say little of the task.</summary>
    TitleNotLatin,

    /// <summary>The title leaves nothing for a slug.</summary>
    EmptySlug,

    /// <summary>The name is longer than <see cref="BranchNames.MaxLength"/>.</summary>
    TooLong,

    /// <summary>Git does not take the name as a branch name.</summary>
    Invalid,

    /// <summary>Another task's branch in the same repository already has the name.</summary>
    Taken,
}

/// <summary>
/// A branch name, or why there is none: <paramref name="Reason"/> says it in English for a person, and
/// <paramref name="Rejected"/> is the name that did not fit, where there was one.
/// </summary>
public sealed record BranchNameResult(string? Name, BranchNameProblem? Problem = null, string? Reason = null, string? Rejected = null)
{
    public static BranchNameResult Named(string name) => new(name);

    public static BranchNameResult Refused(BranchNameProblem problem, string reason, string? rejected = null) => new(null, problem, reason, rejected);
}

/// <summary>What a task branch's template is filled from.</summary>
/// <param name="TaskId">The task's id.</param>
/// <param name="Title">The task's title, which the slug is made of.</param>
/// <param name="Issue">The number of the task's issue; null for a task without one.</param>
/// <param name="Repository">The repository's catalog name.</param>
public sealed record BranchFacts(string TaskId, string Title, long? Issue, string Repository);

/// <summary>
/// Names task branches from a template and checks names against git's rules for branch names. A template
/// takes <c>{issue}</c>, <c>{slug}</c> (the title in lower-case Latin letters and digits, words joined by
/// hyphens), <c>{taskId}</c>, <c>{shortId}</c> (its first eight characters) and <c>{repo}</c>.
/// </summary>
public static partial class BranchNames
{
    /// <summary>Longest branch name taken, from a template or given.</summary>
    public const int MaxLength = 100;

    /// <summary>Longest slug; a longer one is cut at the last word boundary that fits.</summary>
    public const int MaxSlugLength = 40;

    /// <summary>The placeholders a template may use.</summary>
    public static IReadOnlySet<string> Placeholders { get; } =
        new HashSet<string>(["issue", "slug", "taskId", "shortId", "repo"], StringComparer.Ordinal);

    /// <summary>The placeholders a template names that are not among <see cref="Placeholders"/>.</summary>
    public static IReadOnlyList<string> UnknownPlaceholders(string template)
    {
        ArgumentNullException.ThrowIfNull(template);
        return PlaceholderPattern().Matches(template)
            .Select(m => m.Groups[1].Value)
            .Where(p => !Placeholders.Contains(p))
            .Distinct(StringComparer.Ordinal)
            .ToList();
    }

    /// <summary>
    /// The name <paramref name="template"/> gives the task's branch, checked as <see cref="Check"/> does; whether
    /// another task has it is for the caller to find out.
    /// </summary>
    public static BranchNameResult FromTemplate(string template, BranchFacts facts)
    {
        ArgumentNullException.ThrowIfNull(template);
        ArgumentNullException.ThrowIfNull(facts);
        var used = PlaceholderPattern().Matches(template).Select(m => m.Groups[1].Value).ToHashSet(StringComparer.Ordinal);
        if (used.Contains("issue") && facts.Issue is null)
        {
            return BranchNameResult.Refused(
                BranchNameProblem.MissingPlaceholder,
                $"the template '{template}' needs {{issue}}, and the task has no issue");
        }

        var slug = "";
        var notLatin = false;
        if (used.Contains("slug"))
        {
            (slug, notLatin) = Slug(facts.Title);
        }

        var name = PlaceholderPattern().Replace(template, m => m.Groups[1].Value switch
        {
            "issue" => facts.Issue!.Value.ToString(CultureInfo.InvariantCulture),
            "slug" => slug,
            "taskId" => facts.TaskId,
            "shortId" => ShortId(facts.TaskId),
            "repo" => facts.Repository,
            _ => m.Value,
        });

        if (notLatin)
        {
            return BranchNameResult.Refused(
                BranchNameProblem.TitleNotLatin,
                slug.Length == 0
                    ? "the title is not in Latin letters, so it gives no slug"
                    : $"most of the title is not in Latin letters, so its slug would say little: '{name}'",
                slug.Length == 0 ? null : name);
        }

        if (used.Contains("slug") && slug.Length == 0)
        {
            return BranchNameResult.Refused(BranchNameProblem.EmptySlug, "the title has no letters or digits for a slug");
        }

        return Check(name);
    }

    /// <summary>
    /// The name of a branch its template cannot name: after the task's issue and title, as far as it has an issue and
    /// the title gives a slug that says something, and its id, which no other task's branch has.
    /// </summary>
    public static string Fallback(BranchFacts facts)
    {
        ArgumentNullException.ThrowIfNull(facts);
        var (slug, notLatin) = Slug(facts.Title);
        string?[] parts = [facts.Issue?.ToString(CultureInfo.InvariantCulture), notLatin ? null : slug, ShortId(facts.TaskId)];
        return $"agent/{string.Join('-', parts.Where(p => !string.IsNullOrEmpty(p)))}";
    }

    private static string ShortId(string taskId) => taskId.Length > 8 ? taskId[..8] : taskId;

    /// <summary>A name given for a branch, as git and this swarm take it: trimmed, no longer than <see cref="MaxLength"/>.</summary>
    public static BranchNameResult Check(string name)
    {
        ArgumentNullException.ThrowIfNull(name);
        name = name.Trim();
        if (name.Length > MaxLength)
        {
            return BranchNameResult.Refused(
                BranchNameProblem.TooLong,
                $"'{name}' is longer than {MaxLength} characters",
                name);
        }

        return InvalidBecause(name) is { } why
            ? BranchNameResult.Refused(BranchNameProblem.Invalid, $"'{name}' is not a valid branch name: {why}", name)
            : BranchNameResult.Named(name);
    }

    /// <summary>The refusal of a name another task's branch in <paramref name="repository"/> already has.</summary>
    public static BranchNameResult Taken(string name, string repository) =>
        BranchNameResult.Refused(BranchNameProblem.Taken, $"'{name}' is already the branch of another task in '{repository}'", name);

    /// <summary>
    /// The title as a slug, and whether more than half of its letters were dropped as not Latin. Words are
    /// runs of Latin letters and digits, lower-cased and joined by hyphens.
    /// </summary>
    internal static (string Slug, bool NotLatin) Slug(string title)
    {
        var letters = 0;
        var dropped = 0;
        var words = new List<string>();
        var word = new StringBuilder();
        foreach (var c in title)
        {
            if (char.IsLetter(c))
            {
                letters++;
            }

            if (char.IsAsciiLetterOrDigit(c))
            {
                word.Append(char.ToLowerInvariant(c));
                continue;
            }

            if (char.IsLetter(c))
            {
                dropped++;
            }

            if (word.Length > 0)
            {
                words.Add(word.ToString());
                word.Clear();
            }
        }

        if (word.Length > 0)
        {
            words.Add(word.ToString());
        }

        var slug = new StringBuilder();
        foreach (var next in words)
        {
            var length = slug.Length == 0 ? next.Length : slug.Length + 1 + next.Length;
            if (length > MaxSlugLength)
            {
                // A first word longer than the slug may be is cut, not dropped.
                if (slug.Length == 0)
                {
                    slug.Append(next.AsSpan(0, MaxSlugLength));
                }

                break;
            }

            if (slug.Length > 0)
            {
                slug.Append('-');
            }

            slug.Append(next);
        }

        return (slug.ToString(), dropped * 2 > letters);
    }

    /// <summary>Why git's <c>check-ref-format --branch</c> would refuse the name, or null if it would not.</summary>
    private static string? InvalidBecause(string name)
    {
        if (name.Length == 0)
        {
            return "it is empty";
        }

        if (name == "@")
        {
            return "it is '@'";
        }

        if (name.StartsWith('-'))
        {
            return "it starts with '-'";
        }

        if (name.StartsWith('/') || name.EndsWith('/') || name.Contains("//", StringComparison.Ordinal))
        {
            return "it has an empty part between slashes";
        }

        if (name.EndsWith('.'))
        {
            return "it ends with '.'";
        }

        if (name.Contains("..", StringComparison.Ordinal))
        {
            return "it contains '..'";
        }

        if (name.Contains("@{", StringComparison.Ordinal))
        {
            return "it contains '@{'";
        }

        foreach (var c in name)
        {
            if (char.IsControl(c))
            {
                return "it contains a control character";
            }

            if (" ~^:?*[\\".Contains(c, StringComparison.Ordinal))
            {
                return c == ' ' ? "it contains a space" : $"it contains '{c}'";
            }
        }

        foreach (var part in name.Split('/'))
        {
            if (part.StartsWith('.'))
            {
                return "a part of it starts with '.'";
            }

            if (part.EndsWith(".lock", StringComparison.Ordinal))
            {
                return "a part of it ends with '.lock'";
            }
        }

        return null;
    }

    [GeneratedRegex(@"\{(\w+)\}")]
    private static partial Regex PlaceholderPattern();
}
