using System.Data;
using System.Globalization;
using System.Text;
using System.Text.Json;
using AgentSwarm.Contracts;
using AgentSwarm.Messaging;
using AgentSwarm.Messaging.Sqlite;
using Dapper;

namespace AgentSwarm.Master.Tasks;

/// <summary>
/// A question the agent asked a person in one round of a task, with the answer once given: the ids of the chosen
/// options and an optional note. A <see cref="QuestionKind.BranchName"/> question names the task branch in
/// <paramref name="Repository"/>, and its note is the person's own name for it.
/// </summary>
public sealed record QuestionView(
    int Round,
    string Id,
    string Question,
    string? Context,
    bool MultiSelect,
    IReadOnlyList<QuestionOption> Options,
    DateTimeOffset AskedAt,
    IReadOnlyList<string>? Chosen,
    string? Note,
    DateTimeOffset? AnsweredAt,
    QuestionKind Kind = QuestionKind.Choice,
    string? Repository = null)
{
    public bool IsOpen => AnsweredAt is null;

    public bool NamesBranch => Kind == QuestionKind.BranchName;

    /// <summary>The branch name an answer to this question gives: the person's own, else the chosen option's.</summary>
    public string? BranchNameOf(QuestionAnswer answer)
    {
        ArgumentNullException.ThrowIfNull(answer);
        return answer.Note ?? Options.FirstOrDefault(o => answer.Chosen?.Contains(o.Id) == true)?.Label;
    }
}

/// <summary>A person's answer to one question: the ids of the options they chose, and a note if they wrote one.</summary>
public sealed record QuestionAnswer(string QuestionId, IReadOnlyList<string> Chosen, string? Note = null);

/// <summary>What became of a person's answers.</summary>
public enum AnswerOutcome
{
    /// <summary>The answers went to the task's session, or the task was queued with them.</summary>
    Sent,
    NotFound,

    /// <summary>The task waits for no answers.</summary>
    NotAwaiting,

    /// <summary>The answers do not fit the questions; the error says how.</summary>
    Invalid,
}

public sealed record AnswerResult(AnswerOutcome Outcome, string? Error = null);

/// <summary>
/// The questions the agent asks a person, by round, and the answers that carry the task on. The answers continue
/// the task's session on its worker; a task whose worker has left the swarm is queued with them for a new session.
/// </summary>
public sealed class TaskQuestions(SqliteDatabase database, Outbox outbox, TimeProvider timeProvider)
{
    // Heads the answers in a new session's prompt, since the worker that held the asking session is gone.
    internal const string AnswersForNewSession =
        "An earlier session of this task asked a person questions, and its worker has since left the swarm, so its work was not kept. ";

    /// <summary>Records the questions of a new round, the one after the task's latest.</summary>
    internal static async Task AddAsync(IDbTransaction transaction, string taskId, IReadOnlyList<AgentQuestion> questions, DateTimeOffset at)
    {
        var connection = transaction.Connection!;
        var round = await connection.ExecuteScalarAsync<long>(
            "SELECT COALESCE(MAX(round), 0) + 1 FROM task_questions WHERE task_id = @taskId",
            new { taskId },
            transaction);
        var unnamed = (await connection.QueryAsync<string>(
            "SELECT repository FROM task_repositories WHERE task_id = @taskId AND branch IS NULL",
            new { taskId },
            transaction)).ToHashSet(StringComparer.Ordinal);
        for (var position = 0; position < questions.Count; position++)
        {
            var question = questions[position];

            // Only a branch that has no name is named by an answer; any other question is a plain choice.
            var namesBranch = question.Kind == QuestionKind.BranchName && question.Repository is { } repository && unnamed.Contains(repository);
            await connection.ExecuteAsync(
                """
                INSERT INTO task_questions (task_id, round, position, question_id, question, context, multi_select, options, asked_at, kind, repository)
                VALUES (@taskId, @round, @position, @Id, @Question, @Context, @multiSelect, @options, @at, @kind, @repository)
                """,
                new
                {
                    taskId,
                    round,
                    position,
                    question.Id,
                    question.Question,
                    question.Context,
                    multiSelect = question.MultiSelect && !namesBranch ? 1 : 0,
                    options = JsonSerializer.Serialize(question.Options, ProtocolJson.Options),
                    at = at.ToString("O"),
                    kind = namesBranch ? BranchNameKind : ChoiceKind,
                    repository = namesBranch ? question.Repository : null,
                },
                transaction);
        }
    }

