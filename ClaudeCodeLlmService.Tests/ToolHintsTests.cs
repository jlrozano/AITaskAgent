using Newtonsoft.Json.Linq;

namespace AITaskAgent.ClaudeCode.Tests;

/// <summary>
/// <c>ToolNameHints</c>, <c>DenyReadPaths</c> and <c>TurnBudgetHint</c>: the paragraph at the head of the system prompt and the deny rules.
/// Generic by construction: the pairs and the paths come from the configuration, nothing from a project.
/// </summary>
public sealed class ToolHintsTests : IDisposable
{
    private readonly Harness _h = new();

    public void Dispose() => _h.Dispose();

    [Fact]
    public async Task Hints_go_at_the_head_of_the_system_prompt_and_the_step_prompt_follows()
    {
        var result = await _h.Service.InvokeAsync(_h.Request("hola", new
        {
            Tools = "Read,Grep",
            ToolNameHints = new Dictionary<string, string> { ["view_file"] = "Read", ["graph_search"] = "mcp__graph__graph_search" }
        }, system: "SYSTEM-DEL-PASO"));

        Assert.True(result.IsSuccess, result.Error?.Message);
        var system = Assert.Single(_h.Calls())["systemText"]!.Value<string>()!;
        Assert.StartsWith("Tool names.", system);
        Assert.Contains("- `graph_search` -> `mcp__graph__graph_search`", system);
        Assert.Contains("- `view_file` -> `Read`", system);
        Assert.EndsWith("SYSTEM-DEL-PASO", system);
    }

    [Fact]
    public async Task Without_hints_the_system_prompt_is_untouched()
    {
        await _h.Service.InvokeAsync(_h.Request("hola", system: "SYSTEM-DEL-PASO"));

        Assert.Equal("SYSTEM-DEL-PASO", Assert.Single(_h.Calls())["systemText"]!.Value<string>());
    }

    [Fact]
    public async Task Deny_paths_become_read_grep_and_glob_deny_rules_next_to_the_default_ones()
    {
        await _h.Service.InvokeAsync(_h.Request("hola", new { DenyReadPaths = new[] { "//c/repo/Vuelta.*/**", "//c/repo/**/lib/**" } }));

        var args = Harness.Args(Assert.Single(_h.Calls()));
        var rules = Harness.After(args, "--disallowedTools")!.Split(',');
        Assert.Contains("Bash", rules);
        Assert.Contains("Read(//c/repo/Vuelta.*/**)", rules);
        Assert.Contains("Grep(//c/repo/Vuelta.*/**)", rules);
        Assert.Contains("Glob(//c/repo/**/lib/**)", rules);
    }

    [Fact]
    public void The_paragraph_mentions_blocked_folders_and_the_turn_budget_only_when_asked_and_only_with_tools()
    {
        var withTools = Settings(new { Tools = "Read", DenyReadPaths = new[] { "//c/x/**" }, TurnBudgetHint = true, MaxTurns = 25 });
        var paragraph = ClaudeCodeHints.Paragraph(withTools);
        Assert.Contains("out of scope", paragraph);
        Assert.Contains("at most 25 model round trips", paragraph);
        Assert.DoesNotContain("Tool names.", paragraph);

        var noTools = Settings(new { Tools = "", DenyReadPaths = new[] { "//c/x/**" }, TurnBudgetHint = true });
        Assert.Equal("", ClaudeCodeHints.Paragraph(noTools));
        Assert.Equal("", ClaudeCodeHints.Paragraph(Settings(new { Tools = "Read" })));
    }

    [Fact]
    public void The_verify_hint_is_added_only_when_asked_and_only_with_tools()
    {
        Assert.Contains("not evidence", ClaudeCodeHints.Paragraph(Settings(new { Tools = "Read", VerifyHint = true })));
        Assert.Equal("", ClaudeCodeHints.Paragraph(Settings(new { Tools = "", VerifyHint = true })));
        Assert.Equal("", ClaudeCodeHints.Paragraph(Settings(new { Tools = "Read" })));
    }

    [Fact]
    public void The_paragraph_says_where_the_files_are_when_there_are_hints_and_add_dirs()
    {
        var paragraph = ClaudeCodeHints.Paragraph(Settings(new { Tools = "Read", AddDirs = new[] { "C:/repo" }, ToolNameHints = new Dictionary<string, string> { ["view_file"] = "Read" } }));
        Assert.Contains("Where the files are: `C:/repo`", paragraph);
        Assert.Equal("", ClaudeCodeHints.Paragraph(Settings(new { Tools = "Read", AddDirs = new[] { "C:/repo" } })));
    }

    private ClaudeCodeSettings Settings(object options) => ClaudeCodeSettings.From(_h.Request("x", options));
}
