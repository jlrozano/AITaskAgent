using AITaskAgent.LLM.Constants;
using AITaskAgent.LLM.Conversation.Context;
using AITaskAgent.LLM.Models;
using Microsoft.Extensions.Logging;
using Newtonsoft.Json.Linq;

namespace AITaskAgent.ClaudeCode.Tests;

/// <summary>
/// <c>ToolMode: "tags"</c>: the tools of the request travel as text (<c>&lt;tool name="..."&gt;{json}&lt;/tool&gt;</c>), Claude Code runs without tools and the service returns
/// the tags as tool calls of the framework. Everything over the fake <c>claude</c>: no quota is spent.
/// </summary>
public sealed class ToolTagsTests : IDisposable
{
    private readonly Harness _h = new();

    public void Dispose() => _h.Dispose();

    private static readonly ToolDefinition ReadFile = new()
    {
        Name = "read_file",
        Description = "Reads a text file.",
        ParametersJsonSchema = """{"type":"object","properties":{"path":{"type":"string"}},"required":["path"]}"""
    };

    private static readonly ToolDefinition SearchCode = new()
    {
        Name = "search_code",
        Description = "Searches the code for a regular expression.",
        ParametersJsonSchema = """{"type":"object","properties":{"pattern":{"type":"string"}},"required":["pattern"]}"""
    };

    private static JObject Merge(object first, object? second)
    {
        var merged = JObject.FromObject(first);
        if (second != null)
            merged.Merge(JObject.FromObject(second));
        return merged;
    }

    private LlmRequest TagsRequest(string fakeScenario, object? extra = null)
    {
        var request = _h.Request("lee a.txt", Merge(new { ToolMode = "tags" }, extra), system: $"SISTEMA [[fake:{fakeScenario}]]");
        return new LlmRequest
        {
            Conversation = request.Conversation,
            Model = request.Model,
            SystemPrompt = request.SystemPrompt,
            BaseUrl = request.BaseUrl,
            Options = request.Options,
            Tools = [ReadFile, SearchCode]
        };
    }

    private bool Warned(string text) =>
        _h.Logger.Entries.Any(e => e.Level == LogLevel.Warning && e.Message.Contains(text, StringComparison.Ordinal));

    [Fact]
    public async Task A_well_formed_tag_comes_back_as_a_framework_tool_call_with_the_text_before_it()
    {
        var result = await _h.Service.InvokeAsync(TagsRequest("""text:Voy a leerlo.<tool name="read_file">{"path": "a.txt"}</tool>"""));

        Assert.True(result.IsSuccess, result.Error?.Message);
        var response = Assert.Single(result.Candidates);
        var call = Assert.Single(response.ToolCalls!);
        Assert.Equal("read_file", call.Name);
        Assert.Equal("a.txt", JObject.Parse(call.Arguments)["path"]!.Value<string>());
        Assert.False(string.IsNullOrEmpty(call.Id));
        Assert.Equal(FinishReason.ToolCalls, response.FinishReason);
        Assert.Equal("Voy a leerlo.", response.Content);
        Assert.Single(_h.Calls());
    }

    [Fact]
    public async Task The_call_runs_without_native_tools_and_the_catalog_is_in_the_system_prompt()
    {
        await _h.Service.InvokeAsync(TagsRequest("text:ok", new { Tools = "Read,Grep", AddDirs = new[] { "C:/x" }, McpServers = new { graph = new { Command = "x" } } }));

        var call = Assert.Single(_h.Calls());
        var args = Harness.Args(call);
        Assert.Equal("", Harness.After(args, "--tools"));
        Assert.DoesNotContain("--mcp-config", args);
        Assert.DoesNotContain("--add-dir", args);
        Assert.Contains("--safe-mode", args);
        var system = call["systemText"]!.Value<string>()!;
        Assert.Contains("<tool name=\"TOOL_NAME\">", system);
        Assert.Contains("- read_file: Reads a text file.", system);
        Assert.Contains("- search_code:", system);
        Assert.Contains("\"required\":[\"path\"]", system);
        Assert.True(Warned("ToolMode is Tags"));
    }

