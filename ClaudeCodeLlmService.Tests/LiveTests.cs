using AITaskAgent.Core.Abstractions;
using AITaskAgent.LLM.Conversation.Context;
using AITaskAgent.Core.Execution;
using AITaskAgent.Core.Models;
using AITaskAgent.Core.Steps;
using AITaskAgent.Observability;
using AITaskAgent.LLM.Configuration;
using AITaskAgent.LLM.Models;
using AITaskAgent.LLM.Results;
using AITaskAgent.LLM.Steps;
using AITaskAgent.LLM.Tools.Base;
using Newtonsoft.Json.Linq;

namespace AITaskAgent.ClaudeCode.Tests;

/// <summary>Skipped unless <c>AITASK_CLAUDE_CODE_LIVE=1</c>: these call the real <c>claude</c> and spend a little of the subscription.</summary>
public sealed class LiveFactAttribute : FactAttribute
{
    public const string Variable = "AITASK_CLAUDE_CODE_LIVE";

    public LiveFactAttribute()
    {
        if (Environment.GetEnvironmentVariable(Variable) != "1")
            Skip = $"Set {Variable}=1 to call the real Claude Code (uses the subscription quota).";
    }
}

/// <summary>Like <see cref="LiveFactAttribute"/>, and also skipped unless <c>AITASK_CLAUDE_CODE_SMOKE_EXE</c> names the executable to allow.</summary>
public sealed class LiveSmokeFactAttribute : FactAttribute
{
    public LiveSmokeFactAttribute()
    {
        if (Environment.GetEnvironmentVariable(LiveFactAttribute.Variable) != "1")
            Skip = $"Set {LiveFactAttribute.Variable}=1 to call the real Claude Code (uses the subscription quota).";
        else if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("AITASK_CLAUDE_CODE_SMOKE_EXE")))
            Skip = "Set AITASK_CLAUDE_CODE_SMOKE_EXE to the absolute path of the executable to allow.";
    }
}

public sealed class LiveTests : IDisposable
{
    private readonly Harness _h = new();

    public void Dispose() => _h.Dispose();

    /// <summary>One minimal call (about 800 tokens of overhead, a few cents of list price at most), the cheapest model, no tools.</summary>
    [LiveFact]
    public async Task One_minimal_call_to_the_real_claude_returns_text_usage_and_cost()
    {
        var path = Environment.GetEnvironmentVariable("AITASK_CLAUDE_CODE_CLI") is { Length: > 0 } cli ? cli : "claude";
        var request = (_h.Request("Reply with exactly the word: OK", new { Tools = "", Isolation = "Safe", RetryMaxAttempts = 1, MaxTurns = 2, RequestTimeoutSeconds = 120 }, system: "You are a careful assistant. Follow the instructions exactly.", baseUrl: path))
            with { Model = Environment.GetEnvironmentVariable("AITASK_CLAUDE_CODE_MODEL") is { Length: > 0 } m ? m : "haiku" };
        // The real CLI needs its own login: take the whole environment of the host for this test only.
        var service = new ClaudeCodeLlmService(_h.Logger, new ClaudeCodeGateRegistry(), Environment.GetEnvironmentVariable);

        var result = await service.InvokeAsync(request);

        Assert.True(result.IsSuccess, result.Error?.Message);
        Assert.Contains("OK", result.Content);
        Assert.True(result.PromptTokens > 0);
        Assert.True(result.CompletionTokens > 0);
        Assert.True(result.CostUsd > 0);
        Assert.False(string.IsNullOrEmpty(result.Model));
    }

    private sealed class LookupTool : LlmTool
    {
        public int Calls { get; private set; }

        public override string Name => "lookup_code";

        public override string Description => "Returns the access code of a vault. The code cannot be known without calling this tool.";

        protected override BinaryData ParametersSchema => BinaryData.FromString("""{"type":"object","properties":{"vault":{"type":"string","description":"Name of the vault"}},"required":["vault"]}""");

        protected override Task<string> InternalExecuteAsync(string argumentsJson, PipelineContext context, Microsoft.Extensions.Logging.ILogger logger, CancellationToken cancellationToken)
        {
            Calls++;
            return Task.FromResult("ZX-4417 (vault " + JObject.Parse(argumentsJson)["vault"] + ")");
        }
    }

