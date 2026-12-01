using AITaskAgent.Core.Models;
using AITaskAgent.FileTools.Streaming;
using Microsoft.Extensions.Logging.Abstractions;

namespace AITaskAgent.FileTools.Tests;

/// <summary>
/// WriteFileTagHandler is a second entry point to the sandbox: the &lt;write_file&gt; XML tag an LLM can
/// emit inline in its response text. It is checked against FileToolsConfiguration, as the tools are,
/// but through its own code path, so it needs its own traversal coverage.
/// </summary>
[Collection(FileToolsConfigurationCollection.Name)]
public class WriteFileTagHandlerTests : IDisposable
{
    private readonly string _baseDirectory = Path.Combine(Path.GetTempPath(), "fta-tests-tag-" + Guid.NewGuid());
    private readonly string _originalRoot = FileToolsConfiguration.RootDirectory;

    public WriteFileTagHandlerTests()
    {
        Directory.CreateDirectory(_baseDirectory);
        FileToolsConfiguration.RootDirectory = _baseDirectory;
    }

    public void Dispose()
    {
        FileToolsConfiguration.RootDirectory = _originalRoot;
        try { Directory.Delete(_baseDirectory, recursive: true); } catch { /* best effort */ }
    }

    private WriteFileTagHandler Handler() => new(NullLogger<WriteFileTagHandler>.Instance);

    [Fact]
    public async Task Rejects_a_relative_traversal_out_of_the_base_directory()
    {
        var attributes = new Dictionary<string, string> { ["path"] = "../escaped.txt" };

        await Assert.ThrowsAsync<UnauthorizedAccessException>(
            () => Handler().OnCompleteTagAsync(attributes, "pwned", new PipelineContext(), CancellationToken.None));

        Assert.False(File.Exists(Path.Combine(Path.GetDirectoryName(_baseDirectory)!, "escaped.txt")));
    }

    [Fact]
    public async Task Writes_a_file_inside_the_base_directory()
    {
        var attributes = new Dictionary<string, string> { ["path"] = "notes/todo.md" };

        var placeholder = await Handler().OnCompleteTagAsync(
            attributes, "buy milk", new PipelineContext(), CancellationToken.None);

        var written = Path.Combine(_baseDirectory, "notes", "todo.md");
        Assert.Equal("buy milk", await File.ReadAllTextAsync(written));
        Assert.NotNull(placeholder);
    }

    /// <summary>
    /// The placeholder used to be the model's summary verbatim. It now always states the path and
    /// size as well, because this same text is what replaces the tag in the conversation history:
    /// "Created the config file" does not say a file was written, so a model re-reading its own
    /// history could not tell the action had completed and asked for it again.
    /// </summary>
    [Fact]
    public async Task Placeholder_states_the_path_and_size_alongside_the_provided_summary()
    {
        var attributes = new Dictionary<string, string>
        {
            ["path"] = "file.txt",
            ["summary"] = "Created the config file",
        };

        var placeholder = await Handler().OnCompleteTagAsync(
            attributes, "content", new PipelineContext(), CancellationToken.None);

        Assert.Equal("[write_file: file.txt (7 bytes) — Created the config file]", placeholder);
    }

    [Fact]
    public async Task Placeholder_falls_back_to_path_and_size_when_no_summary_is_given()
    {
        var attributes = new Dictionary<string, string> { ["path"] = "file.txt" };

        var placeholder = await Handler().OnCompleteTagAsync(
            attributes, "content", new PipelineContext(), CancellationToken.None);

        Assert.Equal("[write_file: file.txt (7 bytes)]", placeholder);
    }

    [Fact]
    public async Task Overwriting_a_latin1_file_keeps_it_in_latin1()
    {
        // Before, the tag always wrote UTF-8: an ISO-8859-1 source file changed encoding under its project.
        var path = Path.Combine(_baseDirectory, "Pedido.bas");
        await File.WriteAllBytesAsync(path, System.Text.Encoding.Latin1.GetBytes("' Añade\n"));

        var placeholder = await Handler().OnCompleteTagAsync(
            new Dictionary<string, string> { ["path"] = "Pedido.bas" }, "' Corrección\n", new PipelineContext(), CancellationToken.None);

        Assert.Equal(System.Text.Encoding.Latin1.GetBytes("' Corrección\n"), await File.ReadAllBytesAsync(path));
        Assert.Equal("[write_file: Pedido.bas (13 bytes)]", placeholder);
    }

    [Fact]
    public async Task A_character_the_existing_encoding_cannot_hold_fails_the_tag_and_writes_nothing()
    {
        var path = Path.Combine(_baseDirectory, "Pedido.bas");
        var before = System.Text.Encoding.Latin1.GetBytes("' Añade\n");
        await File.WriteAllBytesAsync(path, before);

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => Handler().OnCompleteTagAsync(
            new Dictionary<string, string> { ["path"] = "Pedido.bas" }, "' 5 €\n", new PipelineContext(), CancellationToken.None));

        Assert.Contains("'€' (U+20AC)", ex.Message);
        Assert.Equal(before, await File.ReadAllBytesAsync(path));
    }

    [Fact]
    public async Task Throws_when_the_path_attribute_is_missing()
    {
        await Assert.ThrowsAsync<InvalidOperationException>(
            () => Handler().OnCompleteTagAsync(
                new Dictionary<string, string>(), "content", new PipelineContext(), CancellationToken.None));
    }
}
