using System.Text.Json;
using AITaskAgent.Core.Models;
using AITaskAgent.LLM.Tools.Abstractions;
using KitsDemo.Tools;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace KitsDemo.Tests;

/// <summary>The root of the file tools is static, so every host built rewrites it: these tests run alone.</summary>
[CollectionDefinition(nameof(FileToolsRoot), DisableParallelization = true)]
public sealed class FileToolsRoot;

/// <summary>The framework's file tools as the demo offers them: all of them, confined to the workspace folder.</summary>
[Collection(nameof(FileToolsRoot))]
public sealed class FileToolsTests : IAsyncDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "kitsdemo-filetools-" + Guid.NewGuid().ToString("N")[..8]);
    private WebApplication? _app;

    private ToolCatalog Catalog()
    {
        _app = KitsDemoApp.Build([], b => b.WebHost.UseTestServer(), dataDir: _dir);
        return _app.Services.GetRequiredService<ToolCatalog>();
    }

    private static Task<string> RunAsync(ITool tool, object arguments) =>
        tool.ExecuteAsync(JsonSerializer.Serialize(arguments), new PipelineContext(), "step", NullLogger.Instance);

    [Fact]
    public void Every_file_tool_is_offered()
    {
        string[] names =
        [
            "view_file", "write_to_file", "replace_file_content", "multi_replace_file_content", "list_dir",
            "find_by_name", "grep_search", "view_file_outline", "view_code_item",
        ];

        Assert.Equal(names.Order(), Catalog().Select(names).Select(t => t.Name).Order());
    }

    [Fact]
    public async Task A_file_is_written_inside_the_workspace_and_the_configuration_stays_out_of_reach()
    {
        ITool write = Catalog().Select(["write_to_file"]).Single();
        ITool view = _app!.Services.GetRequiredService<ToolCatalog>().Select(["view_file"]).Single();
        string configuration = Path.Combine(_dir, "llm.json");
        string before = await File.ReadAllTextAsync(configuration);

        await RunAsync(write, new { TargetFile = "note.md", Overwrite = false, CodeContent = "hello" });
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => RunAsync(write, new { TargetFile = "../../llm.json", Overwrite = true, CodeContent = "{}" }));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => RunAsync(view, new { AbsolutePath = configuration }));

        Assert.Equal("hello", await File.ReadAllTextAsync(Path.Combine(_dir, "App_Data", "workspace", "note.md")));
        Assert.Equal(before, await File.ReadAllTextAsync(configuration));
    }

    public async ValueTask DisposeAsync()
    {
        if (_app is not null)
        {
            await _app.DisposeAsync();
        }

        if (Directory.Exists(_dir))
        {
            Directory.Delete(_dir, recursive: true);
        }
    }
}
