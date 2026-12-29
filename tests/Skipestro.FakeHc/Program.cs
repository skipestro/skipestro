// Stands in for herdr-core's `hc connect` in tests: the same JSON-RPC over stdin and stdout, with one terminal
// whose "Claude Code", or "Qwen Code" if QWEN_HOME is set, only runs the hooks of the settings it was started with, as
// the real one would.
// Started as `Skipestro.FakeHc <log file> connect`; every request is appended to the log file.
// A file named like the log with `.leftover` added makes it start with a live terminal t0 of the worker it names.
// The system prompt a session of Claude Code is given is copied to a file named like the log with `.system-prompt` added.
// What the session does comes from FAKE_HC_MODE in the terminal's environment:
//   success (default) - starts, uses a tool that needs permission, asks a question, and ends its turn
//   work              - starts, appends its prompt to fake-agent.txt in every git working tree in its folder (itself and
//                       those nested in it, as in a workspace), commits it and says which model it ran on
//   failure           - starts, and its turn fails
//   closed            - starts, and the terminal is closed
//   exit              - starts, and the program ends with code 3
//   stuck             - never starts a session; the screen shows a dialog
//   hang              - starts and does nothing more
//   talk              - Qwen Code only: starts, writes a message in pieces, waits for one in its input file and answers it
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

Console.InputEncoding = new UTF8Encoding(false);
Console.OutputEncoding = new UTF8Encoding(false);

var log = args[0];
var terminals = new Dictionary<string, JsonObject>();
if (File.Exists(log + ".leftover"))
{
    terminals["t0"] = Terminal("t0", new JsonObject { ["skipestro.worker"] = File.ReadAllText(log + ".leftover") });
}

while (Console.ReadLine() is { } line)
{
    File.AppendAllText(log, line + "\n");
    var request = JsonNode.Parse(line)!;
    var parameters = request["params"]!;
    var address = (string?)parameters["terminal"];
    if (address is not null && !terminals.ContainsKey(address))
    {
        Answer(request, "error", new JsonObject { ["code"] = -32000, ["message"] = $"no terminal \"{address}\"", ["data"] = new JsonObject { ["kind"] = "not_found" } });
        continue;
    }

    switch ((string)request["method"]!)
    {
        case "terminal.run":
            terminals["t1"] = Terminal("t1", parameters["labels"]!.DeepClone());
            Answer(request, "result", terminals["t1"].DeepClone());
            RunSession(parameters);
            break;

        case "terminal.list":
            Answer(request, "result", new JsonObject { ["terminals"] = new JsonArray([.. terminals.Values.Select(t => t.DeepClone())]) });
            break;

        case "terminal.get":
            Answer(request, "result", terminals[address!].DeepClone());
            break;

        case "terminal.read":
            Answer(request, "result", new JsonObject { ["text"] = "\n  Do you trust this folder?  \n\n  No, exit\n" });
            break;

        case "terminal.kill":
            terminals[address!]["state"] = "finished";
            Answer(request, "result", terminals[address!].DeepClone());
            break;

        case "terminal.rm":
            terminals.Remove(address!);
            Answer(request, "result", new JsonObject { ["removed"] = address });
            break;
    }
}