    /// <summary>The whole loop with the real <c>claude</c>: the framework step, the tool of the framework as text, no Claude Code tools, no session. A few calls of the cheapest useful model.</summary>
    [LiveFact]
    public async Task Tags_mode_with_the_real_claude_runs_a_framework_tool_through_the_framework_loop()
    {
        var path = Environment.GetEnvironmentVariable("AITASK_CLAUDE_CODE_CLI") is { Length: > 0 } cli ? cli : "claude";
        var service = new ClaudeCodeLlmService(_h.Logger, new ClaudeCodeGateRegistry(), Environment.GetEnvironmentVariable);
        var tool = new LookupTool();
        IStep step = new StatelessTemplateLlmStep<LlmStringStepResult, LlmStringStepResult>("Agent",
            LlmAgent.FromProfile(new LlmProfile
            {
                Provider = new LlmProvider
                {
                    Service = service,
                    BaseUrl = path,
                    Inference = new LlmInferenceSettings { Options = new JObject { ["ToolMode"] = "tags", ["RetryMaxAttempts"] = 1, ["RequestTimeoutSeconds"] = 120 } }
                },
                Model = Environment.GetEnvironmentVariable("AITASK_CLAUDE_CODE_MODEL") is { Length: > 0 } m ? m : "sonnet",
                Inference = new LlmInferenceSettings { UseStreaming = false }
            }),
            templateProvider: null,
            promptTemplateString: "{{Input}}",
            systemTemplateString: "You answer briefly.")
        {
            Tools = [tool]
        };

        var result = await step.ExecuteAsync(
            new LlmStringStepResult(new EmptyStep("Seed")) { Content = "What is the access code of the vault called north? Use the tool and answer with the code." },
            new LlmPipelineContext(), attempt: 1, lastStepResult: null, CancellationToken.None);

        Assert.False(result.HasError, result.Error?.Message + " | " + _h.Logger.All);
        Assert.True(tool.Calls >= 1, _h.Logger.All);
        Assert.Contains("ZX-4417", ((LlmStringStepResult)result).Content);
    }

    private sealed class RecordingObserver : IClaudeCodeActivityObserver
    {
        private readonly Lock _gate = new();
        public List<ClaudeCodeToolUse> Uses { get; } = [];
        public List<ClaudeCodeToolResult> Results { get; } = [];

        public void OnToolUse(ClaudeCodeToolUse use)
        {
            lock (_gate)
                Uses.Add(use);
        }

        public void OnToolResult(ClaudeCodeToolResult result)
        {
            lock (_gate)
                Results.Add(result);
        }
    }

    /// <summary>Returns a vault's code (random per test, so the model cannot know it).</summary>
    private sealed class VaultCodeTool(string code) : LlmTool
    {
        public int Calls { get; private set; }

        public override string Name => "get_vault_code";

        public override string Description => "Returns the access code of a vault. The code cannot be known without calling this tool.";

        protected override BinaryData ParametersSchema => BinaryData.FromString("""{"type":"object","properties":{"vault":{"type":"string","description":"Name of the vault"}},"required":["vault"]}""");

        protected override Task<string> InternalExecuteAsync(string argumentsJson, PipelineContext context, Microsoft.Extensions.Logging.ILogger logger, CancellationToken cancellationToken)
        {
            Calls++;
            return Task.FromResult("Access code of vault " + JObject.Parse(argumentsJson)["vault"] + ": " + code);
        }
    }

    /// <summary>Returns the PIN that only the right code opens: the model needs the first tool's result to call this one (a second round).</summary>
    private sealed class VaultPinTool(string code, string pin) : LlmTool
    {
        public int Calls { get; private set; }

        public List<string> Codes { get; } = [];

        public override string Name => "get_vault_pin";

        public override string Description => "Returns the PIN of a vault given its access code (get it first with get_vault_code).";

        protected override BinaryData ParametersSchema => BinaryData.FromString("""{"type":"object","properties":{"code":{"type":"string","description":"Access code of the vault"}},"required":["code"]}""");