    private const string ChoiceKind = "choice";
    private const string BranchNameKind = "branch_name";

    /// <summary>Every question of a task, the latest round first, in the order the agent asked them.</summary>
    public async Task<IReadOnlyList<QuestionView>> ListAsync(string taskId, CancellationToken cancellationToken)
    {
        await using var connection = await database.OpenAsync(cancellationToken);
        return await ListAsync(connection, null, taskId);
    }

    /// <summary>
    /// Answers the open questions of a task waiting for answers, all at once, and carries the task on with them:
    /// in its session on its worker, or queued for a new session if the worker has left the swarm.
    /// </summary>
    public async Task<AnswerResult> AnswerAsync(string taskId, IReadOnlyList<QuestionAnswer> answers, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(answers);
        await using var connection = await database.OpenAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        var task = await connection.QuerySingleOrDefaultAsync<TaskRow>(
            "SELECT status AS Status, worker_id AS WorkerId FROM tasks WHERE id = @taskId",
            new { taskId },
            transaction);
        if (task is null)
        {
            return new AnswerResult(AnswerOutcome.NotFound);
        }

        var open = (await ListAsync(connection, transaction, taskId)).Where(q => q.IsOpen).ToList();
        if (task.Status != SwarmTaskStatus.AwaitingAnswer || open.Count == 0)
        {
            return new AnswerResult(AnswerOutcome.NotAwaiting);
        }

        if (Check(open, answers) is { } error)
        {
            return new AnswerResult(AnswerOutcome.Invalid, error);
        }

        var now = timeProvider.GetUtcNow();
        var given = open.Select(q => (Question: q, Answer: Normalize(answers.Single(a => a.QuestionId == q.Id)))).ToList();
        var branches = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (question, answer) in given.Where(g => g.Question.NamesBranch))
        {
            var named = BranchNames.Check(question.BranchNameOf(answer) ?? "");
            if (named.Name is { } name && await TaskStore.IsBranchTakenAsync(transaction, question.Repository!, name))
            {
                named = BranchNames.Taken(name, question.Repository!);
            }

            if (named.Name is null)
            {
                return new AnswerResult(AnswerOutcome.Invalid, $"Branch for '{question.Repository}': {named.Reason}.");
            }

            branches[question.Repository!] = named.Name;
        }

        foreach (var (repository, branch) in branches)
        {
            await connection.ExecuteAsync(
                "UPDATE task_repositories SET branch = @branch, branch_reason = NULL WHERE task_id = @taskId AND repository = @repository",
                new { branch, taskId, repository },
                transaction);
        }

        foreach (var (question, answer) in given)
        {
            await connection.ExecuteAsync(
                """
                UPDATE task_questions SET chosen = @chosen, note = @Note, answered_at = @now
                WHERE task_id = @taskId AND round = @Round AND question_id = @Id
                """,
                new { chosen = JsonSerializer.Serialize(answer.Chosen), answer.Note, now = now.ToString("O"), taskId, question.Round, question.Id },
                transaction);
        }

        var message = AnswerMessage(given);
        await TaskEvents.AddAsync(transaction, taskId, TaskEvents.Answered, message, now);
        if (task.WorkerId is { } workerId)
        {
            await connection.ExecuteAsync(
                "UPDATE tasks SET status = @assigned, error = NULL, updated_at = @now WHERE id = @taskId",
                new { assigned = SwarmTaskStatus.Assigned, now = now.ToString("O"), taskId },
                transaction);
            await outbox.EnqueueAsync(
                transaction,
                Subjects.WorkerCommands(workerId),
                MessageTypes.ContinueTask,
                taskId,
                new ContinueTask(taskId, message, branches.Count == 0 ? null : branches));
        }
        else
        {
            await connection.ExecuteAsync(
                "UPDATE tasks SET status = @queued, session_id = NULL, error = NULL, pending_message = @pending, updated_at = @now WHERE id = @taskId",
                new { queued = SwarmTaskStatus.Queued, pending = AnswersForNewSession + message, now = now.ToString("O"), taskId },
                transaction);
        }

