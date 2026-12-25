using AITaskAgent.LLM.Conversation.Context;
using AITaskAgent.LLM.Models;
using AITaskAgent.LLM.Support;
using Newtonsoft.Json.Linq;
using NJsonSchema;
using AITaskAgent.CopilotCli;

namespace AITaskAgent.CopilotCli.Tests;

/// <summary>
/// Pure tests of the Copilot argv/environment builder and output parser. The expected values come from
/// the README.md of CopilotCliLlmService (recorded from two live calls of Copilot CLI 1.0.118), not from the code.
/// </summary>
[Trait("Category", "Offline")]
[Trait("Probe", "CopilotCommand")]
public sealed class CopilotCliCommandTests
{
    private static readonly string Exe = Path.GetFullPath(Path.Combine(Path.GetTempPath(), "fake-bin", "copilot.exe"));

    private static readonly string CallDir = Path.GetFullPath(Path.Combine(Path.GetTempPath(), "studio-copilot-test", "call-1"));

    private static readonly string[] ExpectedPrefix =
    [
        "-p", "<prompt>", "--output-format", "json", "--stream", "off", "--no-color", "--no-auto-update", "--no-ask-user",
        "--no-custom-instructions", "--disable-builtin-mcps", "--disallow-temp-dir",
        "--deny-tool=shell", "--deny-tool=write", "--deny-tool=read", "--deny-tool=url", "--deny-tool=memory",
        "--max-ai-credits", "30"
    ];

    private static LlmRequest Request(Action<JObject>? options = null, string? baseUrl = null, string user = "Say hello.", string? system = "Be brief.", ResponseFormatOptions? format = null)
    {
        JObject opts = [];
        options?.Invoke(opts);
        return new LlmRequest
        {
            Conversation = new ConversationContext().AddUserMessage(user),
            Model = "auto",
            SystemPrompt = system,
            BaseUrl = baseUrl ?? Exe,
            Options = opts,
            ResponseFormat = format
        };
    }

    private static string? NoHost(string name) => null;

    [Fact]
    public void Build_leaves_out_the_model_flag_when_no_model_is_given()
    {
        // It used to pass "--model" with an empty value; without the flag the CLI picks its own default model.
        LlmRequest request = Request() with { Model = "" };

        CopilotCliInvocation invocation = CopilotCliCommand.Build(request, CallDir, NoHost);

        Assert.DoesNotContain("--model", invocation.Arguments);
        Assert.DoesNotContain("", invocation.Arguments);
    }

    [Fact]
    public void Build_produces_the_recorded_argv_in_order()
    {
        CopilotCliInvocation invocation = CopilotCliCommand.Build(Request(), CallDir, NoHost);

        Assert.Equal(Exe, invocation.FileName);
        IReadOnlyList<string> args = invocation.Arguments;
        for (int i = 0; i < ExpectedPrefix.Length; i++)
        {
            string expected = ExpectedPrefix[i];
            if (expected == "<prompt>")
            {
                Assert.Contains("Say hello.", args[i]);
            }
            else
            {
                Assert.Equal(expected, args[i]);
            }
        }

        string work = Path.Combine(CallDir, "work");
        string usage = Path.Combine(CallDir, "usage.json");
        Assert.Equal(work, invocation.WorkingDirectory);
        Assert.Equal(usage, invocation.UsageFile);
        int c = ExpectedPrefix.Length;
        Assert.Equal(["-C", work, "--usage-output-file", usage, "--model", "auto"], args.Skip(c).ToArray());
        Assert.Null(invocation.StdinText);
    }

