using System.Globalization;
using System.Text.RegularExpressions;

namespace Skipestro.Master.Diffs;

/// <summary>A changed file: git's letter for what became of it, and its lines added and removed, none for a binary one.</summary>
public sealed record DiffFile(string Path, string Status, int Added, int Removed, bool Binary);

/// <summary>
/// A row of a file's diff: the head of a hunk (<c>@</c>), a line added (<c>+</c>), removed (<c>-</c>) or kept (a space) with its
/// number, in the base for a removed one, or a remark (empty).
/// </summary>
public sealed record DiffRow(string Kind, int? Number, string Text);

/// <summary>Reads what <c>git diff</c> prints.</summary>
internal static partial class DiffText
{
    /// <summary>How many lines of one file's diff are given; more would only be scrolled past.</summary>
    public const int MaxLines = 20_000;

    /// <summary>The files of <c>git diff --raw --numstat -z --no-renames</c>: a status and a path for each, then the lines added and removed.</summary>
    public static IReadOnlyList<DiffFile> Files(string text)
    {
        var parts = text.Split('\0');
        var files = new List<DiffFile>();
        var places = new Dictionary<string, int>(StringComparer.Ordinal);
        for (var i = 0; i < parts.Length; i++)
        {
            if (parts[i].StartsWith(':'))
            {
                var status = parts[i].Split(' ')[4][..1];
                places[parts[++i]] = files.Count;
                files.Add(new DiffFile(parts[i], status, 0, 0, false));
            }
            else if (parts[i].Split('\t', 3) is [var added, var removed, var path])
            {
                files[places[path]] = files[places[path]] with
                {
                    Added = added == "-" ? 0 : int.Parse(added, CultureInfo.InvariantCulture),
                    Removed = removed == "-" ? 0 : int.Parse(removed, CultureInfo.InvariantCulture),
                    Binary = added == "-",
                };
            }
        }

        return files;
    }

    /// <summary>The rows of one file's diff.</summary>
    public static IReadOnlyList<DiffRow> Rows(string text)
    {
        var lines = (text.EndsWith('\n') ? text[..^1] : text).Split('\n');
        var first = Array.FindIndex(lines, line => line.StartsWith("@@", StringComparison.Ordinal));
        if (first < 0)
        {
            return [new DiffRow("", null, lines.Any(l => l.StartsWith("Binary files", StringComparison.Ordinal)) ? "A binary file." : "No lines changed.")];
        }

        var (before, after) = (0, 0);
        var rows = new List<DiffRow>();
        foreach (var line in lines.Skip(first).Take(MaxLines))
        {
            if (Hunk().Match(line) is { Success: true } hunk)
            {
                before = int.Parse(hunk.Groups[1].ValueSpan, CultureInfo.InvariantCulture);
                after = int.Parse(hunk.Groups[2].ValueSpan, CultureInfo.InvariantCulture);
                rows.Add(new DiffRow("@", null, line));
                continue;
            }

            if (line.StartsWith('\\'))
            {
                rows.Add(new DiffRow("", null, line[2..]));
                continue;
            }

            // Git may be set to leave out the space of an empty line that was kept.
            var (kind, content) = line.Length == 0 ? (" ", "") : (line[..1], line[1..]);
            rows.Add(new DiffRow(kind, kind == "-" ? before : after, content.EndsWith('\r') ? content[..^1] : content));
            before += kind == "+" ? 0 : 1;
            after += kind == "-" ? 0 : 1;
        }

        if (lines.Length - first > MaxLines)
        {
            rows.Add(new DiffRow("", null, $"Only the first {MaxLines} lines are shown."));
        }

        return rows;
    }

    [GeneratedRegex(@"\A@@ -(\d+)(?:,\d+)? \+(\d+)")]
    private static partial Regex Hunk();
}
