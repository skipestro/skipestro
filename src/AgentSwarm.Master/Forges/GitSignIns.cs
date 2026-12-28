using AgentSwarm.Contracts;
using AgentSwarm.Forges;
using AgentSwarm.Master.Tasks;
using AgentSwarm.Messaging.Sqlite;
using Dapper;

namespace AgentSwarm.Master.Forges;

/// <summary>
/// Gives workers what git signs in with to a forge that makes such for a single repository: only for a repository of a task the worker is at
/// work on, and anew each time, so that nothing of it need be kept.
/// </summary>
public sealed class GitSignIns(SqliteDatabase database, IForgeRegistry forges, ILogger<GitSignIns> logger)
{
    public async Task<GitSignInReply> GiveAsync(string workerId, GitSignInRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (!await WorksOnAsync(workerId, request, cancellationToken))
        {
            logger.LogWarning("Worker {WorkerId} asked to sign in to {Repository} for task {TaskId}, which it is not at work on; refused.", workerId, request.Repository, request.TaskId);
            return new GitSignInReply(Refusal: $"This worker is not at work on a task {request.TaskId} with the repository '{request.Repository}'.");
        }

        if (forges.Find(request.Repository) is not { } repository)
        {
            return new GitSignInReply();
        }

        try
        {
            if (await repository.Forge.SignInToGitAsync(repository.Project, cancellationToken) is not { } signIn)
            {
                return new GitSignInReply();
            }

            logger.LogInformation("Gave worker {WorkerId} a token for {Repository}, for task {TaskId}.", workerId, request.Repository, request.TaskId);
            return new GitSignInReply(signIn.Site, signIn.UserName, signIn.Password);
        }
        catch (ForgeException ex)
        {
            logger.LogWarning("There is no token for {Repository} to give worker {WorkerId}: {Reason}", request.Repository, workerId, ex.Message);
            return ex.Refused ? new GitSignInReply(Refusal: ex.Message) : new GitSignInReply(Unavailable: ex.Message);
        }
    }

    private async Task<bool> WorksOnAsync(string workerId, GitSignInRequest request, CancellationToken cancellationToken)
    {
        await using var connection = await database.OpenAsync(cancellationToken);
        return await connection.ExecuteScalarAsync<bool>(
            """
            SELECT EXISTS (
                SELECT 1 FROM tasks t
                JOIN task_sessions s ON s.task_id = t.id AND s.ended_at IS NULL
                JOIN task_repositories r ON r.task_id = t.id
                WHERE t.id = @TaskId AND r.repository = @Repository AND s.worker_id = @workerId AND t.status IN @working)
            """,
            new { request.TaskId, request.Repository, workerId, working = SwarmTaskStatus.OccupyingWorker });
    }
}
