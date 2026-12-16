// Fake "copilot" executable . Replays the contract in CopilotCliLlmService/README.md:
//  - stdout (--output-format json): JSONL, final answer in the last assistant.message (data.content, data.toolRequests empty),
//    last line {"type":"result","exitCode":..,"usage":{..}};
//  - --usage-output-file: totalNanoAiu / totalPremiumRequestCost / modelMetrics.<model>.usage.* keys;
//  - the prompt travels in -p only. The real CLI ignores standard input when -p is given (observed with the real CLI), so
//    stdin is read for its length (logged) but never becomes part of the prompt or of the scenario choice.
// Scenario = first [[fake:name]] or [[fake:name:arg]] marker in the -p prompt, default "success".
using System.Text;
using System.Text.Json;

const string Model = "claude-sonnet-5.5";
const string SessionId = "00000000-0000-0000-0000-00000000fake";

string? prompt = null;
string outputFormat = "text";
string? usageFile = null;
string? workDir = null;
var allArgs = new List<string>(args);
for (var i = 0; i < args.Length; i++)
{
    var a = args[i];
    var hasNext = i + 1 < args.Length;
    switch (a)
    {
        case "-p" or "--prompt" when hasNext: prompt = args[++i]; break;
        case "--output-format" when hasNext: outputFormat = args[++i]; break;
        case "--usage-output-file" when hasNext: usageFile = args[++i]; break;
        case "-C" when hasNext: workDir = args[++i]; break;
        default:
            // --flag=value forms of the options we act on; every other argument is only logged.
            if (a.StartsWith("--output-format=", StringComparison.Ordinal)) outputFormat = a["--output-format=".Length..];
            else if (a.StartsWith("--usage-output-file=", StringComparison.Ordinal)) usageFile = a["--usage-output-file=".Length..];
            break;
    }
}

// stdin is drained only to log its length. A parent that keeps the pipe open without writing would block ReadToEnd forever,
// so wait at most 2 s and report -1 (not finished) instead of hanging a test.
var stdinLength = 0;
if (Console.IsInputRedirected)
{
    var reader = Task.Run(() => Console.In.ReadToEnd().Length);
    stdinLength = reader.Wait(2000) ? reader.Result : -1;
}

var (scenario, scenarioArg) = ParseScenario(prompt ?? string.Empty);

var logPath = Environment.GetEnvironmentVariable("FAKE_COPILOT_LOG");
if (!string.IsNullOrEmpty(logPath))
{
    var entry = new Dictionary<string, object?>
    {
        ["args"] = allArgs,
        ["cwd"] = Directory.GetCurrentDirectory(),
        ["workDir"] = workDir,
        // Entries of the -C folder when the process starts (a call must start in an empty folder); -1 when there is no such folder.
        ["workDirEntries"] = workDir is not null && Directory.Exists(workDir) ? Directory.GetFileSystemEntries(workDir).Length : -1,
        ["stdinLength"] = stdinLength,
        ["scenario"] = scenario,
        ["pid"] = Environment.ProcessId,
        // Only whether the canary variable is present is logged, never the value of any variable.
        ["canarySeen"] = Environment.GetEnvironmentVariable("FAKE_COPILOT_CANARY") is not null,
    };
    File.AppendAllText(logPath, JsonSerializer.Serialize(entry) + "\n");
    File.AppendAllText(logPath + ".pids", Environment.ProcessId + "\n");
}

switch (scenario)
{
    case "slow":
        _ = int.TryParse(scenarioArg, out var ms);
        Thread.Sleep(ms);
        return Succeed("fake-success");
    case "timeout":
        Thread.Sleep(120000);
        return Succeed("fake-success");
    case "crash":
        Console.Error.WriteLine("fake copilot crashed (crash-scenario)");
        return 3;
    case "invalid":
        Console.Out.Write("this is not json {{{ <<<garbage>>>\n");
        return 0;
    case "empty":
        return 0;
    case "auth":
        // No authentication failure was observed in the live calls (both used the stored login), so neither the real text nor
        // the real exit code is known. This is a stand-in, marked "not observed" in the contract.
        Console.Error.WriteLine("Error: not authenticated (fake)");
        return 1;
    case "text":
        return Succeed(scenarioArg ?? string.Empty);
    default:
        return Succeed("fake-success");
}

