using System.Text.Json.Nodes;
using AITaskAgent.Support.Template;

namespace AITaskAgent.LLM.AspNetCore.Tests;

public sealed class StoreTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "llmcfg-store-" + Guid.NewGuid().ToString("N")[..10]);

    public StoreTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try
        {
            Directory.Delete(_dir, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    [Fact]
    public async Task The_file_store_creates_missing_files_and_nested_sections()
    {
        string path = Path.Combine(_dir, "sub", "appsettings.json");
        JsonFileLlmEnvironmentStore store = new(path);
        Assert.Null(await store.ReadAsync());

        await store.WriteAsync(new JsonObject { ["Providers"] = new JsonObject() });
        Assert.NotNull(await store.ReadAsync());
        JsonNode file = JsonNode.Parse(File.ReadAllText(path))!;
        Assert.NotNull(file["AITaskAgent"]!["LlmProviders"]!["Providers"]);
    }

    [Fact]
    public async Task The_file_store_keeps_the_rest_of_the_file_reads_comments_and_matches_keys_ignoring_case()
    {
        string path = Path.Combine(_dir, "appsettings.json");
        await File.WriteAllTextAsync(path, """
            {
              // a comment
              "other": { "a": 1, },
              "aitaskagent": { "llmproviders": { "Old": true }, "Sibling": 2 }
            }
            """);
        JsonFileLlmEnvironmentStore store = new(path);
        Assert.True((bool)(await store.ReadAsync())!["Old"]!);

        await store.WriteAsync(new JsonObject { ["New"] = 1 });
        JsonNode file = JsonNode.Parse(File.ReadAllText(path))!;
        Assert.Equal(1, (int)file["other"]!["a"]!);
        Assert.Equal(2, (int)file["aitaskagent"]!["Sibling"]!);
        Assert.Equal(1, (int)file["aitaskagent"]!["llmproviders"]!["New"]!);
        Assert.Null(file["aitaskagent"]!["llmproviders"]!["Old"]);
        Assert.Null(file["AITaskAgent"]);
        Assert.Empty(Directory.GetFiles(_dir, "*.tmp"));
    }

    [Fact]
    public async Task A_custom_section_path_is_honoured()
    {
        string path = Path.Combine(_dir, "custom.json");
        JsonFileLlmEnvironmentStore store = new(path, "My:Llm");
        await store.WriteAsync(new JsonObject { ["Profiles"] = new JsonObject() });
        Assert.NotNull(JsonNode.Parse(File.ReadAllText(path))!["My"]!["Llm"]!["Profiles"]);
    }

    [Fact]
    public async Task The_folder_store_writes_the_layout_FileTemplateProvider_reads()
    {
        string folder = Path.Combine(_dir, "templates");
        FolderLlmTemplateStore store = new(folder);
        await store.WriteAsync("system_prompt", "Hello {{name}}");
        await store.WriteAsync("other.md", "Second");

        FileTemplateProvider provider = new(folder, enableCache: false);
        Assert.Equal("Hello {{name}}", provider.GetTemplate("system_prompt"));
        Assert.Equal("Second", provider.GetTemplate("other"));

        // A file written the way the framework expects shows up in the listing.
        await File.WriteAllTextAsync(Path.Combine(folder, "by_hand.md"), "x");
        Assert.Equal(["by_hand", "other", "system_prompt"], (await store.ListAsync()).Select(t => t.Name).ToArray());
        Assert.Equal("Second", await store.ReadAsync("other"));
    }

    [Theory]
    [InlineData("..")]
    [InlineData("../x")]
    [InlineData("a/b")]
    [InlineData("a\\b")]
    [InlineData("")]
    [InlineData("a b")]
    public async Task The_folder_store_refuses_dangerous_names_on_its_own(string name)
    {
        FolderLlmTemplateStore store = new(Path.Combine(_dir, "templates"));
        Assert.False(FolderLlmTemplateStore.IsValidName(name));
        await Assert.ThrowsAsync<ArgumentException>(() => store.ReadAsync(name));
        await Assert.ThrowsAsync<ArgumentException>(() => store.WriteAsync(name, "x"));
        await Assert.ThrowsAsync<ArgumentException>(() => store.DeleteAsync(name));
    }
}