void RunSession(JsonNode run)
{
    var mode = (string?)run["env"]!["FAKE_HC_MODE"] ?? "success";
    if (mode == "stuck")
    {
        return;
    }

    var argv = run["argv"]!.AsArray().Select(a => (string)a!).ToList();
    if ((string?)run["env"]!["QWEN_HOME"] is { } qwenHome)
    {
        if (mode == "talk")
        {
            var input = argv.Single(a => a.StartsWith("--input-file=", StringComparison.Ordinal))["--input-file=".Length..];
            _ = Task.Run(() => Talk(JsonNode.Parse(File.ReadAllText((string)run["env"]!["QWEN_CODE_SYSTEM_SETTINGS_PATH"]!))!, input));
            return;
        }

        RunQwen(JsonNode.Parse(File.ReadAllText((string)run["env"]!["QWEN_CODE_SYSTEM_SETTINGS_PATH"]!))!, qwenHome);
        return;
    }

    File.Copy(argv[argv.IndexOf("--append-system-prompt-file") + 1], log + ".system-prompt", overwrite: true);
    var settings = JsonNode.Parse(File.ReadAllText(argv[argv.IndexOf("--settings") + 1]))!;
    var transcript = Path.Combine((string)run["env"]!["CLAUDE_CONFIG_DIR"]!, "projects", "s-1.jsonl");
    Directory.CreateDirectory(Path.GetDirectoryName(transcript)!);
    Hook(settings, new JsonObject { ["hook_event_name"] = "SessionStart", ["session_id"] = "s-1", ["transcript_path"] = transcript });
    switch (mode)
    {
        case "success":
            Hook(settings, new JsonObject { ["hook_event_name"] = "PreToolUse", ["session_id"] = "s-1", ["tool_name"] = "Write" });
            Hook(settings, Permission());
            Hook(settings, new JsonObject { ["hook_event_name"] = "PreToolUse", ["session_id"] = "s-1", ["tool_name"] = "AskUserQuestion" });
            Hook(settings, Permission());
            Hook(settings, new JsonObject { ["hook_event_name"] = "Stop", ["session_id"] = "s-1", ["last_assistant_message"] = "Готово." });

            // Written after the hook, as Claude Code may do.
            File.AppendAllText(transcript, """{"type":"assistant","message":{"id":"msg_1","model":"claude-fake","usage":{"input_tokens":10,"output_tokens":20}}}""" + "\n");
            break;

        case "work":
            Hook(settings, new JsonObject { ["hook_event_name"] = "PreToolUse", ["session_id"] = "s-1", ["tool_name"] = "Write" });
            foreach (var folder in WorkingTrees((string)run["cwd"]!).ToList())
            {
                File.AppendAllText(Path.Combine(folder, "fake-agent.txt"), argv[^1] + "\n");
                Git(folder, "add", "--all");
                // As whoever the worker set up as the author, as the real agent does.
                Git(folder, "commit", "--quiet", "-m", "feat: fake agent change");
            }

            var usage = new JsonObject { ["input_tokens"] = 1000, ["cache_creation_input_tokens"] = 100, ["cache_read_input_tokens"] = 100, ["output_tokens"] = 300 };
            var message = new JsonObject { ["id"] = Guid.NewGuid().ToString("N"), ["model"] = "fake-model", ["usage"] = usage };
            File.AppendAllText(transcript, new JsonObject { ["type"] = "assistant", ["message"] = message }.ToJsonString() + "\n");
            var model = argv.IndexOf("--model") is var at and >= 0 ? argv[at + 1] : "the default model";
            Hook(settings, new JsonObject { ["hook_event_name"] = "Stop", ["session_id"] = "s-1", ["last_assistant_message"] = $"Done on {model}." });
            break;

        case "failure":
            Hook(settings, new JsonObject { ["hook_event_name"] = "StopFailure", ["session_id"] = "s-1", ["error"] = "authentication_failed", ["last_assistant_message"] = "Not logged in" });
            break;

        case "closed":
            terminals.Remove("t1");
            break;

        case "exit":
            terminals["t1"]["state"] = "finished";
            terminals["t1"]["reason"] = "exited";
            terminals["t1"]["exit_code"] = 3;
            break;
    }
}

// Beside the requests, which go on meanwhile.
static void Talk(JsonNode settings, string inputFile)
{
    static JsonObject Shown(string text, bool final) =>
        new() { ["hook_event_name"] = "MessageDisplay", ["session_id"] = "s-1", ["message_id"] = "m-1", ["displayed_text"] = text, ["is_final"] = final };

    Hook(settings, new JsonObject { ["hook_event_name"] = "SessionStart", ["session_id"] = "s-1" });
    Hook(settings, Shown("Which", false));
    string line;
    while ((line = ReadShared(inputFile)).Length == 0)
    {
        Thread.Sleep(50);
    }

    Hook(settings, Shown("Which file?", true));
    var text = (string)JsonNode.Parse(line)!["text"]!;
    Hook(settings, new JsonObject { ["hook_event_name"] = "UserPromptSubmit", ["session_id"] = "s-1", ["prompt"] = text });
    Hook(settings, new JsonObject { ["hook_event_name"] = "Stop", ["session_id"] = "s-1", ["last_assistant_message"] = $"Heard: {text}" });
}

