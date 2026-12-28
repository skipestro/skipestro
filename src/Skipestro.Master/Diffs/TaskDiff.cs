using Dapper;
using Skipestro.Master.Catalog;
using Skipestro.Messaging.Sqlite;

namespace Skipestro.Master.Diffs;

/// <summary>What a task changed in a repository, as of the commit it last pushed there.</summary>
public sealed record ChangedFiles(string CommitSha, IReadOnlyList<DiffFile> Files);

/// <summary>Shows what a task pushed against its base branch, from the master's own clone.</summary>
public sealed class TaskDiff(SqliteDatabase database, ICatalog catalog, GitClones clones)
{
    /// <summary>The files a task changed in a repository, fetched first; null if it pushed nothing there.</summary>
    /// <exception cref="GitException">They cannot be had.</exception>
    public async Task<ChangedFiles?> ListAsync(string taskId, string repository, CancellationToken cancellationToken)
    {
        if (await FindAsync(taskId, repository, cancellationToken) is not { } commit)
        {
            return null;
        }

        await clones.FetchAsync(commit, cancellationToken);
        var listed = await clones.ReadAsync(repository, ["diff", "--raw", "--numstat", "-z", "--no-renames", "--no-ext-diff", Range(commit)], cancellationToken);
        return new ChangedFiles(commit.CommitSha, DiffText.Files(listed));
    }

    /// <summary>
    /// The diff of one of those files, from what is fetched already; null if <paramref name="commitSha"/> is not what the task last pushed
    /// there, so that nobody takes its lines for those of another commit.
    /// </summary>
    /// <exception cref="GitException">It cannot be had.</exception>
    public async Task<IReadOnlyList<DiffRow>?> ReadAsync(string taskId, string repository, string commitSha, string path, CancellationToken cancellationToken)
    {
        if (await FindAsync(taskId, repository, cancellationToken) is not { } commit || commit.CommitSha != commitSha)
        {
            return null;
        }

        var shown = await clones.ReadAsync(
            repository,
            ["--literal-pathspecs", "diff", "--no-renames", "--no-ext-diff", "--no-textconv", "--no-color", Range(commit), "--", path],
            cancellationToken);
        return DiffText.Rows(shown);
    }

    // Three dots: what the branch changed since it left its base, whatever happened on the base since.
    private static string Range(PushedCommit commit) => $"{GitClones.BaseRef(commit.BaseBranch)}...{commit.CommitSha}";

    private async Task<PushedCommit?> FindAsync(string taskId, string repository, CancellationToken cancellationToken)
    {
        await using var connection = await database.OpenAsync(cancellationToken);
        var row = await connection.QuerySingleOrDefaultAsync<ChangeRow>(
            """
            SELECT c.branch AS Branch, r.base_branch AS BaseBranch, c.commit_sha AS CommitSha, c.pr_number AS PullRequest
            FROM task_changes c
            LEFT JOIN task_repositories r ON r.task_id = c.task_id AND r.repository = c.repository
            WHERE c.task_id = @taskId AND c.repository = @repository
            """,
            new { taskId, repository });
        if (row is null)
        {
            return null;
        }

        var baseBranch = row.BaseBranch ?? catalog.Current.Repositories.GetValueOrDefault(repository)?.BaseBranch
            ?? throw new GitException($"The repository '{repository}' is not in the catalog, so its base branch is not known.");
        return new PushedCommit(repository, row.Branch, baseBranch, row.CommitSha, row.PullRequest);
    }

    private sealed class ChangeRow
    {
        public string Branch { get; init; } = "";
        public string? BaseBranch { get; init; }
        public string CommitSha { get; init; } = "";
        public long? PullRequest { get; init; }
    }
}