    [Fact]
    public async Task A_plain_answer_has_no_tool_calls_and_costs_one_call()
    {
        var result = await _h.Service.InvokeAsync(TagsRequest("text:El fichero tiene 12 líneas."));

        var response = Assert.Single(result.Candidates);
        Assert.Null(response.ToolCalls);
        Assert.Equal(FinishReason.Stop, response.FinishReason);
        Assert.Equal("El fichero tiene 12 líneas.", response.Content);
        Assert.Single(_h.Calls());
    }

    [Fact]
    public async Task Several_tags_in_one_reply_are_several_calls_in_order()
    {
        var result = await _h.Service.InvokeAsync(TagsRequest("""text:<tool name="read_file">{"path":"a"}</tool><tool name="search_code">{"pattern":"x"}</tool>"""));

        var calls = result.Candidates[0].ToolCalls!;
        Assert.Equal(["read_file", "search_code"], calls.Select(c => c.Name));
        Assert.Equal(2, calls.Select(c => c.Id).Distinct().Count());
    }

    [Fact]
    public async Task A_malformed_tag_is_a_warning_and_one_more_call_that_carries_the_problem()
    {
        var result = await _h.Service.InvokeAsync(TagsRequest("""bad-then-text:<tool name="read_file">{"path": "a.txt"}</tool>"""));

        Assert.True(result.IsSuccess, result.Error?.Message);
        Assert.Equal("read_file", Assert.Single(result.Candidates[0].ToolCalls!).Name);
        var calls = _h.Calls();
        Assert.Equal(2, calls.Count);
        Assert.True(Warned("cannot be read"));
        // The second prompt is the transcript with the bad turn and the correction note.
        Assert.StartsWith(ClaudeCodePrompt.TranscriptHeader[..20], calls[1]["stdinHead"]!.Value<string>());
        Assert.True(calls[1]["stdinChars"]!.Value<int>() > calls[0]["stdinChars"]!.Value<int>());
        // The usage of both calls is added up: it is the quota both spent.
        Assert.Equal(2 * (2 + 792 + 1000 + 40), result.TokensUsed);
    }