    [Theory]
    [InlineData("argv", false)]
    [InlineData("stdin", false)]
    [InlineData("argv", true)]
    [InlineData("stdin", true)]
    public void Build_never_yields_an_allow_or_yolo_argument(string transport, bool withExtras)
    {
        foreach (int credits in new[] { 0, 10, 30, 100 })
        {
            LlmRequest request = Request(o =>
            {
                o["Transport"] = transport;
                o["MaxAiCredits"] = credits;
                if (withExtras)
                {
                    o["PassEnv"] = new JArray("GH_TOKEN", "FOO");
                    o["Env"] = new JObject { ["COPILOT_ALLOW_ALL"] = "true", ["X"] = "1" };
                    o["TempDirectory"] = Path.GetTempPath();
                }
            });

            CopilotCliInvocation invocation = CopilotCliCommand.Build(request, CallDir, n => n == "GH_TOKEN" ? "secret" : null);

            Assert.DoesNotContain(invocation.Arguments, a => a.StartsWith("--allow", StringComparison.OrdinalIgnoreCase));
            Assert.DoesNotContain(invocation.Arguments, a => string.Equals(a, "--yolo", StringComparison.OrdinalIgnoreCase));
            Assert.DoesNotContain(invocation.Arguments, a => a.Contains("allow-all", StringComparison.OrdinalIgnoreCase));
            foreach (string kind in new[] { "shell", "write", "read", "url", "memory" })
            {
                Assert.Contains($"--deny-tool={kind}", invocation.Arguments);
            }
        }
    }

    [Theory]
    [InlineData(null, "30")]
    [InlineData(0, "30")]
    [InlineData(10, "30")]
    [InlineData(30, "30")]
    [InlineData(100, "100")]
    public void MaxAiCredits_below_the_CLI_minimum_is_raised_to_30(int? configured, string expected)
    {
        CopilotCliInvocation invocation = CopilotCliCommand.Build(Request(o =>
        {
            if (configured is { } value)
            {
                o["MaxAiCredits"] = value;
            }
        }), CallDir, NoHost);

        int index = invocation.Arguments.ToList().IndexOf("--max-ai-credits");
        Assert.True(index >= 0);
        Assert.Equal(expected, invocation.Arguments[index + 1]);
    }

    [Fact]
    public async Task A_schema_response_format_puts_the_instruction_and_the_schema_at_the_end_of_the_prompt()
    {
        const string schemaJson = """{"type":"object","properties":{"verdict":{"type":"string"}},"required":["verdict"]}""";
        JsonSchema schema = await JsonSchema.FromJsonAsync(schemaJson);
        LlmRequest request = Request(format: new ResponseFormatOptions { Type = ResponseFormatType.JsonObject, JsonSchema = schema });

        string prompt = CopilotCliCommand.Build(request, CallDir, NoHost).Arguments[1];

        Assert.StartsWith("Be brief.", prompt);
        Assert.Contains("user: Say hello.", prompt);
        int instruction = prompt.IndexOf("Respond with one single valid JSON object and nothing else", StringComparison.Ordinal);
        Assert.True(instruction > prompt.IndexOf("user: Say hello.", StringComparison.Ordinal), "the instruction comes after the conversation");
        Assert.Contains("It must conform to this JSON Schema:", prompt);
        Assert.EndsWith(schema.ToJson(), prompt);
    }

    [Fact]
    public void Without_a_schema_the_prompt_has_no_JSON_instruction()
    {
        string prompt = CopilotCliCommand.Build(Request(), CallDir, NoHost).Arguments[1];

        Assert.DoesNotContain("JSON", prompt);
        Assert.Equal("Be brief.\n\nuser: Say hello.", prompt);
    }

    [Fact]
    public void Stdin_transport_carries_the_body_on_stdin_and_a_fixed_instruction_in_dash_p()
    {
        CopilotCliInvocation invocation = CopilotCliCommand.Build(Request(o => o["Transport"] = "stdin", user: "SECRET-BODY"), CallDir, NoHost);

        Assert.NotNull(invocation.StdinText);
        Assert.Contains("SECRET-BODY", invocation.StdinText);
        Assert.DoesNotContain("SECRET-BODY", invocation.Arguments[1]);
        Assert.Equal("-p", invocation.Arguments[0]);
    }

    [Fact]
    public void The_default_transport_is_argv_as_decided_in_the_contract()
    {
        CopilotCliInvocation invocation = CopilotCliCommand.Build(Request(user: "BODY"), CallDir, NoHost);

        Assert.Contains("BODY", invocation.Arguments[1]);
        Assert.Null(invocation.StdinText);
    }

