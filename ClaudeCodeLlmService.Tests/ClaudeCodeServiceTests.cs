using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using AITaskAgent.LLM.Constants;
using AITaskAgent.LLM.Models;
using AITaskAgent.LLM.Support;
using Microsoft.Extensions.Logging;
using Newtonsoft.Json.Linq;

namespace AITaskAgent.ClaudeCode.Tests;

/// <summary>
/// The provider against a fake <c>claude</c> executable (<c>claude-fake.exe</c>) that imitates the JSON and stream-json of
/// Claude Code 2.1.319: arguments, stdin, environment, result mapping, typed errors, retries, quota, concurrency, timeout.
/// No model is called.
/// </summary>
public sealed class ClaudeCodeServiceTests : IDisposable
{
    private readonly Harness _h = new();

    public void Dispose() => _h.Dispose();

    private static string Sha(string text) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)));

    // ───────────────────────── arguments, stdin, environment ─────────────────────────

    [Fact]
    public async Task Default_call_is_stateless_read_only_and_isolated()
    {
        var result = await _h.Service.InvokeAsync(_h.Request("hola [[fake:success]]", system: "Eres un analista."));

        Assert.True(result.IsSuccess, result.Error?.Message);
        var call = Assert.Single(_h.Calls());
        var args = Harness.Args(call);
        Assert.Equal("-p", args[0]);
        Assert.Equal("stream-json", Harness.After(args, "--output-format"));
        Assert.Contains("--verbose", args);
        Assert.Contains("--no-session-persistence", args);
        Assert.Equal("sonnet", Harness.After(args, "--model"));
        Assert.Contains("--restricted", args); // Read/Grep/Glob by default: --safe-mode would let them read outside the allowed folders (measured, docs/claude-code/AISLAMIENTO.md)
        Assert.DoesNotContain("--safe-mode", args);
        Assert.Contains("--strict-mcp-config", args);
        Assert.DoesNotContain("--mcp-config", args);
        Assert.Equal("Read,Grep,Glob", Harness.After(args, "--tools"));
        Assert.Equal("Read,Grep,Glob", Harness.After(args, "--allowedTools"));
        Assert.Equal("Bash,PowerShell,Edit,Write,NotebookEdit,WebFetch,WebSearch", Harness.After(args, "--disallowedTools"));
        Assert.Equal("dontAsk", Harness.After(args, "--permission-mode"));
        Assert.Equal("none", Harness.After(args, "--permission-prompts"));
        Assert.Equal("10", Harness.After(args, "--max-turns"));
        // Never what would break the isolation or the statelessness.
        foreach (var forbidden in new[] { "--resume", "--continue", "-c", "-r", "--bare", "--dangerously-skip-permissions", "--session-id" })
            Assert.DoesNotContain(forbidden, args);
        // The prompt is on stdin, not in the arguments.
        Assert.DoesNotContain(args, a => a.Contains("hola"));
        Assert.StartsWith("hola", call["stdinHead"]!.Value<string>());
    }

    [Fact]
    public async Task System_prompt_goes_in_a_temp_file_that_is_deleted_afterwards()
    {
        await _h.Service.InvokeAsync(_h.Request("pregunta", system: "SISTEMA con \"comillas\" y\nsaltos"));

        var call = Assert.Single(_h.Calls());
        var args = Harness.Args(call);
        Assert.Equal("SISTEMA con \"comillas\" y\nsaltos", call["systemText"]!.Value<string>());
        Assert.Equal(call["systemFile"]!.Value<string>(), Harness.After(args, "--system-prompt-file"));
        Assert.False(File.Exists(call["systemFile"]!.Value<string>()));
        Assert.Empty(Directory.GetFiles(Path.Combine(_h.Dir, "tmp"), "system-*.txt"));
    }

    [Fact]
    public async Task System_prompt_modes_append_and_in_prompt()
    {
        await _h.Service.InvokeAsync(_h.Request("p1", new { SystemPromptMode = "Append" }, system: "S1"));
        await _h.Service.InvokeAsync(_h.Request("p2", new { SystemPromptMode = "InPrompt" }, system: "S2"));

        var calls = _h.Calls();
        Assert.Equal("S1", calls[0]["systemText"]!.Value<string>());
        Assert.NotNull(Harness.After(Harness.Args(calls[0]), "--append-system-prompt-file"));
        Assert.Null(Harness.After(Harness.Args(calls[0]), "--system-prompt-file"));
        var inPrompt = Harness.Args(calls[1]);
        Assert.DoesNotContain("--system-prompt-file", inPrompt);
        Assert.DoesNotContain("--append-system-prompt-file", inPrompt);
        Assert.StartsWith("S2", calls[1]["stdinHead"]!.Value<string>());
    }

    [Fact]
    public async Task A_very_large_prompt_travels_intact_over_stdin()
    {
        // ~1.6 MB with accents, quotes, percent signs, shell metacharacters and newlines: far past the 32,767 characters of a Windows command line.
        var unit = "Línea ñandú \"comillas\" 'simples' %PATH% & | ^ > < ; $(x) `y` \\ \r\n tab\t€ 日本語 [[fake:echo]]\n";
        var prompt = string.Concat(Enumerable.Repeat(unit, 20_000));
        Assert.True(prompt.Length > 1_500_000);

        var result = await _h.Service.InvokeAsync(_h.Request(prompt));

        Assert.True(result.IsSuccess, result.Error?.Message);
        Assert.Equal($"LEN={prompt.Length};SHA={Sha(prompt)}", result.Content);
    }

    [Fact]
    public async Task Paths_with_spaces_and_quotes_reach_the_process_as_single_arguments()
    {
        var tricky = Path.Combine(_h.Dir, "repo with spaces & (parens) 100%");
        Directory.CreateDirectory(tricky);

        await _h.Service.InvokeAsync(_h.Request("x", new { AddDirs = new[] { tricky, @"C:\otra carpeta" } }));

        var args = Harness.Args(Assert.Single(_h.Calls()));
        var i = args.IndexOf("--add-dir");
        Assert.Equal(tricky, args[i + 1]);
        Assert.Equal(@"C:\otra carpeta", args[i + 2]);
    }

    [Fact]
    public async Task The_environment_is_minimal_and_never_carries_an_api_key()
    {
        await _h.Service.InvokeAsync(_h.Request("x"));

        var call = Assert.Single(_h.Calls());
        Assert.False(call["hasAnthropicKey"]!.Value<bool>());
        var names = call["envNames"]!.Select(n => n.Value<string>()!).ToList();
        Assert.DoesNotContain(names, n => n.StartsWith("ANTHROPIC", StringComparison.OrdinalIgnoreCase));
        Assert.Contains("DISABLE_AUTOUPDATER", names);
        Assert.Contains("FAKE_CLAUDE_LOG", names);
        var allowed = ClaudeCodeCommand.PassThroughEnvironment
            .Concat(["DISABLE_AUTOUPDATER", "FAKE_CLAUDE_LOG", "DOTNET_ROOT", "DOTNET_ROOT(x86)", "DOTNET_HOST_PATH"])
            .Concat(ClaudeCodeCommand.PromptCacheEnvironment) // set by the provider itself (PromptCache)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        // The runtime and the OS add a few variables of their own to a process (e.g. the apphost); anything of the host beyond the allowlist is a leak.
        var leaked = names.Where(n => !allowed.Contains(n) && !n.StartsWith("DOTNET_", StringComparison.OrdinalIgnoreCase)
            && !n.StartsWith("=", StringComparison.Ordinal) && !n.StartsWith("COMPLUS_", StringComparison.OrdinalIgnoreCase)).ToList();
        Assert.True(leaked.Count == 0, "variables beyond the allowlist: " + string.Join(", ", leaked));
    }

    [Theory]
    [InlineData("Env", "ANTHROPIC_API_KEY")]
    [InlineData("PassEnv", "ANTHROPIC_AUTH_TOKEN")]
    [InlineData("PassEnv", "CLAUDE_CODE_OAUTH_TOKEN")]
    public async Task Naming_a_credential_variable_in_the_configuration_is_refused(string option, string name)
    {
        var extra = option == "Env"
            ? (object)new { Env = new Dictionary<string, string> { [name] = "x" } }
            : new { PassEnv = new[] { name } };

        var result = await _h.Service.InvokeAsync(_h.Request("x", extra));

        Assert.Equal("InvalidSettings", Harness.Kind(result));
        Assert.False(result.IsRetriable);
        Assert.Empty(_h.Calls());
    }

    [Fact]
    public async Task Working_directory_defaults_to_an_empty_temp_folder_and_can_be_set()
    {
        var work = Path.Combine(_h.Dir, "work");
        Directory.CreateDirectory(work);

        await _h.Service.InvokeAsync(_h.Request("a"));
        await _h.Service.InvokeAsync(_h.Request("b", new { WorkingDirectory = work }));

        var calls = _h.Calls();
        Assert.EndsWith(Path.Combine("tmp", "cwd"), calls[0]["cwd"]!.Value<string>());
        Assert.Equal(work, calls[1]["cwd"]!.Value<string>());
    }

    [Fact]
    public async Task Mcp_servers_are_written_to_a_generated_config_and_allowed_as_a_whole()
    {
        var servers = new
        {
            McpServers = new Dictionary<string, object>
            {
                ["graph"] = new { Command = @"C:\tools\graph mcp.exe", Args = new[] { "--db", @"C:\db with space\codebase.db" } }
            }
        };

        var result = await _h.Service.InvokeAsync(_h.Request("x [[fake:mcpok]]", servers));

        Assert.True(result.IsSuccess, result.Error?.Message);
        var call = Assert.Single(_h.Calls());
        var args = Harness.Args(call);
        Assert.Contains("--restricted", args); // --safe-mode would drop the MCP servers (checked against the real CLI)
        Assert.DoesNotContain("--safe-mode", args);
        Assert.Contains("--strict-mcp-config", args);
        var config = JObject.Parse(call["mcpConfigs"]![0]!.Value<string>()!);
        Assert.Equal("stdio", config["mcpServers"]!["graph"]!["type"]!.Value<string>());
        Assert.Equal(@"C:\tools\graph mcp.exe", config["mcpServers"]!["graph"]!["command"]!.Value<string>());
        Assert.Equal(@"C:\db with space\codebase.db", config["mcpServers"]!["graph"]!["args"]![1]!.Value<string>());
        Assert.Equal("Read,Grep,Glob,mcp__graph", Harness.After(args, "--allowedTools"));
    }

    [Fact]
    public async Task Tools_empty_disables_the_built_in_tools_and_adds_no_allow_rules()
    {
        await _h.Service.InvokeAsync(_h.Request("x", new { Tools = "" }));
        await _h.Service.InvokeAsync(_h.Request("y", new { Tools = "none" }));

        foreach (var call in _h.Calls())
        {
            var args = Harness.Args(call);
            Assert.Equal("", Harness.After(args, "--tools"));
            Assert.DoesNotContain("--allowedTools", args);
        }
    }

    [Fact]
    public async Task Output_mode_json_asks_for_the_single_result_object()
    {
        var result = await _h.Service.InvokeAsync(_h.Request("x [[fake:success]]", new { OutputMode = "Json" }));

        Assert.True(result.IsSuccess, result.Error?.Message);
        var args = Harness.Args(Assert.Single(_h.Calls()));
        Assert.Equal("json", Harness.After(args, "--output-format"));
        Assert.DoesNotContain("--verbose", args);
    }

    [Fact]
    public async Task Max_tokens_goes_to_the_environment_only_when_asked()
    {
        var request = _h.Request("a") with { MaxTokens = 5000 };
        await _h.Service.InvokeAsync(request);
        var withFlag = _h.Request("b", new { PassMaxTokens = true }) with { MaxTokens = 5000 };
        await _h.Service.InvokeAsync(withFlag);

        var calls = _h.Calls();
        Assert.Equal(JTokenType.Null, calls[0]["maxOutputTokensEnv"]!.Type);
        Assert.Equal("5000", calls[1]["maxOutputTokensEnv"]!.Value<string>());
    }

    // ───────────────────────── result mapping ─────────────────────────

    [Fact]
    public async Task Result_maps_text_tokens_cache_cost_and_model()
    {
        var result = await _h.Service.InvokeAsync(_h.Request("pregunta [[fake:success]]"));

        Assert.True(result.IsSuccess, result.Error?.Message);
        Assert.StartsWith("FAKE-OK: pregunta", result.Content);
        // The fake reports 2 new + 792 cache write + 1000 cache read input tokens and 40 output tokens.
        Assert.Equal(1794, result.PromptTokens);
        Assert.Equal(40, result.CompletionTokens);
        Assert.Equal(1834, result.TokensUsed);
        Assert.Equal(1000, result.CachedPromptTokens);
        Assert.Equal(0.0123m, result.CostUsd);
        Assert.Equal("claude-sonnet-5-5", result.Model);
        Assert.Equal(FinishReason.Stop, result.FinishReason);
        Assert.Null(result.ToolCalls);
        Assert.IsType<JObject>(result.NativeResponse);
        var meter = _h.Service.Meter.Snapshot();
        Assert.Equal(1, meter.Calls);
        Assert.Equal(0, meter.Failures);
        Assert.Equal(1794, meter.Usage.Prompt);
        Assert.Equal(792, meter.Usage.CacheCreation);
        Assert.Equal(0.0123m, meter.ListCostUsd);
        Assert.Equal(1_000_000, _h.Service.GetMaxContextTokens("claude-sonnet-5-5")); // the window Claude Code reported
    }

    [Fact]
    public async Task The_prompt_is_never_logged_unless_trace_is_asked_for()
    {
        const string secret = "CODIGO-SECRETO-DEL-CLIENTE-7741";

        await _h.Service.InvokeAsync(_h.Request(secret + " [[fake:success]]", system: "SISTEMA-" + secret));

        Assert.DoesNotContain(secret, _h.Logger.All);
        await _h.Service.InvokeAsync(_h.Request(secret + " [[fake:success]]", new { TracePrompt = true }));
        Assert.Contains(secret, _h.Logger.All);
    }

    [Fact]
    public async Task Conversation_history_goes_as_a_labelled_transcript_and_a_lone_message_goes_as_it_is()
    {
        var request = _h.Request("", conversation: c =>
        {
            c.AddUserMessage("primera pregunta [[fake:success]]");
            c.AddAssistantMessage("primera respuesta");
            c.AddUserMessage("segunda pregunta");
        });

        await _h.Service.InvokeAsync(request);

        var head = Assert.Single(_h.Calls())["stdinHead"]!.Value<string>()!;
        Assert.StartsWith(ClaudeCodePrompt.TranscriptHeader, head);
        Assert.Contains("[user]\nprimera pregunta", head);
        Assert.Contains("[assistant]\nprimera respuesta", head.Length < 300 ? head : head[..300]);
    }

    [Fact]
    public async Task Json_response_format_adds_the_instruction_to_the_system_prompt()
    {
        var request = _h.Request("dame json [[fake:success]]", system: "Analista") with
        {
            ResponseFormat = new ResponseFormatOptions { Type = ResponseFormatType.JsonObject }
        };

        await _h.Service.InvokeAsync(request);

        var system = Assert.Single(_h.Calls())["systemText"]!.Value<string>()!;
        Assert.StartsWith("Analista", system);
        Assert.Contains(ClaudeCodePrompt.JsonInstruction, system);
    }

    [Fact]
    public async Task Attachments_are_refused_with_a_typed_non_retriable_failure_when_the_option_is_Reject()
    {
        var request = _h.Request("", new { Attachments = "Reject" }, conversation: c => c.AddUserMessage("mira esto", [MessageAttachment.FromBytes(AttachmentKind.Image, "image/png", new byte[] { 1, 2, 3 })]));

        var result = await _h.Service.InvokeAsync(request);

        Assert.Equal("NotSupported", Harness.Kind(result));
        Assert.False(result.IsRetriable);
        Assert.Empty(_h.Calls());
    }

    // ───────────────────────── framework tools ─────────────────────────

    private static readonly ToolDefinition[] SomeTools =
    [
        new() { Name = "view_file", Description = "d", ParametersJsonSchema = "{}" },
        new() { Name = "graph_search", Description = "d", ParametersJsonSchema = "{}" }
    ];

    [Fact]
    public async Task Framework_tools_are_ignored_with_one_warning_by_default_and_the_provider_never_returns_tool_calls()
    {
        var request = _h.Request("x [[fake:success]]") with { Tools = [.. SomeTools] };

        var first = await _h.Service.InvokeAsync(request);
        await _h.Service.InvokeAsync(request);

        Assert.True(first.IsSuccess);
        Assert.Null(first.ToolCalls);
        var warnings = _h.Logger.Entries.Where(e => e.Level == LogLevel.Warning && e.Message.Contains("ignores")).ToList();
        Assert.Single(warnings);
        Assert.Contains("graph_search, view_file", warnings[0].Message);
    }

    [Fact]
    public async Task Framework_tools_can_be_rejected_so_a_step_that_needs_them_falls_back()
    {
        var request = _h.Request("x", new { FrameworkTools = "Reject" }) with { Tools = [.. SomeTools] };

        var result = await _h.Service.InvokeAsync(request);

        Assert.Equal("NotSupported", Harness.Kind(result));
        Assert.False(result.IsRetriable);
        Assert.Empty(_h.Calls());
    }

    [Fact]
    public async Task Framework_tools_can_be_ignored_silently()
    {
        var request = _h.Request("x [[fake:success]]", new { FrameworkTools = "Ignore" }) with { Tools = [.. SomeTools] };

        await _h.Service.InvokeAsync(request);

        Assert.DoesNotContain(_h.Logger.Entries, e => e.Level == LogLevel.Warning);
    }

    // ───────────────────────── typed errors ─────────────────────────

    [Fact]
    public async Task A_quota_failure_is_typed_not_retriable_and_blocks_further_calls_for_the_cooldown()
    {
        var first = await _h.Service.InvokeAsync(_h.Request("x [[fake:quota]]", new { RetryMaxAttempts = 3 }));
        var second = await _h.Service.InvokeAsync(_h.Request("y [[fake:success]]"));

        Assert.Equal("QuotaExhausted", Harness.Kind(first));
        Assert.False(first.IsRetriable);
        Assert.Contains("usage limit", first.Error!.Message);
        // One launch only: no retry, and the next call never starts a process.
        Assert.Single(_h.Calls());
        Assert.Equal("QuotaExhausted", Harness.Kind(second));
        Assert.Contains("no call is launched", second.Error!.Message);
        Assert.Equal(1, _h.Service.Meter.Snapshot().Failures);
    }

    [Fact]
    public async Task The_quota_cooldown_ends()
    {
        var clock = DateTimeOffset.UtcNow;
        using var h = new Harness(() => clock);
        await h.Service.InvokeAsync(h.Request("x [[fake:quota]]", new { QuotaCooldownSeconds = 60 }));

        var blocked = await h.Service.InvokeAsync(h.Request("y [[fake:success]]"));
        clock = clock.AddSeconds(61);
        var afterwards = await h.Service.InvokeAsync(h.Request("z [[fake:success]]"));

        Assert.Equal("QuotaExhausted", Harness.Kind(blocked));
        Assert.True(afterwards.IsSuccess, afterwards.Error?.Message);
    }

    [Fact]
    public async Task A_transient_failure_is_retried_up_to_the_attempt_limit_and_stays_retriable()
    {
        var result = await _h.Service.InvokeAsync(_h.Request("x [[fake:transient]]", new { RetryMaxAttempts = 3 }));

        Assert.Equal("Transient", Harness.Kind(result));
        Assert.True(result.IsRetriable);
        Assert.Equal(3, _h.Calls().Count);
    }

    [Fact]
    public async Task A_transient_failure_that_clears_returns_the_answer()
    {
        var result = await _h.Service.InvokeAsync(_h.Request("x [[fake:transient-once]]"));

        Assert.True(result.IsSuccess, result.Error?.Message);
        Assert.Equal("FAKE-OK-AFTER-RETRY", result.Content);
        Assert.Equal(2, _h.Calls().Count);
        Assert.Contains(_h.Logger.Entries, e => e.Message.Contains("retrying"));
    }

    [Theory]
    [InlineData("auth", "AuthRequired")]
    [InlineData("maxturns", "MaxTurns")]
    [InlineData("budget", "BudgetExceeded")]
    [InlineData("empty", "InvalidOutput")]
    [InlineData("invalid", "InvalidOutput")]
    public async Task These_failures_are_typed_and_never_retried(string scenario, string kind)
    {
        var result = await _h.Service.InvokeAsync(_h.Request($"x [[fake:{scenario}]]", new { RetryMaxAttempts = 3 }));

        Assert.Equal(kind, Harness.Kind(result));
        Assert.False(result.IsRetriable);
        Assert.Single(_h.Calls()); // launched once, never again
    }

    [Fact]
    public async Task A_crash_reports_the_exit_code_and_stderr()
    {
        var result = await _h.Service.InvokeAsync(_h.Request("x [[fake:crash]]"));

        Assert.Equal("ExitCode", Harness.Kind(result));
        Assert.Contains("exited with code 3", result.Error!.Message);
        Assert.Contains("boom", result.Error.Message);
        Assert.False(result.IsRetriable);
    }

    [Fact]
    public async Task A_timeout_stops_the_process_and_is_retriable()
    {
        var watch = Stopwatch.StartNew();
        var request = _h.Request("x [[fake:timeout]]", new { RetryMaxAttempts = 1 }) with { RequestTimeoutSeconds = 2 };

        var result = await _h.Service.InvokeAsync(request);

        Assert.Equal("Timeout", Harness.Kind(result));
        Assert.True(result.IsRetriable);
        // The fake sleeps 120 s: returning in a few seconds means the process was killed, not waited for.
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(30), watch.Elapsed.ToString());
        Assert.Empty(_h.Calls()); // killed before it could log
    }

    [Fact]
    public async Task A_missing_executable_is_reported_before_anything_runs()
    {
        var request = _h.Request("x", baseUrl: Path.Combine(_h.Dir, "no-such-claude.exe"));

        var result = await _h.Service.InvokeAsync(request);

        Assert.Equal("CliNotFound", Harness.Kind(result));
        Assert.False(result.IsRetriable);
    }

    [Fact]
    public async Task A_script_is_refused_because_its_arguments_would_go_through_a_shell()
    {
        var script = Path.Combine(_h.Dir, "claude.cmd");
        await File.WriteAllTextAsync(script, "@echo off\r\n");

        var result = await _h.Service.InvokeAsync(_h.Request("x", baseUrl: script));

        Assert.Equal("InvalidSettings", Harness.Kind(result));
        Assert.Contains("script", result.Error!.Message);
    }

    [Theory]
    [InlineData("PermissionMode", "bypassPermissions")]
    [InlineData("ExtraArgs", "--dangerously-skip-permissions")]
    [InlineData("ExtraArgs", "--resume")]
    [InlineData("ExtraArgs", "--bare")]
    public async Task Settings_that_break_the_permission_floor_or_the_statelessness_are_refused(string option, string value)
    {
        object extra = option == "PermissionMode" ? new { PermissionMode = value } : new { ExtraArgs = new[] { value } };

        var result = await _h.Service.InvokeAsync(_h.Request("x", extra));

        Assert.Equal("InvalidSettings", Harness.Kind(result));
        Assert.Empty(_h.Calls());
    }

    [Theory]
    [InlineData("--input-format", "ToolMode")]
    [InlineData("--input-format=stream-json", "ToolMode")]
    [InlineData("--output-format", "OutputMode")]
    [InlineData("--mcp-config", "McpServers")]
    [InlineData("--strict-mcp-config", "always passes")]
    [InlineData("--permission-prompt-tool", "PermissionPrompts")]
    [InlineData("--settings", "Isolation")]
    [InlineData("--system-prompt", "SystemPromptMode")]
    [InlineData("--system-prompt-file", "SystemPromptMode")]
    [InlineData("--append-system-prompt", "SystemPromptMode")]
    [InlineData("--append-system-prompt-file", "SystemPromptMode")]
    [InlineData("--tools", "Tools")]
    [InlineData("--allowedTools", "AllowedTools")]
    [InlineData("--allowed-tools", "AllowedTools")]
    [InlineData("--disallowedTools", "DisallowedTools")]
    [InlineData("--disallowed-tools", "DisallowedTools")]
    [InlineData("--permission-mode", "PermissionMode")]
    public async Task Flags_the_provider_writes_from_its_own_options_are_refused_naming_the_option(string flag, string option)
    {
        var result = await _h.Service.InvokeAsync(_h.Request("x", new { ExtraArgs = new[] { flag } }));

        Assert.Equal("InvalidSettings", Harness.Kind(result));
        Assert.Contains(flag.Split('=')[0], result.Error!.Message);
        Assert.Contains(option, result.Error.Message);
        Assert.Empty(_h.Calls());
    }

    [Fact]
    public async Task Other_flags_in_ExtraArgs_still_go_through()
    {
        var result = await _h.Service.InvokeAsync(_h.Request("x [[fake:success]]", new { ExtraArgs = new[] { "--fallback-model", "haiku" } }));

        Assert.True(result.IsSuccess, result.Error?.Message);
        Assert.Equal("haiku", Harness.After(Harness.Args(Assert.Single(_h.Calls())), "--fallback-model"));
    }

    [Fact]
    public async Task A_cancelled_call_propagates_cancellation()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(500));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => _h.Service.InvokeAsync(_h.Request("x [[fake:timeout]]"), cts.Token));
    }

    // ───────────────────────── concurrency ─────────────────────────

    [Fact]
    public async Task At_most_the_configured_number_of_processes_run_at_once()
    {
        var calls = Enumerable.Range(0, 6)
            .Select(i => _h.Service.InvokeAsync(_h.Request($"call {i} [[fake:slow:700]]", new { MaxConcurrentRequests = 2 })))
            .ToList();

        var results = await Task.WhenAll(calls);

        Assert.All(results, r => Assert.True(r.IsSuccess, r.Error?.Message));
        // The fake writes its record after its answer, so the last one may land just after the call returned.
        for (var wait = 0; wait < 100 && _h.Calls().Count < 6; wait++)
            await Task.Delay(50);
        var spans = _h.Calls().Select(c => (Start: DateTimeOffset.Parse(c["start"]!.Value<string>()!, System.Globalization.CultureInfo.InvariantCulture), End: DateTimeOffset.Parse(c["end"]!.Value<string>()!, System.Globalization.CultureInfo.InvariantCulture))).ToList();
        Assert.Equal(6, spans.Count);
        // Process start-up is outside the span measured by the fake, so allow a few ms of slack when looking for overlap.
        var maxOverlap = spans.Max(s => spans.Count(o => o.Start < s.End.AddMilliseconds(-50) && o.End > s.Start.AddMilliseconds(50)));
        Assert.True(maxOverlap <= 2, $"overlap {maxOverlap}");
        Assert.True(maxOverlap >= 2, "the limit of 2 should let two run together");
    }

    [Fact]
    public async Task Default_concurrency_limit_is_two()
    {
        var results = await Task.WhenAll(Enumerable.Range(0, 4).Select(i => _h.Service.InvokeAsync(_h.Request($"c{i} [[fake:slow:600]]"))));

        Assert.All(results, r => Assert.True(r.IsSuccess, r.Error?.Message));
        var spans = _h.Calls().Select(c => (Start: DateTimeOffset.Parse(c["start"]!.Value<string>()!, System.Globalization.CultureInfo.InvariantCulture), End: DateTimeOffset.Parse(c["end"]!.Value<string>()!, System.Globalization.CultureInfo.InvariantCulture))).ToList();
        var maxOverlap = spans.Max(s => spans.Count(o => o.Start < s.End.AddMilliseconds(-50) && o.End > s.Start.AddMilliseconds(50)));
        Assert.True(maxOverlap <= ClaudeCodeSettings.DefaultMaxConcurrentRequests, $"overlap {maxOverlap}");
    }

    // ───────────────────────── stream control ─────────────────────────

    [Fact]
    public async Task The_turn_limit_is_enforced_from_outside_and_the_process_is_stopped()
    {
        var watch = Stopwatch.StartNew();

        var result = await _h.Service.InvokeAsync(_h.Request("x [[fake:turns:8]]", new { MaxTurns = 3 }));

        Assert.Equal("MaxTurns", Harness.Kind(result));
        Assert.False(result.IsRetriable);
        Assert.Contains("over the limit of 3", result.Error!.Message);
        Assert.Contains("Read x2", result.Error.Message);
        Assert.Empty(_h.Calls()); // stopped (killed) before the fake finished: it never logged
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(20));
    }

    [Fact]
    public async Task Within_the_turn_limit_the_call_succeeds_and_tool_calls_are_counted()
    {
        var result = await _h.Service.InvokeAsync(_h.Request("x [[fake:tools]]", new { MaxTurns = 10 }));

        Assert.True(result.IsSuccess, result.Error?.Message);
        var meter = _h.Service.Meter.Snapshot();
        Assert.Equal(3, meter.ToolCalls);
        Assert.Contains(_h.Logger.Entries, e => e.Message.Contains("Read x2") && e.Message.Contains("mcp__graph__graph_search x1"));
    }

    [Fact]
    public async Task An_mcp_server_that_does_not_connect_stops_the_call_before_the_model_runs()
    {
        var servers = new { McpServers = new Dictionary<string, object> { ["graph"] = new { Command = "x.exe" } } };

        var missing = await _h.Service.InvokeAsync(_h.Request("x [[fake:mcpmissing]]", servers));
        var failed = await _h.Service.InvokeAsync(_h.Request("x [[fake:mcpfailed]]", servers));
        var ok = await _h.Service.InvokeAsync(_h.Request("x [[fake:mcpok]]", servers));

        Assert.Equal("McpUnavailable", Harness.Kind(missing));
        Assert.Contains("graph (not listed)", missing.Error!.Message);
        Assert.Equal("McpUnavailable", Harness.Kind(failed));
        Assert.Contains("graph (failed)", failed.Error!.Message);
        Assert.False(missing.IsRetriable);
        Assert.True(ok.IsSuccess, ok.Error?.Message);
    }

    [Fact]
    public async Task A_utilization_over_the_threshold_stops_the_call_and_blocks_the_next_ones()
    {
        var stopped = await _h.Service.InvokeAsync(_h.Request("x [[fake:ratelimit:0.97]]"));
        var next = await _h.Service.InvokeAsync(_h.Request("y [[fake:success]]"));

        Assert.Equal("QuotaExhausted", Harness.Kind(stopped));
        Assert.False(stopped.IsRetriable);
        Assert.Contains("97%", stopped.Error!.Message);
        Assert.Equal("QuotaExhausted", Harness.Kind(next));
        Assert.Empty(_h.Calls());
        Assert.NotNull(_h.Service.Meter.Snapshot().RateLimit);
    }

    [Fact]
    public async Task A_utilization_under_the_threshold_passes_and_is_recorded_with_a_warning()
    {
        var result = await _h.Service.InvokeAsync(_h.Request("x [[fake:ratelimit:0.86]]"));

        Assert.True(result.IsSuccess, result.Error?.Message);
        var limit = _h.Service.Meter.Snapshot().RateLimit!;
        Assert.Equal(0.86, limit.Utilization, 3);
        Assert.Equal("seven_day", limit.WindowType);
        Assert.Contains(_h.Logger.Entries, e => e.Level == LogLevel.Warning && e.Message.Contains("subscription reports"));
    }

    [Fact]
    public async Task The_utilization_stop_can_be_switched_off()
    {
        var result = await _h.Service.InvokeAsync(_h.Request("x [[fake:ratelimit:0.99]]", new { QuotaStopUtilization = 0 }));

        Assert.True(result.IsSuccess, result.Error?.Message);
    }

    // ───────────────────────── streaming ─────────────────────────

    [Fact]
    public async Task Streaming_ends_with_one_complete_chunk_that_carries_the_usage()
    {
        // Default tools: Claude Code's own loop, so the text goes by message and the answer travels in the final chunk (StreamingTests has the rest).
        var chunks = new List<LlmStreamChunk>();
        await foreach (var chunk in _h.Service.InvokeStreamingAsync(_h.Request("x [[fake:success]]")))
            chunks.Add(chunk);

        var only = Assert.Single(chunks);
        Assert.True(only.IsComplete);
        Assert.StartsWith("FAKE-OK", only.Delta);
        Assert.Equal(1794, only.PromptTokens);
        Assert.Equal(40, only.CompletionTokens);
        Assert.Equal(1000, only.CachedPromptTokens);
    }

    [Fact]
    public async Task Streaming_failures_surface_as_the_typed_provider_exception()
    {
        var ex = await Assert.ThrowsAsync<LlmProviderException>(async () =>
        {
            await foreach (var _ in _h.Service.InvokeStreamingAsync(_h.Request("x [[fake:quota]]")))
            {
            }
        });

        Assert.False(ex.IsRetriable);
    }

    // ───────────────────────── prompt cache, commands, resume (2.1.325) ─────────────────────────

    private ClaudeCodeCommand BuildCommand(object extra)
    {
        var request = _h.Request("x", extra);
        var settings = ClaudeCodeSettings.From(request);
        return ClaudeCodeCommand.Build(settings, ClaudeCodePrompt.Build(request, settings), null, _h.HostEnvironment);
    }

    [Fact]
    public void The_prompt_cache_goes_to_the_environment_by_call_shape_and_an_explicit_env_wins()
    {
        using (var single = BuildCommand(new { Tools = "" }))
        {
            Assert.Equal("1", single.Environment["DISABLE_PROMPT_CACHING"]);
            Assert.False(single.Environment.ContainsKey("CLAUDE_CODE_PROMPT_CACHE_TTL"));
        }

        using (var loop = BuildCommand(new { Tools = "Read,Grep,Glob" }))
        {
            Assert.Equal("5m", loop.Environment["CLAUDE_CODE_PROMPT_CACHE_TTL"]);
            Assert.False(loop.Environment.ContainsKey("DISABLE_PROMPT_CACHING"));
        }

        using var explicitEnv = BuildCommand(new { Tools = "", Env = new Dictionary<string, string> { ["CLAUDE_CODE_PROMPT_CACHE_TTL"] = "1h" } });
        Assert.Equal("1h", explicitEnv.Environment["CLAUDE_CODE_PROMPT_CACHE_TTL"]);
        Assert.False(explicitEnv.Environment.ContainsKey("DISABLE_PROMPT_CACHING"));
        Assert.Equal("Env", explicitEnv.PromptCacheApplied);
    }

    [Fact]
    public void Allowed_commands_become_narrow_rules_of_the_command_tool_with_the_path_normalized()
    {
        // On Windows the path is given with backslashes to check that the rule is written with forward slashes; elsewhere a
        // backslash is not a separator and the path is given as it is.
        var exe = OperatingSystem.IsWindows() ? Harness.FakeExe.Replace('/', '\\') : Harness.FakeExe;
        var shell = OperatingSystem.IsWindows() ? "PowerShell" : "Bash";
        using var command = BuildCommand(new { AllowedCommands = new[] { exe } });

        var args = command.Arguments;
        Assert.Contains(shell, Harness.After(args, "--tools")!.Split(','));
        var allowed = Harness.After(args, "--allowedTools")!.Split(',');
        Assert.Contains($"{shell}({Harness.FakeExe.Replace('\\', '/')} *)", allowed);
        Assert.DoesNotContain(shell, allowed);
        Assert.DoesNotContain(shell, Harness.After(args, "--disallowedTools")!.Split(','));
        Assert.Contains("--restricted", args);

        // Named by hand in DisallowedTools, the shell the commands need is a configuration error, not a silent override.
        var ex = Assert.Throws<ArgumentException>(() => ClaudeCodeSettings.From(_h.Request("x", new { AllowedCommands = new[] { exe }, DisallowedTools = shell })));
        Assert.Contains("denies it", ex.Message);

        // Whatever the case it is written in, as WritableDirs checks the write tools.
        var lower = Assert.Throws<ArgumentException>(() => ClaudeCodeSettings.From(_h.Request("x", new { AllowedCommands = new[] { exe }, DisallowedTools = shell.ToLowerInvariant() })));
        Assert.Contains("denies it", lower.Message);
    }

    [Fact]
    public void A_command_tool_in_Tools_is_never_allowed_whole()
    {
        using var command = BuildCommand(new { Tools = "Read,Bash,PowerShell" });

        var allowed = Harness.After(command.Arguments, "--allowedTools")!.Split(',');
        Assert.Equal(new[] { "Read" }, allowed);

        // Nor through AllowedTools: a bare command tool or a catch-all pattern is a configuration error.
        foreach (var rule in new[] { "Bash", "PowerShell(*)", "Bash( * )" })
            Assert.Contains("allows every command", Assert.Throws<ArgumentException>(() => ClaudeCodeSettings.From(_h.Request("x", new { AllowedTools = new[] { rule } }))).Message);
        Assert.Null(Record.Exception(() => ClaudeCodeSettings.From(_h.Request("x", new { AllowedTools = new[] { "Bash(git status *)" } }))));
    }

    [Fact]
    public void An_allowed_command_whose_path_has_spaces_is_refused()
    {
        var exe = Path.Combine(_h.Dir, "con espacio", "tool.exe");
        Directory.CreateDirectory(Path.GetDirectoryName(exe)!);
        File.WriteAllText(exe, "");

        var ex = Assert.Throws<ArgumentException>(() => ClaudeCodeSettings.From(_h.Request("x", new { AllowedCommands = new[] { exe } })));
        Assert.Contains("contains spaces", ex.Message);
    }

    [Fact]
    public async Task A_stop_for_max_turns_resumes_the_session_once_for_the_answer_and_adds_up_both_runs()
    {
        var configDir = Path.Combine(_h.Dir, "claude-config");
        var request = _h.Request("investiga", new
        {
            MaxTurns = 3,
            OnMaxTurns = "ResumeForAnswer",
            Env = new Dictionary<string, string> { ["CLAUDE_CONFIG_DIR"] = configDir }
        }, system: "[[fake:resume:8]]");

        var result = await _h.Service.InvokeAsync(request);

        Assert.True(result.IsSuccess, result.Error?.Message);
        Assert.Equal("FAKE-RESUMED", result.Content);
        // Only the resumed run logs (the first was killed); it found the session the first run saved under the id the service chose.
        var call = Assert.Single(_h.Calls());
        var args = Harness.Args(call);
        Assert.NotNull(Harness.After(args, "--resume"));
        Assert.DoesNotContain("--no-session-persistence", args);
        Assert.StartsWith("Stop investigating", call["stdinHead"]!.Value<string>());
        // Stopped run: 4 distinct messages (each printed on two lines) of 2 + 100 + 1000 prompt and 10 output; resumed run: 1794 and 40.
        Assert.Equal(4 * 1102 + 1794, result.PromptTokens);
        Assert.Equal(4 * 10 + 40, result.CompletionTokens);
        Assert.Equal(4 * 1000 + 1000, result.CachedPromptTokens);
        Assert.Equal(2, _h.Service.Meter.Snapshot().Calls);
        Assert.Empty(Directory.GetFiles(configDir, "*.jsonl", SearchOption.AllDirectories));
    }

    [Fact]
    public async Task A_stop_by_the_cli_own_max_turns_also_resumes_the_session()
    {
        var configDir = Path.Combine(_h.Dir, "claude-config");
        var request = _h.Request("investiga", new
        {
            MaxTurns = 10,
            OnMaxTurns = "ResumeForAnswer",
            Env = new Dictionary<string, string> { ["CLAUDE_CONFIG_DIR"] = configDir }
        }, system: "[[fake:resume:2:cli]]");

        var result = await _h.Service.InvokeAsync(request);

        Assert.True(result.IsSuccess, result.Error?.Message);
        Assert.Equal("FAKE-RESUMED", result.Content);
        var calls = _h.Calls();
        Assert.Equal(2, calls.Count);
        Assert.NotNull(Harness.After(Harness.Args(calls[0]), "--session-id"));
        Assert.Equal(Harness.After(Harness.Args(calls[0]), "--session-id"), Harness.After(Harness.Args(calls[1]), "--resume"));
        Assert.Equal(2 * 10 + 40, result.CompletionTokens);
        Assert.Empty(Directory.GetFiles(configDir, "*.jsonl", SearchOption.AllDirectories));
    }

    // ───────────────────────── SessionMode Conversation ─────────────────────────

    private LlmRequest ConversationRequest(AITaskAgent.LLM.Conversation.Context.ConversationContext context, string configDir) => new()
    {
        Conversation = context,
        Model = "sonnet",
        SystemPrompt = "[[fake:session]]",
        BaseUrl = Harness.FakeExe,
        Options = _h.Options(new
        {
            SessionMode = "Conversation",
            Env = new Dictionary<string, string> { ["CLAUDE_CONFIG_DIR"] = configDir }
        })
    };

    private static ClaudeCodeSessionState? StateOf(AITaskAgent.LLM.Conversation.Context.ConversationContext context) =>
        ClaudeCodeSessionState.Parse(context.Metadata.GetValueOrDefault(ClaudeCodeLlmService.SessionMetadataKey));

    [Fact]
    public async Task A_second_call_on_the_same_conversation_resumes_the_session_and_sends_only_the_new_message()
    {
        var configDir = Path.Combine(_h.Dir, "claude-config");
        var context = new AITaskAgent.LLM.Conversation.Context.ConversationContext();
        context.AddUserMessage("primera pregunta");

        var first = await _h.Service.InvokeAsync(ConversationRequest(context, configDir));
        Assert.True(first.IsSuccess, first.Error?.Message);
        var firstState = StateOf(context);
        Assert.NotNull(firstState);
        Assert.Equal(ClaudeCodeSessionState.Fingerprint(new Message { Role = LlmConstants.MessageRoles.User, Content = "primera pregunta" }), firstState.LastUserHash);
        Assert.Equal(0.01m, firstState.Cost);

        context.AddAssistantMessage(first.Content);
        context.AddUserMessage("segunda");
        var second = await _h.Service.InvokeAsync(ConversationRequest(context, configDir));
        Assert.True(second.IsSuccess, second.Error?.Message);

        var calls = _h.Calls();
        Assert.Equal(2, calls.Count);
        var firstArgs = Harness.Args(calls[0]);
        Assert.Equal(firstState.Id, Harness.After(firstArgs, "--session-id"));
        Assert.DoesNotContain("--no-session-persistence", firstArgs);
        Assert.Equal("primera pregunta", calls[0]["stdinHead"]!.Value<string>());
        var secondArgs = Harness.Args(calls[1]);
        Assert.Equal(firstState.Id, Harness.After(secondArgs, "--resume"));
        Assert.DoesNotContain("--session-id", secondArgs);
        Assert.DoesNotContain("--no-session-persistence", secondArgs);
        Assert.Equal(Harness.After(firstArgs, "--tools"), Harness.After(secondArgs, "--tools"));
        Assert.Equal("segunda", calls[1]["stdinHead"]!.Value<string>());
        Assert.Equal(ClaudeCodeSessionState.Fingerprint(new Message { Role = LlmConstants.MessageRoles.User, Content = "segunda" }), StateOf(context)!.LastHash);
        Assert.Equal(firstState.Id, StateOf(context)!.Id);
        Assert.Contains("session resumed", _h.Logger.All);
        Assert.Contains("(1 messages sent)", _h.Logger.All);
    }

    [Fact]
    public async Task The_cost_of_a_resumed_call_is_the_difference_with_what_the_session_had_reported()
    {
        var configDir = Path.Combine(_h.Dir, "claude-config");
        var context = new AITaskAgent.LLM.Conversation.Context.ConversationContext();
        context.AddUserMessage("uno");
        var first = await _h.Service.InvokeAsync(ConversationRequest(context, configDir));
        context.AddAssistantMessage(first.Content);
        context.AddUserMessage("dos");

        var second = await _h.Service.InvokeAsync(ConversationRequest(context, configDir));

        Assert.Equal(0.01m, first.CostUsd);
        Assert.Equal(0.01m, second.CostUsd); // the fake reports 0.02 for the session; 0.02 - 0.01
        Assert.Equal(0.02m, StateOf(context)!.Cost); // the cumulative figure is what is kept
        Assert.Equal(1794, second.PromptTokens); // the tokens come from result.usage, which is the run's own
    }

    [Fact]
    public async Task A_history_that_does_not_match_what_the_session_saw_starts_a_new_session_with_the_whole_prompt()
    {
        var configDir = Path.Combine(_h.Dir, "claude-config");
        var context = new AITaskAgent.LLM.Conversation.Context.ConversationContext();
        context.AddUserMessage("original");
        var first = await _h.Service.InvokeAsync(ConversationRequest(context, configDir));
        var firstId = StateOf(context)!.Id;

        // Same state, but the first message is not the one the session saw.
        var changed = new AITaskAgent.LLM.Conversation.Context.ConversationContext();
        changed.AddUserMessage("cambiado");
        changed.AddAssistantMessage(first.Content);
        changed.AddUserMessage("segunda");
        changed.Metadata[ClaudeCodeLlmService.SessionMetadataKey] = context.Metadata[ClaudeCodeLlmService.SessionMetadataKey];

        var second = await _h.Service.InvokeAsync(ConversationRequest(changed, configDir));

        Assert.True(second.IsSuccess, second.Error?.Message);
        var calls = _h.Calls();
        Assert.Equal(2, calls.Count);
        var args = Harness.Args(calls[1]);
        Assert.DoesNotContain("--resume", args);
        Assert.NotEqual(firstId, Harness.After(args, "--session-id"));
        Assert.Equal(Harness.After(args, "--session-id"), StateOf(changed)!.Id);
        Assert.StartsWith(ClaudeCodePrompt.TranscriptHeader, calls[1]["stdinHead"]!.Value<string>());
        Assert.Contains("session new", _h.Logger.All);
    }

    [Fact]
    public async Task A_resume_of_a_session_that_does_not_exist_falls_back_to_a_new_session_with_one_warning()
    {
        var configDir = Path.Combine(_h.Dir, "claude-config");
        var context = new AITaskAgent.LLM.Conversation.Context.ConversationContext();
        context.AddUserMessage("primera");
        var first = await _h.Service.InvokeAsync(ConversationRequest(context, configDir));
        var firstId = StateOf(context)!.Id;
        foreach (var file in Directory.GetFiles(configDir, "*.jsonl", SearchOption.AllDirectories))
            File.Delete(file);
        context.AddAssistantMessage(first.Content);
        context.AddUserMessage("segunda");

        var second = await _h.Service.InvokeAsync(ConversationRequest(context, configDir));

        Assert.True(second.IsSuccess, second.Error?.Message);
        var calls = _h.Calls();
        Assert.Equal(3, calls.Count); // new, the resume that found nothing, new again
        Assert.Equal(firstId, Harness.After(Harness.Args(calls[1]), "--resume"));
        var args = Harness.Args(calls[2]);
        Assert.NotEqual(firstId, Harness.After(args, "--session-id"));
        Assert.StartsWith(ClaudeCodePrompt.TranscriptHeader, calls[2]["stdinHead"]!.Value<string>());
        Assert.Equal(Harness.After(args, "--session-id"), StateOf(context)!.Id);
        Assert.Equal(1, _h.Logger.Entries.Count(e => e.Level == LogLevel.Warning && e.Message.Contains("does not exist")));
        Assert.DoesNotContain(_h.Logger.Entries, e => e.Level == LogLevel.Error);
    }

    // ───────────────────────── anchor rule (Decide) ─────────────────────────

    private static Message User(string text) => new() { Role = LlmConstants.MessageRoles.User, Content = text };

    private static Message Assistant(string text, params ToolCall[] calls) =>
        new() { Role = LlmConstants.MessageRoles.Assistant, Content = text, ToolCalls = calls.Length > 0 ? [.. calls] : null };

    private static Message Result(string id, string text) => new() { Role = LlmConstants.MessageRoles.Tool, ToolCallId = id, Content = text };

    private static ToolCall Call(string id) => new() { Id = id, Name = "search", Arguments = "{}" };

    private static ClaudeCodeSessionRun Decide(ClaudeCodeSessionState? state, params Message[] turns) =>
        ClaudeCodeSessionRun.Decide(state, new ClaudeCodePrompt.Built("sys", ClaudeCodePrompt.RenderPrompt(turns, true), false, turns), tags: true);

    [Fact]
    public void Between_turns_the_user_anchor_survives_the_compaction_of_the_tool_traffic()
    {
        var u1 = User("u1");
        var state = Decide(null, u1).NextState();

        var run = Decide(state, u1, Assistant("a1"), User("u2"));

        Assert.True(run.Resumed);
        Assert.Equal("u2", run.Prompt);
        Assert.Equal(1, run.Sent);
        Assert.Equal(state.Id, run.Id);
    }

    [Fact]
    public void Rounds_inside_a_turn_send_only_the_last_result_each_time()
    {
        var u1 = User("u1");
        var a = Assistant("", Call("c1"));
        var r = Result("c1", "result-one");
        var state1 = Decide(null, u1).NextState();

        var second = Decide(state1, u1, a, r);
        Assert.True(second.Resumed);
        Assert.Equal(1, second.Sent);
        Assert.Contains("result-one", second.Prompt);
        var state2 = second.NextState();
        Assert.Equal(state1.LastUserHash, state2.LastUserHash); // the tail had no user message
        Assert.Equal(ClaudeCodeSessionState.Fingerprint(r), state2.LastHash);

        var third = Decide(state2, u1, a, r, Assistant("", Call("c2")), Result("c2", "result-two"));
        Assert.True(third.Resumed);
        Assert.Equal(1, third.Sent);
        Assert.Contains("result-two", third.Prompt);
        Assert.DoesNotContain("result-one", third.Prompt);
    }

    [Fact]
    public void A_turn_answered_by_someone_else_goes_in_the_new_tail_as_a_transcript()
    {
        var u1 = User("u1");
        var state = Decide(null, u1).NextState();

        var run = Decide(state, u1, Assistant("a1"), User("u2"), Assistant("a2-ajeno"), User("u3"));

        Assert.True(run.Resumed);
        Assert.Equal(3, run.Sent);
        Assert.Equal(ClaudeCodePrompt.RenderPrompt([User("u2"), Assistant("a2-ajeno"), User("u3")], true), run.Prompt);
        Assert.StartsWith(ClaudeCodePrompt.TranscriptHeader, run.Prompt);
        Assert.Equal(ClaudeCodeSessionState.Fingerprint(User("u3")), run.NextState().LastUserHash);
    }

    [Fact]
    public void Without_an_anchor_in_the_history_it_is_a_new_session_with_the_whole_prompt()
    {
        var state = Decide(null, User("u1")).NextState();

        var run = Decide(state, User("otro"), Assistant("a1"), User("u2"));

        Assert.False(run.Resumed);
        Assert.NotEqual(state.Id, run.Id);
        Assert.Equal(3, run.Sent);
        Assert.StartsWith(ClaudeCodePrompt.TranscriptHeader, run.Prompt);
    }

    [Fact]
    public void A_repeated_user_message_anchors_on_the_one_followed_by_the_assistant()
    {
        var state = Decide(null, User("sí")).NextState();

        var run = Decide(state, User("sí"), Assistant("a1"), User("sí"));

        Assert.True(run.Resumed);
        Assert.Equal("sí", run.Prompt);
        Assert.Equal(1, run.Sent);
    }

    [Fact]
    public void An_empty_tail_a_changed_system_prompt_or_an_old_state_open_a_new_session()
    {
        var u1 = User("u1");
        var state = Decide(null, u1).NextState();

        Assert.False(Decide(state, u1, Assistant("a1")).Resumed); // nothing new after the anchor
        Message[] turns = [u1, Assistant("a1"), User("u2")];
        Assert.False(ClaudeCodeSessionRun.Decide(state, new ClaudeCodePrompt.Built("other", "p", false, turns), tags: false).Resumed);
        Assert.Null(ClaudeCodeSessionState.Parse($"v1|{Guid.NewGuid()}|2|AA|BB|"));
    }

    [Fact]
    public async Task A_changed_system_prompt_is_logged_when_the_session_is_dropped()
    {
        var configDir = Path.Combine(_h.Dir, "claude-config");
        var context = new AITaskAgent.LLM.Conversation.Context.ConversationContext();
        context.AddUserMessage("uno");
        var first = await _h.Service.InvokeAsync(ConversationRequest(context, configDir));
        context.AddAssistantMessage(first.Content);
        context.AddUserMessage("dos");
        var request = ConversationRequest(context, configDir) with { SystemPrompt = "[[fake:session]] otro" };

        var second = await _h.Service.InvokeAsync(request);

        Assert.True(second.IsSuccess, second.Error?.Message);
        Assert.DoesNotContain("--resume", Harness.Args(_h.Calls()[1]));
        Assert.Contains(_h.Logger.Entries, e => e.Level == LogLevel.Information && e.Message.Contains("system prompt changed"));
    }

    [Fact]
    public async Task A_turn_answered_by_another_provider_enters_the_next_resume_as_a_transcript()
    {
        var configDir = Path.Combine(_h.Dir, "claude-config");
        var context = new AITaskAgent.LLM.Conversation.Context.ConversationContext();
        context.AddUserMessage("u1");
        var first = await _h.Service.InvokeAsync(ConversationRequest(context, configDir));
        context.AddAssistantMessage(first.Content);
        context.AddUserMessage("u2");
        context.AddAssistantMessage("a2-ajeno");
        context.AddUserMessage("u3");

        var second = await _h.Service.InvokeAsync(ConversationRequest(context, configDir));

        Assert.True(second.IsSuccess, second.Error?.Message);
        var calls = _h.Calls();
        Assert.Equal(StateOf(context)!.Id, Harness.After(Harness.Args(calls[1]), "--resume"));
        var stdin = calls[1]["stdinHead"]!.Value<string>()!;
        Assert.StartsWith(ClaudeCodePrompt.TranscriptHeader, stdin);
        Assert.Contains("[user]\nu2", stdin);
        Assert.Contains("[assistant]\na2-ajeno", stdin);
        Assert.Contains("[user]\nu3", stdin);
        Assert.DoesNotContain("[user]\nu1", stdin);
    }

    [Fact]
    public async Task After_a_compaction_the_next_turn_resumes_with_only_the_new_user_message()
    {
        var configDir = Path.Combine(_h.Dir, "claude-config");
        var context = new AITaskAgent.LLM.Conversation.Context.ConversationContext();
        context.AddUserMessage("u1");
        var first = await _h.Service.InvokeAsync(ConversationRequest(context, configDir));
        // The history the framework leaves after a turn with tool rounds: only the pair, as the call never saw it.
        var compacted = new AITaskAgent.LLM.Conversation.Context.ConversationContext();
        compacted.AddUserMessage("u1");
        compacted.AddAssistantMessage(first.Content);
        compacted.AddUserMessage("u2");
        compacted.Metadata[ClaudeCodeLlmService.SessionMetadataKey] = context.Metadata[ClaudeCodeLlmService.SessionMetadataKey];

        var second = await _h.Service.InvokeAsync(ConversationRequest(compacted, configDir));

        Assert.True(second.IsSuccess, second.Error?.Message);
        var calls = _h.Calls();
        Assert.Equal(StateOf(context)!.Id, Harness.After(Harness.Args(calls[1]), "--resume"));
        Assert.Equal("u2", calls[1]["stdinHead"]!.Value<string>());
    }
}