    [Fact]
    public async Task A_second_malformed_reply_is_not_a_failure_the_text_is_the_answer()
    {
        var result = await _h.Service.InvokeAsync(TagsRequest("""text:Ahora <tool name="read_file">{path: a}</tool>"""));

        Assert.True(result.IsSuccess, result.Error?.Message);
        var response = Assert.Single(result.Candidates);
        Assert.Null(response.ToolCalls);
        Assert.Contains("Ahora", response.Content);
        Assert.Equal(2, _h.Calls().Count);
        Assert.Equal(2, _h.Logger.Entries.Count(e => e.Level == LogLevel.Warning && e.Message.Contains("tags", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task Without_the_option_the_service_keeps_the_native_behaviour()
    {
        var request = _h.Request("hola", system: "S [[fake:text:<tool name=\"read_file\">{\"path\":\"a\"}</tool>]]");
        var native = new LlmRequest
        {
            Conversation = request.Conversation, Model = request.Model, SystemPrompt = request.SystemPrompt, BaseUrl = request.BaseUrl, Options = request.Options, Tools = [ReadFile]
        };

        var result = await _h.Service.InvokeAsync(native);

        Assert.Null(result.Candidates[0].ToolCalls);
        Assert.Contains("<tool name", result.Content);
        var args = Harness.Args(Assert.Single(_h.Calls()));
        Assert.Equal("Read,Grep,Glob", Harness.After(args, "--tools"));
    }

    [Fact]
    public async Task Streaming_in_tags_mode_carries_the_calls_as_updates()
    {
        var chunks = new List<LlmStreamChunk>();
        await foreach (var chunk in _h.Service.InvokeStreamingAsync(TagsRequest("""text:<tool name="read_file">{"path":"a"}</tool>""")))
            chunks.Add(chunk);

        var update = Assert.Single(Assert.Single(chunks).ToolCallUpdates!);
        Assert.Equal("read_file", update.FunctionName);
        Assert.Equal("""{"path":"a"}""", update.FunctionArgumentsUpdate);
    }

    [Fact]
    public void A_history_with_a_call_and_its_result_is_written_back_as_tags_and_labelled_results()
    {
        var call = new ToolCall { Id = "c1", Name = "search_code", Arguments = """{"pattern":"def f"}""" };
        var context = new ConversationContext();
        context.AddUserMessage("Find f");
        context.AddAssistantMessageWithToolCalls([call], "Searching.");
        context.AddToolMessage("c1", "src/a.py:3:def f()");
        var request = new LlmRequest { Conversation = context, Model = "sonnet", Tools = [SearchCode], Options = new JObject { ["ToolMode"] = "tags" } };

        var built = ClaudeCodePrompt.Build(request, ClaudeCodeSettings.From(request));

        Assert.Contains("[assistant]\nSearching.\n<tool name=\"search_code\">{\"pattern\":\"def f\"}</tool>", built.Prompt);
        Assert.Contains("[tool result: search_code]\nsrc/a.py:3:def f()", built.Prompt);
        Assert.Contains("- search_code:", built.System);
    }

    [Fact]
    public void In_native_mode_the_history_is_written_as_before()
    {
        var call = new ToolCall { Id = "c1", Name = "search_code", Arguments = "{}" };
        var context = new ConversationContext();
        context.AddUserMessage("Find f");
        context.AddAssistantMessageWithToolCalls([call]);
        context.AddToolMessage("c1", "r");
        var request = new LlmRequest { Conversation = context, Model = "sonnet", Tools = [SearchCode], Options = new JObject() };

        var built = ClaudeCodePrompt.Build(request, ClaudeCodeSettings.From(request));

        Assert.Contains("[assistant tool call: search_code({})]", built.Prompt);
        Assert.Contains("[tool result]\nr", built.Prompt);
        Assert.DoesNotContain("- search_code:", built.System);
    }

    [Theory]
    [InlineData("""<tool name="nope">{}</tool>""", "not one of the available tools")]
    [InlineData("""<tool name="read_file">["a"]</tool>""", "not a JSON object")]
    [InlineData("""<tool name="read_file">{path: a}</tool>""", "not valid JSON")]
    [InlineData("""text <tool name="read_file">{"path":"a"}""", "not closed")]
    [InlineData("""<tool>{"path":"a"}</tool>""", "not closed or has no name")]
    public void The_reader_reports_what_it_cannot_read_instead_of_throwing(string reply, string problem)
    {
        var parsed = ClaudeCodeToolTags.Parse(reply, [ReadFile, SearchCode]);

        Assert.Contains(parsed.Problems, p => p.Contains(problem, StringComparison.Ordinal));
        Assert.Empty(parsed.Calls);
    }

    [Fact]
    public void The_reader_accepts_an_empty_body_the_case_of_the_name_and_arguments_with_markup_inside()
    {
        var parsed = ClaudeCodeToolTags.Parse(
            "A <tool name=\"READ_FILE\"></tool>\n<tool name=\"search_code\">{\"pattern\": \"<div>.*</div>\"}</tool> done", [ReadFile, SearchCode]);

        Assert.Empty(parsed.Problems);
        Assert.Equal(["read_file", "search_code"], parsed.Calls.Select(c => c.Name));
        Assert.Equal("{}", parsed.Calls[0].Arguments);
        Assert.Equal("<div>.*</div>", JObject.Parse(parsed.Calls[1].Arguments)["pattern"]!.Value<string>());
        Assert.Equal("A \n done", parsed.Text.ReplaceLineEndings("\n"));
    }
}