static string ReadShared(string path)
{
    using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
    using var reader = new StreamReader(file);
    return reader.ReadToEnd();
}

// Uses a tool that needs permission, asks a question, and ends its turn.
static void RunQwen(JsonNode settings, string home)
{
    var transcript = Path.Combine(home, "projects", "p", "chats", "s-1.jsonl");
    Directory.CreateDirectory(Path.GetDirectoryName(transcript)!);
    File.AppendAllText(transcript, """{"uuid":"u-1","type":"assistant","model":"qwen-fake","usageMetadata":{"promptTokenCount":30,"candidatesTokenCount":20,"cachedContentTokenCount":10}}""" + "\n");
    Hook(settings, new JsonObject { ["hook_event_name"] = "SessionStart", ["session_id"] = "s-1", ["transcript_path"] = transcript });
    foreach (var tool in new[] { "run_shell_command", "ask_user_question" })
    {
        Hook(settings, new JsonObject { ["hook_event_name"] = "PreToolUse", ["session_id"] = "s-1", ["tool_name"] = tool });
        Hook(settings, new JsonObject { ["hook_event_name"] = "Notification", ["session_id"] = "s-1", ["notification_type"] = "permission_prompt", ["message"] = $"Qwen Code needs your permission to use {tool}" });
    }

    Hook(settings, new JsonObject { ["hook_event_name"] = "Stop", ["session_id"] = "s-1", ["last_assistant_message"] = "Done." });
}

static JsonObject Permission() => new()
{
    ["hook_event_name"] = "Notification",
    ["session_id"] = "s-1",
    ["notification_type"] = "permission_prompt",
    ["message"] = "Claude needs your permission",
};

static void Hook(JsonNode settings, JsonObject input)
{
    // The command is a program with its arguments apart, or a quoted one followed by them.
    var hook = settings["hooks"]![(string)input["hook_event_name"]!]![0]!["hooks"]![0]!;
    var command = (string)hook["command"]!;
    var end = command.IndexOf('"', 1);
    var start = hook["args"] is JsonArray arguments
        ? new ProcessStartInfo(command, arguments.Select(a => (string)a!))
        : new ProcessStartInfo(command[1..end], command[(end + 1)..]);
    start.RedirectStandardInput = true;
    start.RedirectStandardOutput = true;
    start.UseShellExecute = false;
    start.StandardInputEncoding = new UTF8Encoding(false);
    using var process = Process.Start(start)!;
    process.StandardInput.Write(input.ToJsonString());
    process.StandardInput.Close();
    process.StandardOutput.ReadToEnd();
    process.WaitForExit();
}

static IEnumerable<string> WorkingTrees(string folder)
{
    if (File.Exists(Path.Combine(folder, ".git")))
    {
        yield return folder;
    }

    foreach (var tree in Directory.EnumerateDirectories(folder).SelectMany(WorkingTrees))
    {
        yield return tree;
    }
}

static void Git(string workingDirectory, params string[] arguments)
{
    // Git's output must not reach stdout, which carries the protocol.
    var start = new ProcessStartInfo("git", arguments)
    {
        WorkingDirectory = workingDirectory,
        UseShellExecute = false,
        RedirectStandardOutput = true,
    };
    using var process = Process.Start(start)!;
    process.StandardOutput.ReadToEnd();
    process.WaitForExit();
}

static JsonObject Terminal(string address, JsonNode labels) => new()
{
    ["address"] = address,
    ["labels"] = labels,
    ["state"] = "live",
    ["exit_code"] = null,
    ["reason"] = null,
};

static void Answer(JsonNode request, string kind, JsonNode value) =>
    Console.WriteLine(new JsonObject { ["jsonrpc"] = "2.0", ["id"] = request["id"]!.DeepClone(), [kind] = value }.ToJsonString(new JsonSerializerOptions()));
