using System.Text;
using AITaskAgent.LLM.Conversation.Context;
using AITaskAgent.LLM.Models;

namespace AITaskAgent.ClaudeCode.Tests;

/// <summary>
/// Which isolation flag <c>Isolation: Auto</c> picks. Measured with Claude Code 2.1.325 (docs/claude-code/AISLAMIENTO.md): <c>--safe-mode</c> lets Read, Grep and Glob
/// reach folders outside the working directory and <c>AddDirs</c>, so a call with any file tool runs under <c>--restricted</c>.
/// </summary>
public sealed class IsolationTests : IDisposable
{
    private readonly Harness _h = new();

    public void Dispose() => _h.Dispose();

    private string[] Args(object extra, Action<ConversationContext>? conversation = null)
    {
        var request = _h.Request("x", extra, conversation);
        var settings = ClaudeCodeSettings.From(request);
        using var command = ClaudeCodeCommand.Build(settings, ClaudeCodePrompt.Build(request, settings), null, _h.HostEnvironment);
        return [.. command.Arguments];
    }

    [Theory]
    [InlineData("Read,Grep,Glob")]
    [InlineData("Read")]
    [InlineData("Glob")]
    [InlineData("Write,Edit")]
    [InlineData("NotebookEdit")]
    [InlineData("read")]
    [InlineData("Read(//c/x/**)")]
    public void Auto_is_restricted_when_any_file_tool_is_on(string tools)
    {
        var args = Args(new { Tools = tools });

        Assert.Contains("--restricted", args);
        Assert.DoesNotContain("--safe-mode", args);
    }

    [Fact]
    public void Auto_is_restricted_with_the_default_tools()
    {
        Assert.Contains("--restricted", Args(new { }));
    }

    [Theory]
    [InlineData("none")]
    [InlineData("")]
    public void Auto_is_safe_when_there_are_no_file_tools(string tools)
    {
        var args = Args(new { Tools = tools });

        Assert.Contains("--safe-mode", args);
        Assert.DoesNotContain("--restricted", args);
    }

    [Fact]
    public void Auto_is_safe_for_a_tool_that_is_not_a_file_tool()
    {
        Assert.Contains("--safe-mode", Args(new { Tools = "WebSearch" }));
    }

    [Fact]
    public void Auto_is_restricted_when_the_read_tool_is_added_by_an_attachment()
    {
        var attachment = MessageAttachment.FromBytes(AttachmentKind.Pdf, "text/plain", Encoding.UTF8.GetBytes("hola"), "a.txt");
        var request = _h.Request("", new { Tools = "none" }, conversation: c => c.AddUserMessage("mira", [attachment]));
        var settings = ClaudeCodeSettings.From(request);

        Assert.Equal(IsolationMode.Safe, settings.EffectiveIsolation);
        Assert.Equal(IsolationMode.Restricted, settings.EffectiveIsolationFor(hasAttachments: true));
    }

    [Fact]
    public void Tags_mode_without_attachments_stays_safe()
    {
        Assert.Contains("--safe-mode", Args(new { ToolMode = "Tags" }));
    }

    [Theory]
    [InlineData("Safe", "--safe-mode")]
    [InlineData("Restricted", "--restricted")]
    public void An_explicit_isolation_is_respected_with_file_tools(string isolation, string flag)
    {
        Assert.Contains(flag, Args(new { Isolation = isolation }));
    }

    [Fact]
    public void An_explicit_none_adds_no_isolation_flag()
    {
        var args = Args(new { Isolation = "None" });

        Assert.DoesNotContain("--safe-mode", args);
        Assert.DoesNotContain("--restricted", args);
    }

    [Theory]
    [InlineData("Isolation", "7")]
    [InlineData("Isolation", "Safe,Restricted")]
    [InlineData("Isolation", "restrictd")]
    [InlineData("OutputMode", "5")]
    [InlineData("ToolMode", "9")]
    [InlineData("ToolMode", "Nativ")]
    [InlineData("SystemPromptMode", "3")]
    [InlineData("FrameworkTools", "4")]
    [InlineData("CommandShell", "8")]
    [InlineData("Attachments", "2")]
    [InlineData("OnMaxTurns", "6")]
    [InlineData("SessionMode", "2")]
    [InlineData("PromptCache", "9")]
    public void An_enum_option_with_a_value_that_is_not_one_of_its_names_is_a_configuration_error(string key, string value)
    {
        var options = new Dictionary<string, object> { [key] = value };

        var ex = Assert.Throws<ArgumentException>(() => ClaudeCodeSettings.From(_h.Request("x", options)));

        Assert.Contains($"{key} '{value}' is not one of", ex.Message);
    }

    [Fact]
    public async Task A_numeric_isolation_never_reaches_Claude_Code()
    {
        var result = await _h.Service.InvokeAsync(_h.Request("hola [[fake:success]]", new { Isolation = "7" }));

        Assert.False(result.IsSuccess);
        Assert.Empty(_h.Calls());
    }

    [Theory]
    [InlineData("--safe-mode")]
    [InlineData("--restricted")]
    [InlineData("--setting-sources=user")]
    [InlineData("--plugin-dir")]
    public void ExtraArgs_cannot_change_the_isolation(string flag)
    {
        var ex = Assert.Throws<ArgumentException>(() => ClaudeCodeSettings.From(_h.Request("x", new { ExtraArgs = new[] { flag } })));

        Assert.Contains("ExtraArgs contains", ex.Message);
    }

    [Fact]
    public async Task A_manual_safe_isolation_with_file_tools_logs_one_warning_for_the_service()
    {
        await _h.Service.InvokeAsync(_h.Request("hola [[fake:success]]", new { Isolation = "Safe" }));
        await _h.Service.InvokeAsync(_h.Request("hola [[fake:success]]", new { Isolation = "Safe" }));

        var warnings = _h.Logger.Entries.Where(e => e.Level == Microsoft.Extensions.Logging.LogLevel.Warning && e.Message.Contains("outside the working directory")).ToList();
        Assert.Single(warnings);
        Assert.Contains("Isolation is Safe", warnings[0].Message);
    }

    [Fact]
    public async Task Auto_and_a_safe_call_without_file_tools_log_no_isolation_warning()
    {
        await _h.Service.InvokeAsync(_h.Request("hola [[fake:success]]"));
        await _h.Service.InvokeAsync(_h.Request("hola [[fake:success]]", new { Isolation = "Safe", Tools = "none" }));

        Assert.DoesNotContain("outside the working directory", _h.Logger.All);
    }
}