int Succeed(string answer)
{
    if (usageFile is not null) WriteUsageFile(usageFile);
    if (string.Equals(outputFormat, "json", StringComparison.Ordinal))
    {
        var sb = new StringBuilder();
        void Emit(string type, object data, bool ephemeral = false)
        {
            var ev = new Dictionary<string, object?> { ["type"] = type, ["data"] = data };
            if (ephemeral) ev["ephemeral"] = true;
            ev["id"] = Guid.NewGuid().ToString();
            ev["timestamp"] = DateTime.UtcNow.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'");
            sb.Append(JsonSerializer.Serialize(ev)).Append('\n');
        }
        Emit("session.start", new { sessionId = SessionId, version = 1, producer = "copilot-agent", copilotVersion = "1.0.118", sessionLimits = new { maxAiCredits = 30 } });
        Emit("user.message", new { content = prompt ?? string.Empty, turnId = "0" });
        Emit("assistant.turn_start", new { turnId = "0" });
        Emit("assistant.message", new { model = Model, providerId = "copilot", content = answer, toolRequests = Array.Empty<object>(), turnId = "0" });
        Emit("model.call_final_result", new { model = Model, isByok = false, result = "success" }, ephemeral: true);
        Emit("assistant.turn_end", new { turnId = "0" });
        Emit("session.usage_checkpoint", new { totalNanoAiu = 1000000000L, totalPremiumRequests = 1 });
        Emit("assistant.idle", new { }, ephemeral: true);
        var result = new Dictionary<string, object?>
        {
            ["type"] = "result",
            ["timestamp"] = DateTime.UtcNow.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'"),
            ["sessionId"] = SessionId,
            ["exitCode"] = 0,
            ["usage"] = new { premiumRequests = 1, totalApiDurationMs = 1, sessionDurationMs = 1, codeChanges = new { linesAdded = 0, linesRemoved = 0, filesModified = Array.Empty<string>() } },
        };
        sb.Append(JsonSerializer.Serialize(result)).Append('\n');
        Console.Out.Write(sb.ToString());
    }
    else
    {
        Console.Out.Write(answer + "\n");
    }
    return 0;
}

static void WriteUsageFile(string path)
{
    var usage = new { inputTokens = 10, outputTokens = 5, cacheReadTokens = 0, cacheWriteTokens = 0, reasoningTokens = 0 };
    var doc = new Dictionary<string, object?>
    {
        ["totalPremiumRequestCost"] = 1,
        ["totalUserRequests"] = 1,
        ["totalNanoAiu"] = 1000000000L, // 1 AI credit (credits = totalNanoAiu / 1e9)
        ["aiCreditsStatus"] = "complete",
        ["tokenDetails"] = new { input = new { tokenCount = 10 }, cache_read = new { tokenCount = 0 }, cache_write = new { tokenCount = 0 }, output = new { tokenCount = 5 } },
        ["totalApiDurationMs"] = 1,
        ["codeChanges"] = new { linesAdded = 0, linesRemoved = 0, filesModifiedCount = 0, filesModified = Array.Empty<string>() },
        ["modelMetrics"] = new Dictionary<string, object?> { [Model] = new { requests = new { count = 1, cost = 1 }, usage, totalNanoAiu = 1000000000L } },
        ["currentModel"] = Model,
    };
    File.WriteAllText(path, JsonSerializer.Serialize(doc, new JsonSerializerOptions { WriteIndented = true }));
}

static (string Name, string? Arg) ParseScenario(string prompt)
{
    const string open = "[[fake:";
    var start = prompt.IndexOf(open, StringComparison.Ordinal);
    if (start < 0) return ("success", null);
    var bodyStart = start + open.Length;
    var end = prompt.IndexOf("]]", bodyStart, StringComparison.Ordinal);
    if (end < 0) return ("success", null);
    var body = prompt[bodyStart..end];
    var colon = body.IndexOf(':', StringComparison.Ordinal);
    return colon < 0 ? (body, null) : (body[..colon], body[(colon + 1)..]);
}