    [Fact]
    public void An_argv_prompt_beyond_the_command_line_limit_is_refused_not_truncated()
    {
        CopilotCliException error = Assert.Throws<CopilotCliException>(() =>
            CopilotCliCommand.Build(Request(user: new string('x', 40_000)), CallDir, NoHost));

        Assert.Equal("InvalidSettings", error.Kind);
    }

    [Fact]
    public void Environment_has_only_allowlisted_variables_PassEnv_Env_and_auto_update_off()
    {
        Dictionary<string, string> host = new(StringComparer.OrdinalIgnoreCase)
        {
            ["PATH"] = "p", ["SystemRoot"] = "C:\\Windows", ["HTTPS_PROXY"] = "proxy", ["GH_TOKEN"] = "t1", ["GITHUB_TOKEN"] = "t2",
            ["COPILOT_GITHUB_TOKEN"] = "t3", ["FAKE_COPILOT_CANARY"] = "c", ["PASSED"] = "yes", ["RANDOM_SECRET"] = "s"
        };
        LlmRequest request = Request(o =>
        {
            o["PassEnv"] = new JArray("PASSED", "MISSING");
            o["Env"] = new JObject { ["FAKE_COPILOT_LOG"] = "log.txt" };
        });

        IReadOnlyDictionary<string, string> env = CopilotCliCommand.Build(request, CallDir, n => host.GetValueOrDefault(n)).Environment;

        Assert.Equal("p", env["PATH"]);
        Assert.Equal("proxy", env["HTTPS_PROXY"]);
        Assert.Equal("yes", env["PASSED"]);
        Assert.Equal("log.txt", env["FAKE_COPILOT_LOG"]);
        Assert.Equal("false", env["COPILOT_AUTO_UPDATE"]);
        Assert.False(env.ContainsKey("MISSING"));
        foreach (string absent in new[] { "GH_TOKEN", "GITHUB_TOKEN", "COPILOT_GITHUB_TOKEN", "FAKE_COPILOT_CANARY", "RANDOM_SECRET" })
        {
            Assert.False(env.ContainsKey(absent), $"{absent} must not reach the child");
        }
    }

    [Fact]
    public void A_token_variable_reaches_the_child_only_when_named_in_PassEnv()
    {
        LlmRequest request = Request(o => o["PassEnv"] = new JArray("GH_TOKEN"));

        IReadOnlyDictionary<string, string> env = CopilotCliCommand.Build(request, CallDir, n => n == "GH_TOKEN" ? "t1" : null).Environment;

        Assert.Equal("t1", env["GH_TOKEN"]);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("copilot.exe")]
    [InlineData("bin/copilot.exe")]
    [InlineData("https://example.test/copilot")]
    public void An_empty_or_relative_BaseUrl_is_InvalidSettings(string? baseUrl)
    {
        LlmRequest request = Request() with { BaseUrl = baseUrl };

        CopilotCliException error = Assert.Throws<CopilotCliException>(() => CopilotCliCommand.Build(request, CallDir, NoHost));

        Assert.Equal("InvalidSettings", error.Kind);
    }

