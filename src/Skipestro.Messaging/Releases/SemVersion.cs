using System.Diagnostics.CodeAnalysis;
using System.Globalization;

namespace Skipestro.Messaging.Releases;

/// <summary>Orders versions as Semantic Versioning does; what follows a '+' counts for nothing.</summary>
public sealed class SemVersion
{
    private readonly int[] _numbers;
    private readonly string[] _pre;

    private SemVersion(int[] numbers, string[] pre, string text) => (_numbers, _pre, Text) = (numbers, pre, text);

    /// <summary>The version without what follows the '+'.</summary>
    public string Text { get; }

    public static bool TryParse(string? value, [NotNullWhen(true)] out SemVersion? version)
    {
        version = null;
        var text = value?.Split('+')[0] ?? "";
        var dash = text.IndexOf('-', StringComparison.Ordinal);
        var parts = (dash < 0 ? text : text[..dash]).Split('.');
        var pre = dash < 0 ? [] : text[(dash + 1)..].Split('.');
        var numbers = new int[3];
        if (parts.Length != 3
            || !parts.Select((p, i) => int.TryParse(p, NumberStyles.None, CultureInfo.InvariantCulture, out numbers[i])).All(ok => ok)
            // It names a folder too.
            || pre.Any(p => p.Length == 0 || !p.All(c => char.IsAsciiLetterOrDigit(c) || c == '-')))
        {
            return false;
        }

        version = new SemVersion(numbers, pre, text);
        return true;
    }

    /// <summary>Whether <paramref name="version"/> is older than <paramref name="than"/>; false if either is no version.</summary>
    public static bool IsOlder(string? version, string? than) =>
        TryParse(version, out var a) && TryParse(than, out var b) && a.CompareTo(b) < 0;

    public static bool AreSame(string? one, string? other) =>
        TryParse(one, out var a) && TryParse(other, out var b) && a.CompareTo(b) == 0;

    /// <summary>The texts of versions, the newest first.</summary>
    public static List<string> NewestFirst(IEnumerable<SemVersion> versions) =>
        [.. versions.Order(Comparer<SemVersion>.Create((a, b) => b.CompareTo(a))).Select(v => v.Text)];

    private int CompareTo(SemVersion other)
    {
        for (var i = 0; i < 3; i++)
        {
            if (_numbers[i] != other._numbers[i])
            {
                return _numbers[i].CompareTo(other._numbers[i]);
            }
        }

        // A pre-release comes before the release itself.
        if (_pre.Length == 0 || other._pre.Length == 0)
        {
            return other._pre.Length.CompareTo(_pre.Length);
        }

        for (var i = 0; i < Math.Min(_pre.Length, other._pre.Length); i++)
        {
            var mine = int.TryParse(_pre[i], NumberStyles.None, CultureInfo.InvariantCulture, out var a);
            var theirs = int.TryParse(other._pre[i], NumberStyles.None, CultureInfo.InvariantCulture, out var b);
            var order = (mine, theirs) switch
            {
                (true, true) => a.CompareTo(b),
                (true, false) => -1,
                (false, true) => 1,
                _ => string.CompareOrdinal(_pre[i], other._pre[i]),
            };
            if (order != 0)
            {
                return order;
            }
        }

        return _pre.Length.CompareTo(other._pre.Length);
    }

    public override string ToString() => Text;
}
