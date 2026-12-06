// Stands in for the Python sidecar in tests: speaks the same JSON-lines protocol without
// calling the Claude API. The mode comes from the FAKE_SIDECAR_MODE environment variable:
// Its first message names the model it was started on, if any. With FAKE_SIDECAR_RULES_FILE set it writes the
// system prompt addition it was given (system_prompt_append) to that file.
//   success (default) - appends the prompt to fake-agent.txt in every git working tree in the
//                       working directory (itself and those nested in it, as in a workspace) or, if
//                       there is none, in the working directory; commits it and reports a result
//   lazy              - like success, but commits only when its session is resumed
//   stubborn          - like success, but never commits
//   questions         - writes the prompt like success, leaves it uncommitted and asks a person two
//                       questions; resumed, it works like success with the answers as its prompt
//   error             - reports an error event
//   crash             - exits with code 3 without a final event
//   hang              - waits until it receives a cancel request, then reports cancelled
//   nameless          - like success, but never proposes branch names
// Given unnamed_branches, every mode but error, crash, hang and nameless first proposes names for those
// branches (fake/<repository> and fake/<repository>-alt, the first recommended) and ends its turn, changing nothing.
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

Console.InputEncoding = new UTF8Encoding(false);
Console.OutputEncoding = new UTF8Encoding(false);

var start = JsonNode.Parse(Console.ReadLine() ?? "{}")!;
var cwd = (string?)start["cwd"] ?? ".";
var prompt = (string?)start["prompt"] ?? "";
var resumed = start["resume_session_id"] is not null;
var model = (string?)start["model"];
var rules = (string?)start["system_prompt_append"];
var mode = Environment.GetEnvironmentVariable("FAKE_SIDECAR_MODE") ?? "success";

void Emit(object value) => Console.WriteLine(JsonSerializer.Serialize(value));

Emit(new { type = "session_started", session_id = "fake-session" });

var unnamed = start["unnamed_branches"]?.AsArray().Select(b => (Repository: (string)b!["repository"]!, Reason: (string)b["reason"]!)).ToList() ?? [];
if (unnamed.Count > 0 && mode is not ("error" or "crash" or "hang" or "nameless"))
{
    Emit(new { type = "tool_use", name = "mcp__agentswarm__propose_branch_name" });
    Emit(new
    {
        type = "result",
        session_id = "fake-session",
        is_error = false,
        subtype = "success",
        num_turns = 1,
        text = "Proposed branch names.",
        questions = unnamed.Select(b => new
        {
            id = $"branch:{b.Repository}",
            question = $"Which name should the task branch in '{b.Repository}' have?",
            context = $"The branch template gave no name: {b.Reason}.",
            multi_select = false,
            kind = "branch_name",
            repository = b.Repository,
            options = new object[]
            {
                new { id = "name-1", label = $"fake/{b.Repository}", recommended = true },
                new { id = "name-2", label = $"fake/{b.Repository}-alt", recommended = false },
            },
        }).ToArray(),
    });
    return 0;
}

switch (mode)
{
    case "error":
        Emit(new { type = "error", message = "fake failure" });
        return 0;

    case "crash":
        return 3;

    case "hang":
        while (Console.ReadLine() is { } line)
        {
            if (line.Contains("\"cancel\"", StringComparison.Ordinal))
            {
                Emit(new { type = "cancelled" });
                return 0;
            }
        }

        return 0;

    case "questions" when !resumed:
        foreach (var folder in WorkingTrees(cwd).DefaultIfEmpty(cwd))
        {
            File.AppendAllText(Path.Combine(folder, "fake-agent.txt"), prompt + "\n");
        }

        Emit(new { type = "tool_use", name = "mcp__agentswarm__ask_person" });
        Emit(new
        {
            type = "result",
            session_id = "fake-session",
            is_error = false,
            subtype = "success",
            num_turns = 1,
            text = "Waiting for a decision.",
            questions = new object[]
            {
                new
                {
                    id = "format",
                    question = "Which format should the notes use?",
                    context = "They are read on the forge.",
                    multi_select = false,
                    options = new object[]
                    {
                        new { id = "md", label = "Markdown", description = "Rendered by the forge.", recommended = true },
                        new { id = "txt", label = "Plain text", recommended = false },
                    },
                },
                new
                {
                    id = "extras",
                    question = "What else should they cover?",
                    multi_select = true,
                    options = new object[]
                    {
                        new { id = "usage", label = "Usage", recommended = true },
                        new { id = "faq", label = "FAQ", recommended = false },
                        new { id = "history", label = "History", recommended = true },
                    },
                },
            },
        });
        return 0;

    default:
        Emit(new { type = "message", text = model is null ? "Working on it." : $"Working on it as {model}." });
        if (Environment.GetEnvironmentVariable("FAKE_SIDECAR_RULES_FILE") is { Length: > 0 } rulesFile)
        {
            // What the session was told on top of its system prompt, for the tests to read.
            File.WriteAllText(rulesFile, rules ?? "");
        }

        Emit(new { type = "tool_use", name = "Write" });
        // One model response, its usage repeated as the SDK does for the messages of a response.
        var usage = new
        {
            type = "usage",
            message_id = Guid.NewGuid().ToString("N"),
            model = "fake-model",
            input_tokens = 1000,
            cache_creation_tokens = 100,
            cache_read_tokens = 100,
            output_tokens = 300,
        };
        Emit(usage);
        Emit(usage);
        var repositories = WorkingTrees(cwd).ToList();
        foreach (var folder in repositories.DefaultIfEmpty(cwd))
        {
            File.AppendAllText(Path.Combine(folder, "fake-agent.txt"), prompt + "\n");
        }

        var commits = mode switch
        {
            "lazy" or "questions" => resumed,
            "stubborn" => false,
            _ => true,
        };
        foreach (var repository in commits ? repositories : [])
        {
            Git(repository, "add", "--all");
            // As whoever the worker set up as the author, as the real agent does.
            Git(repository, "commit", "--quiet", "-m", "feat: fake agent change");
        }

        Emit(new
        {
            type = "result",
            session_id = "fake-session",
            is_error = false,
            subtype = "success",
            num_turns = 2,
            text = "Done.",
        });
        return 0;
}

static IEnumerable<string> WorkingTrees(string folder)
{
    if (File.Exists(Path.Combine(folder, ".git")) || Directory.Exists(Path.Combine(folder, ".git")))
    {
        yield return folder;
    }

    foreach (var child in Directory.EnumerateDirectories(folder).Where(d => Path.GetFileName(d) != ".git"))
    {
        foreach (var tree in WorkingTrees(child))
        {
            yield return tree;
        }
    }
}

static void Git(string workingDirectory, params string[] arguments)
{
    // Git's output must not reach stdout, which carries the protocol.
    var startInfo = new ProcessStartInfo("git")
    {
        WorkingDirectory = workingDirectory,
        UseShellExecute = false,
        RedirectStandardOutput = true,
        RedirectStandardError = true,
    };
    foreach (var argument in arguments)
    {
        startInfo.ArgumentList.Add(argument);
    }

    using var process = Process.Start(startInfo)!;
    process.StandardOutput.ReadToEnd();
    process.StandardError.ReadToEnd();
    process.WaitForExit();
}