    [Theory]
    [InlineData("copilot.cmd")]
    [InlineData("copilot.BAT")]
    [InlineData("copilot.ps1")]
    [InlineData("copilot.sh")]
    public void A_script_BaseUrl_is_InvalidSettings(string name)
    {
        string path = Path.GetFullPath(Path.Combine(Path.GetTempPath(), "fake-bin", name));

        CopilotCliException error = Assert.Throws<CopilotCliException>(() => CopilotCliCommand.Build(Request(baseUrl: path), CallDir, NoHost));

        Assert.Equal("InvalidSettings", error.Kind);
        Assert.Contains("script", error.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void An_unknown_Transport_is_InvalidSettings()
    {
        CopilotCliException error = Assert.Throws<CopilotCliException>(() =>
            CopilotCliCommand.Build(Request(o => o["Transport"] = "pipe"), CallDir, NoHost));

        Assert.Equal("InvalidSettings", error.Kind);
    }

    // The shape recorded in the contract: JSONL, answer = data.content of the last assistant.message with no tool requests,
    // last line a "result" with exitCode.
    private const string Success = """
        {"type":"session.start","data":{"sessionId":"s"},"id":"1","timestamp":"t"}
        {"type":"assistant.message","data":{"model":"claude-sonnet-5.5","providerId":"copilot","content":"","toolRequests":[{"name":"powershell"}]},"id":"2","timestamp":"t"}
        {"type":"assistant.message","data":{"model":"claude-sonnet-5.5","providerId":"copilot","content":"{\"probe\":\"p1-argv\",\"ok\":true}","toolRequests":[]},"id":"3","timestamp":"t"}
        {"type":"model.call_final_result","data":{"model":"claude-sonnet-5.5","result":"success"},"ephemeral":true,"id":"4","timestamp":"t"}
        {"type":"some.unknown.event","data":{"x":1},"id":"5","timestamp":"t"}

        {"type":"result","timestamp":"t","sessionId":"s","exitCode":0,"usage":{"premiumRequests":1}}
        """;

    private const string UsageJson = """
        {
          "totalPremiumRequestCost": 1,
          "totalNanoAiu": 6612550000,
          "aiCreditsStatus": "complete",
          "modelMetrics": { "claude-sonnet-5.5": { "usage": { "inputTokens": 26375, "outputTokens": 19, "cacheReadTokens": 0 } } },
          "currentModel": "claude-sonnet-5.5"
        }
        """;

    [Fact]
    public void Parse_reads_answer_model_tokens_and_credits_from_the_recorded_shape()
    {
        CopilotCliReply reply = CopilotCliCommand.Parse(Success, UsageJson);

        Assert.Equal("""{"probe":"p1-argv","ok":true}""", reply.Content);
        Assert.Equal("claude-sonnet-5.5", reply.Model);
        Assert.Equal(26375, reply.PromptTokens);
        Assert.Equal(19, reply.CompletionTokens);
        Assert.Equal(6.61255m, reply.AiCredits);
        Assert.NotNull(reply.Usage);
        Assert.Equal(6612550000L, reply.Usage!.Value<long>("totalNanoAiu"));
    }

    [Fact]
    public void Parse_without_a_usage_file_still_returns_the_answer()
    {
        CopilotCliReply reply = CopilotCliCommand.Parse(Success, usageJson: null);

        Assert.Equal("""{"probe":"p1-argv","ok":true}""", reply.Content);
        Assert.Null(reply.AiCredits);
        Assert.Null(reply.PromptTokens);
    }

    [Theory]
    [InlineData("this is not json {{{ <<<garbage>>>")]
    [InlineData("")]
    public void Parse_of_unparsable_stdout_is_InvalidOutput(string stdout)
    {
        CopilotCliException error = Assert.Throws<CopilotCliException>(() => CopilotCliCommand.Parse(stdout, null));

        Assert.Equal("InvalidOutput", error.Kind);
    }

    [Fact]
    public void Parse_without_a_result_event_is_InvalidOutput()
    {
        string truncated = string.Join('\n', Success.Split('\n').Where(l => !l.Contains("\"type\":\"result\"")));

        CopilotCliException error = Assert.Throws<CopilotCliException>(() => CopilotCliCommand.Parse(truncated, UsageJson));

        Assert.Equal("InvalidOutput", error.Kind);
    }

    [Fact]
    public void Parse_with_a_failing_result_exit_code_is_ExitCode()
    {
        string failed = Success.Replace("\"exitCode\":0", "\"exitCode\":2");

        CopilotCliException error = Assert.Throws<CopilotCliException>(() => CopilotCliCommand.Parse(failed, UsageJson));

        Assert.Equal("ExitCode", error.Kind);
    }

    [Fact]
    public void Parse_without_a_final_answer_message_is_InvalidOutput()
    {
        string onlyToolRequest = string.Join('\n', Success.Split('\n').Where(l => !l.Contains("\"toolRequests\":[]")));

        CopilotCliException error = Assert.Throws<CopilotCliException>(() => CopilotCliCommand.Parse(onlyToolRequest, UsageJson));

        Assert.Equal("InvalidOutput", error.Kind);
    }
}
