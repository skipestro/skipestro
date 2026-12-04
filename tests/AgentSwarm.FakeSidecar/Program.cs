// Stands in for the Python sidecar in tests: speaks the same JSON-lines protocol without
// calling the Claude API. The mode comes from the FAKE_SIDECAR_MODE environment variable:
//   success (default) - writes fake-agent.txt into the working directory and reports a result
//   error             - reports an error event
//   crash             - exits with code 3 without a final event
//   hang              - waits until it receives a cancel request, then reports cancelled
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

Console.InputEncoding = new UTF8Encoding(false);
Console.OutputEncoding = new UTF8Encoding(false);

var start = JsonNode.Parse(Console.ReadLine() ?? "{}")!;
var cwd = (string?)start["cwd"] ?? ".";
var prompt = (string?)start["prompt"] ?? "";
var mode = Environment.GetEnvironmentVariable("FAKE_SIDECAR_MODE") ?? "success";

void Emit(object value) => Console.WriteLine(JsonSerializer.Serialize(value));

Emit(new { type = "session_started", session_id = "fake-session" });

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

    default:
        Emit(new { type = "message", text = "Working on it." });
        Emit(new { type = "tool_use", name = "Write" });
        File.WriteAllText(Path.Combine(cwd, "fake-agent.txt"), prompt);
        Emit(new
        {
            type = "result",
            session_id = "fake-session",
            is_error = false,
            subtype = "success",
            num_turns = 2,
            cost_usd = 0.25,
            input_tokens = 1200,
            output_tokens = 300,
            text = "Done.",
        });
        return 0;
}