        await transaction.CommitAsync(cancellationToken);
        outbox.NotifyEnqueued();
        return new AnswerResult(AnswerOutcome.Sent);
    }

    /// <summary>
    /// What the session is told: each question with the labels of the chosen options and the note, and each branch
    /// name chosen.
    /// </summary>
    internal static string AnswerMessage(IEnumerable<(QuestionView Question, QuestionAnswer Answer)> given)
    {
        var message = new StringBuilder("A person answered your questions:\n");
        foreach (var (question, answer) in given)
        {
            if (question.NamesBranch)
            {
                message.Append(CultureInfo.InvariantCulture, $"\n- The task branch in `{question.Repository}` is named `{question.BranchNameOf(answer)?.Trim()}`; your work is on it.\n");
                continue;
            }

            var labels = question.Options.Where(o => answer.Chosen.Contains(o.Id)).Select(o => o.Label).ToList();
            message.Append(CultureInfo.InvariantCulture, $"\n- {question.Question}\n  Answer: {(labels.Count == 0 ? "none of the options" : string.Join("; ", labels))}\n");
            if (answer.Note is not null)
            {
                message.Append(CultureInfo.InvariantCulture, $"  Note: {answer.Note}\n");
            }
        }

        return message.Append("\nCarry on with the task with these decisions.").ToString();
    }

    /// <summary>Why the answers do not fit the open questions, or null if they do.</summary>
    private static string? Check(IReadOnlyList<QuestionView> open, IReadOnlyList<QuestionAnswer> answers)
    {
        if (answers.Select(a => a.QuestionId).Distinct(StringComparer.Ordinal).Count() != answers.Count)
        {
            return "A question is answered more than once.";
        }

        if (answers.FirstOrDefault(a => open.All(q => q.Id != a.QuestionId)) is { } stray)
        {
            return $"'{stray.QuestionId}' is not an open question of the task.";
        }

        foreach (var question in open)
        {
            var answer = answers.FirstOrDefault(a => a.QuestionId == question.Id);
            if (answer is null)
            {
                return $"'{question.Id}' is not answered.";
            }

            var chosen = answer.Chosen ?? [];
            if (chosen.FirstOrDefault(c => question.Options.All(o => o.Id != c)) is { } unknown)
            {
                return $"'{unknown}' is not an option of '{question.Id}'.";
            }

            if (!question.MultiSelect && chosen.Distinct(StringComparer.Ordinal).Count() != 1)
            {
                return $"'{question.Id}' takes exactly one option.";
            }
        }

        return null;
    }

    private static QuestionAnswer Normalize(QuestionAnswer answer) => answer with
    {
        Chosen = (answer.Chosen ?? []).Distinct(StringComparer.Ordinal).ToList(),
        Note = string.IsNullOrWhiteSpace(answer.Note) ? null : answer.Note.Trim(),
    };

    private static async Task<IReadOnlyList<QuestionView>> ListAsync(IDbConnection connection, IDbTransaction? transaction, string taskId)
    {
        var rows = await connection.QueryAsync<QuestionRow>(
            """
            SELECT round AS Round, question_id AS Id, question AS Question, context AS Context, multi_select AS MultiSelect,
                   options AS Options, asked_at AS AskedAt, chosen AS Chosen, note AS Note, answered_at AS AnsweredAt,
                   kind AS Kind, repository AS Repository
            FROM task_questions
            WHERE task_id = @taskId
            ORDER BY round DESC, position
            """,
            new { taskId },
            transaction);
        return rows.Select(r => new QuestionView(
                (int)r.Round,
                r.Id,
                r.Question,
                r.Context,
                r.MultiSelect != 0,
                JsonSerializer.Deserialize<List<QuestionOption>>(r.Options, ProtocolJson.Options) ?? [],
                Parse(r.AskedAt),
                r.Chosen is null ? null : JsonSerializer.Deserialize<List<string>>(r.Chosen),
                r.Note,
                r.AnsweredAt is null ? null : Parse(r.AnsweredAt),
                r.Kind == BranchNameKind ? QuestionKind.BranchName : QuestionKind.Choice,
                r.Repository))
            .ToList();
    }

    private static DateTimeOffset Parse(string time) => DateTimeOffset.Parse(time, CultureInfo.InvariantCulture);

    private sealed class TaskRow
    {
        public string Status { get; init; } = "";
        public string? WorkerId { get; init; }
    }

    private sealed class QuestionRow
    {
        public long Round { get; init; }
        public string Id { get; init; } = "";
        public string Question { get; init; } = "";
        public string? Context { get; init; }
        public long MultiSelect { get; init; }
        public string Options { get; init; } = "[]";
        public string AskedAt { get; init; } = "";
        public string? Chosen { get; init; }
        public string? Note { get; init; }
        public string? AnsweredAt { get; init; }
        public string Kind { get; init; } = ChoiceKind;
        public string? Repository { get; init; }
    }
}