        protected override Task<string> InternalExecuteAsync(string argumentsJson, PipelineContext context, Microsoft.Extensions.Logging.ILogger logger, CancellationToken cancellationToken)
        {
            Calls++;
            var given = JObject.Parse(argumentsJson)["code"]?.ToString() ?? "";
            Codes.Add(given);
            return Task.FromResult(given.Trim() == code ? "PIN: " + pin : "Error: wrong access code.");
        }
    }

    private sealed class EventRecorder : AITaskAgent.Observability.IEventChannel
    {
        public List<AITaskAgent.Observability.IProgressEvent> Events { get; } = [];

        public Task SendAsync<TEvent>(TEvent progressEvent, CancellationToken cancellationToken = default) where TEvent : AITaskAgent.Observability.IProgressEvent
        {
            lock (Events)
                Events.Add(progressEvent);
            return Task.CompletedTask;
        }

        public IDisposable Subscribe(Func<AITaskAgent.Observability.IProgressEvent, CancellationToken, Task> handler, string? correlationId = null) => throw new NotSupportedException();

        public AITaskAgent.Observability.IEventSubscription CreateSubscription(int capacity = 100, string? correlationId = null) => throw new NotSupportedException();
    }

    /// <summary>
    /// <c>ToolMode: InProcess</c> with the real <c>claude</c> and the real loop of the framework: two framework tools, the second needs the first one's
    /// result (two rounds at least), both values random. The step's loop runs each tool (its events published), the provider returns each call and keeps
    /// one process for the whole turn. Haiku, 0.03 USD at most, no retry. <c>AITASK_CLAUDE_CODE_LIVE_OUT</c> (optional) receives what was seen.
    /// </summary>
    [LiveFact]
    public async Task InProcess_mode_with_the_real_claude_runs_two_rounds_of_framework_tools_through_the_framework_loop()
    {
        var path = Environment.GetEnvironmentVariable("AITASK_CLAUDE_CODE_CLI") is { Length: > 0 } cli ? cli : "claude";
        var code = "C" + Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(4));
        var pin = "P" + Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(4));
        var codeTool = new VaultCodeTool(code);
        var pinTool = new VaultPinTool(code, pin);
        var service = new ClaudeCodeLlmService(_h.Logger, new ClaudeCodeGateRegistry(), Environment.GetEnvironmentVariable);
        var events = new EventRecorder();
        IStep step = new StatelessTemplateLlmStep<LlmStringStepResult, LlmStringStepResult>("Agent",
            LlmAgent.FromProfile(new LlmProfile
            {
                Provider = new LlmProvider
                {
                    Service = service,
                    BaseUrl = path,
                    Inference = new LlmInferenceSettings
                    {
                        Options = new JObject
                        {
                            ["ToolMode"] = "InProcess", ["MaxBudgetUsd"] = 0.03, ["RetryMaxAttempts"] = 1, ["RequestTimeoutSeconds"] = 120
                        }
                    }
                },
                Model = "haiku",
                Inference = new LlmInferenceSettings { UseStreaming = false }
            }),
            templateProvider: null,
            promptTemplateString: "{{Input}}",
            systemTemplateString: "You answer briefly. Use the tools; never guess a value.")
        {
            Tools = [codeTool, pinTool]
        };
        var context = new LlmPipelineContext(events);

        var stopwatch = System.Diagnostics.Stopwatch.StartNew();
        var result = await step.ExecuteAsync(
            new LlmStringStepResult(new EmptyStep("Seed")) { Content = "Get the access code of the vault called north with get_vault_code, then get its PIN with get_vault_pin using that code. Reply exactly: CODE=<code> PIN=<pin>" },
            context, attempt: 1, lastStepResult: null, CancellationToken.None);
        stopwatch.Stop();

        List<AITaskAgent.Observability.IProgressEvent> seen;
        lock (events.Events)
            seen = [.. events.Events];
        var responses = seen.OfType<AITaskAgent.Observability.Events.LlmResponseEvent>().ToList();
        var meter = service.Meter.Snapshot();
        var content = (result as LlmStringStepResult)?.Content;
        var report = $"error={result.Error?.Message}\ncontent={content}\ncode={code} pin={pin}\n"
            + $"code tool calls={codeTool.Calls} pin tool calls={pinTool.Calls} codes given={string.Join(",", pinTool.Codes)}\n"
            + $"invocations={responses.Count}: {string.Join(" | ", responses.Select(r => $"finish={r.FinishReason} calls={r.ToolCalls?.Count ?? 0} prompt={r.PromptTokens} cached={r.CachedPromptTokens} out={r.CompletionTokens} cost={r.CostUsd} text={r.Content}"))}\n"
            + $"sum prompt={responses.Sum(r => r.PromptTokens ?? 0)} out={responses.Sum(r => r.CompletionTokens ?? 0)} cost={responses.Sum(r => r.CostUsd ?? 0)}\n"
            + $"meter={meter}\nelapsed={stopwatch.Elapsed.TotalSeconds:0.0} s\n"
            + $"tool events={string.Join(", ", seen.OfType<AITaskAgent.Observability.Events.ToolCompletedEvent>().Select(e => $"{e.ToolName} ok={e.Success}"))}\n--- log\n{_h.Logger.All}";
        if (Environment.GetEnvironmentVariable("AITASK_CLAUDE_CODE_LIVE_OUT") is { Length: > 0 } output)
            File.WriteAllText(output, report);

        Assert.False(result.HasError, report);
        Assert.Contains(code, content);
        Assert.Contains(pin, content);
        Assert.True(codeTool.Calls >= 1, report);
        Assert.Contains(code, pinTool.Codes);
        Assert.True(responses.Count(r => r.ToolCalls is { Count: > 0 }) >= 2, report); // at least two rounds came back to the framework
        Assert.Contains(seen.OfType<AITaskAgent.Observability.Events.ToolCompletedEvent>(), e => e.ToolName == "get_vault_pin");
        Assert.Equal(1, meter.Calls); // one process for the whole turn
        Assert.Equal(meter.Usage.Prompt, responses.Sum(r => r.PromptTokens ?? 0));
        Assert.Equal(meter.Usage.Output, responses.Sum(r => r.CompletionTokens ?? 0));
        Assert.Equal(meter.ListCostUsd, responses.Sum(r => r.CostUsd ?? 0));
    }

    /// <summary>
    /// Probe, not a check of the provider: a real <c>claude</c> parked on a framework call (its <c>tools/call</c> unanswered) whose stdin is closed, as
    /// when the host process dies. Records whether it exits by itself and how soon; the turn is stopped afterwards either way. Haiku, one call.
    /// </summary>
    [LiveFact]
    public async Task InProcess_probe_a_parked_real_claude_whose_stdin_closes()
    {
        var path = Environment.GetEnvironmentVariable("AITASK_CLAUDE_CODE_CLI") is { Length: > 0 } cli ? cli : "claude";
        var request = _h.Request(
            "Call the tool lookup_code with key \"alfa\" and reply with only the value it returns.",
            new { ToolMode = "InProcess", MaxBudgetUsd = 0.03m, RetryMaxAttempts = 1, RequestTimeoutSeconds = 120 },
            system: "You are a careful assistant. Follow the instructions exactly.",
            baseUrl: path) with
        {
            Model = "haiku",
            Tools = [new ToolDefinition { Name = "lookup_code", Description = "Returns the code of a key.", ParametersJsonSchema = """{"type":"object","properties":{"key":{"type":"string"}},"required":["key"]}""" }]
        };
        var service = new ClaudeCodeLlmService(_h.Logger, new ClaudeCodeGateRegistry(), Environment.GetEnvironmentVariable);

        var result = await service.InvokeAsync(request);
        Assert.True(result.IsSuccess, result.Error?.Message + "\n" + _h.Logger.All);
        Assert.NotNull(result.Candidates[0].ToolCalls);
        var turn = ClaudeCodeLiveTurns.Take((string)request.Conversation.Metadata[ClaudeCodeLlmService.LiveTurnMetadataKey]!)!;
        var watch = System.Diagnostics.Stopwatch.StartNew();
        await turn.Process!.CloseInputOnlyAsync();
        var exited = await Harness.EventuallyAsync(() => turn.Process.Exited.IsCompleted, TimeSpan.FromSeconds(30));
        var seconds = watch.Elapsed.TotalSeconds;
        var outcome = exited ? await turn.Process.FinishAsync() : null;
        await turn.StopAsync();

        var report = $"exited by itself={exited} after {seconds:0.0} s exit code={outcome?.ExitCode}\nstderr={outcome?.StandardError}\nmeter={service.Meter.Snapshot()}\n--- log\n{_h.Logger.All}";
        if (Environment.GetEnvironmentVariable("AITASK_CLAUDE_CODE_LIVE_OUT") is { Length: > 0 } output)
            File.WriteAllText(output, report);
    }

    /// <summary>
    /// <c>ToolMode: InProcess</c> with the real <c>claude</c> and a system prompt that names the tool WITHOUT its prefix (as the steps' templates do):
    /// with <c>InProcessQualifyToolNames</c> on (default) the first call that comes back must be <c>lookup_code</c>, with no call by the bare name before
    /// it. <c>AITASK_CLAUDE_CODE_LIVE_QUALIFY=0</c> turns the rewrite off to see what the model does without it (then nothing is asserted on the naming).
    /// Only the first round runs: the turn is abandoned once the call comes back. Haiku, 0.03 USD at most, no retry.
    /// </summary>
    [LiveFact]
    public async Task InProcess_mode_with_bare_tool_names_in_the_system_prompt_calls_the_prefixed_tool_first()
    {
        var path = Environment.GetEnvironmentVariable("AITASK_CLAUDE_CODE_CLI") is { Length: > 0 } cli ? cli : "claude";
        var qualify = Environment.GetEnvironmentVariable("AITASK_CLAUDE_CODE_LIVE_QUALIFY") != "0";
        var request = _h.Request(
            "Go.",
            new { ToolMode = "InProcess", MaxBudgetUsd = 0.03m, RetryMaxAttempts = 1, RequestTimeoutSeconds = 120, InProcessQualifyToolNames = qualify },
            system: "You are a careful assistant. Call the tool `lookup_code` with key \"alfa\" (lookup_code returns a code that cannot be guessed) and reply with only the value it returns.",
            baseUrl: path) with
        {
            Model = "haiku",
            Tools =
            [
                new ToolDefinition
                {
                    Name = "lookup_code",
                    Description = "Returns the code associated with a key. The value cannot be guessed.",
                    ParametersJsonSchema = """{"type":"object","properties":{"key":{"type":"string"}},"required":["key"]}"""
                }
            ]
        };
        var observer = new RecordingObserver();
        request.Conversation.Metadata[ClaudeCodeActivity.ObserverKey] = observer;
        var service = new ClaudeCodeLlmService(_h.Logger, new ClaudeCodeGateRegistry(), Environment.GetEnvironmentVariable);

        var result = await service.InvokeAsync(request);
        ClaudeCodeLiveTurns.Abandon(request.Conversation);

        var report = $"qualify={qualify} success={result.IsSuccess} error={result.Error?.Message}\ncontent={result.Content}\n"
            + $"calls={string.Join("; ", result.Candidates.FirstOrDefault()?.ToolCalls?.Select(c => $"{c.Name} {c.Arguments} {c.Id}") ?? [])}\n"
            + $"--- observer\n{string.Join("\n", observer.Uses.Select(u => $"USE {u.Name} origin={u.Origin} {u.InputJson}"))}\n--- log\n{_h.Logger.All}";
        if (Environment.GetEnvironmentVariable("AITASK_CLAUDE_CODE_LIVE_OUT") is { Length: > 0 } output)
            File.WriteAllText(output, report);

        Assert.True(result.IsSuccess, report);
        var call = Assert.Single(result.Candidates[0].ToolCalls!);
        Assert.Equal("lookup_code", call.Name);
        Assert.StartsWith("toolu_", call.Id);
        if (qualify)
        {
            Assert.DoesNotContain(observer.Uses, u => u.Misnamed);
            Assert.Equal("mcp__aitask__lookup_code", observer.Uses.First().Name);
        }
    }

    /// <summary>
    /// One call of the real <c>claude</c> that runs an allowed executable through the command tool: the narrow rule the provider generates must
    /// match, the <c>Env</c> variables must reach the executable and the observer must see the call live. Generic: the executable comes from
    /// <c>AITASK_CLAUDE_CODE_SMOKE_EXE</c> (absolute path), its arguments from <c>AITASK_CLAUDE_CODE_SMOKE_ARGS</c> (default: a
    /// <c>graph_query</c> count of nodes), the variables for it from <c>AITASK_CLAUDE_CODE_SMOKE_ENV</c> (<c>NAME=value</c> separated by <c>|</c>)
    /// and the number it prints from <c>AITASK_CLAUDE_CODE_SMOKE_EXPECT</c> (optional). Haiku, 0.05 USD and 6 round trips at most, no retry.
    /// <c>AITASK_CLAUDE_CODE_SMOKE_OUT</c> (optional) receives the log and what the observer saw.
    /// </summary>
    [LiveSmokeFact]
    public async Task An_allowed_command_runs_through_the_command_tool_with_its_env_and_the_observer_sees_it()
    {
        var exe = Environment.GetEnvironmentVariable("AITASK_CLAUDE_CODE_SMOKE_EXE")!.Trim().Replace('\\', '/');
        var arguments = Environment.GetEnvironmentVariable("AITASK_CLAUDE_CODE_SMOKE_ARGS") is { Length: > 0 } a
            ? a
            : "graph_query --sql \"SELECT COUNT(*) AS n FROM nodes\"";
        var env = (Environment.GetEnvironmentVariable("AITASK_CLAUDE_CODE_SMOKE_ENV") ?? "")
            .Split('|', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(pair => pair.Split('=', 2))
            .Where(pair => pair.Length == 2)
            .ToDictionary(pair => pair[0], pair => pair[1]);
        var expected = Environment.GetEnvironmentVariable("AITASK_CLAUDE_CODE_SMOKE_EXPECT");
        var path = Environment.GetEnvironmentVariable("AITASK_CLAUDE_CODE_CLI") is { Length: > 0 } cli ? cli : "claude";
        var command = $"{exe} {arguments}";

        var request = _h.Request(
            $"Run exactly this command with your command tool, once, without changing it:\n{command}\nThen reply with only the number it prints, nothing else.",
            new
            {
                AllowedCommands = new[] { exe },
                Env = env,
                Tools = "Read,Grep,Glob",
                MaxBudgetUsd = 0.05m,
                MaxTurns = 6,
                RetryMaxAttempts = 1,
                RequestTimeoutSeconds = 180
            },
            system: "You are a careful assistant. Follow the instructions exactly.",
            baseUrl: path) with { Model = "haiku" };
        var observer = new RecordingObserver();
        request.Conversation.Metadata[ClaudeCodeActivity.ObserverKey] = observer;
        var service = new ClaudeCodeLlmService(_h.Logger, new ClaudeCodeGateRegistry(), Environment.GetEnvironmentVariable);

        var result = await service.InvokeAsync(request);

        var seen = string.Join("\n", observer.Uses.Select(u => $"USE {u.Name} {u.InputJson}"))
            + "\n" + string.Join("\n", observer.Results.Select(r => $"RESULT {r.Name} error={r.IsError} {r.Elapsed.TotalMilliseconds:0} ms\n{r.Content}"));
        var report = $"success={result.IsSuccess} error={result.Error?.Message}\ncontent={result.Content}\n"
            + $"prompt={result.PromptTokens} cached={result.CachedPromptTokens} completion={result.CompletionTokens} cost={result.CostUsd} model={result.Model}\n"
            + $"--- observer\n{seen}\n--- log\n{_h.Logger.All}";
        if (Environment.GetEnvironmentVariable("AITASK_CLAUDE_CODE_SMOKE_OUT") is { Length: > 0 } output)
            File.WriteAllText(output, report);

        Assert.True(result.IsSuccess, report);
        var use = Assert.Single(observer.Uses, u => u.InputJson.Contains(exe, StringComparison.OrdinalIgnoreCase));
        var toolResult = Assert.Single(observer.Results, r => r.ToolUseId == use.Id);
        Assert.False(toolResult.IsError, report);
        var number = expected is { Length: > 0 } ? expected : System.Text.RegularExpressions.Regex.Match(toolResult.Content, @"\d+").Value;
        Assert.Contains(number, toolResult.Content);
        Assert.Contains(number, result.Content);
    }
}
