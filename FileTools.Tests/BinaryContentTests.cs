using AITaskAgent.Core.Models;
using AITaskAgent.FileTools.Tools;
using Microsoft.Extensions.Logging.Abstractions;
using System.Text;

namespace AITaskAgent.FileTools.Tests;

/// <summary>
/// Binary files are recognised by their content, not by a short list of extensions: view_file used to decode a PDF, an
/// Office document or a zip as Latin-1 and hand the model pages of noise, and the outline, code-item and edit tools read
/// them as text too. Text in UTF-16 with a BOM and Latin-1 text are still text.
/// </summary>
[Collection(FileToolsConfigurationCollection.Name)]
public sealed class BinaryContentTests : IDisposable
{
    private readonly string _originalRoot = FileToolsConfiguration.RootDirectory;
    private readonly string _root = Path.Combine(Path.GetTempPath(), "fta-bin-" + Guid.NewGuid());

    public BinaryContentTests()
    {
        Directory.CreateDirectory(_root);
        FileToolsConfiguration.RootDirectory = _root;
    }

    public void Dispose()
    {
        FileToolsConfiguration.RootDirectory = _originalRoot;
        FileToolsConfiguration.ClearAdditionalAllowedDirectories();
        try { Directory.Delete(_root, recursive: true); } catch { /* best effort */ }
    }

    private static string Json(string path) => path.Replace("\\", "\\\\");

    private string Write(string name, byte[] bytes)
    {
        var path = Path.Combine(_root, name);
        File.WriteAllBytes(path, bytes);
        return path;
    }

    /// <summary>A PDF whose first kilobytes are plain text (header and an uncompressed object), as many are.</summary>
    private static byte[] Pdf() => Encoding.Latin1.GetBytes("%PDF-1.7\n%âãÏÓ\n1 0 obj\n<< /Type /Catalog /Pages 2 0 R >>\nendobj\n");

    /// <summary>The start of a zip (also .docx, .xlsx, .pptx): the local file header has NUL bytes.</summary>
    private static byte[] Zip() => [0x50, 0x4B, 0x03, 0x04, 0x14, 0x00, 0x06, 0x00, 0x08, 0x00, .. Encoding.ASCII.GetBytes("[Content_Types].xml")];

    private static async Task<string> ViewAsync(string path) =>
        await new ViewFileTool().ExecuteAsync($$"""{"AbsolutePath": "{{Json(path)}}"}""", new PipelineContext(), "test", NullLogger.Instance);

    [Theory]
    [InlineData("report.pdf")]
    [InlineData("report.txt")]
    public async Task View_file_does_not_display_a_pdf_whatever_its_extension(string name)
    {
        Assert.Equal("Binary file content not displayed.", await ViewAsync(Write(name, Pdf())));
    }

    [Theory]
    [InlineData("book.xlsx")]
    [InlineData("archive.zip")]
    [InlineData("noextension")]
    public async Task View_file_does_not_display_content_with_nul_bytes(string name)
    {
        Assert.Equal("Binary file content not displayed.", await ViewAsync(Write(name, Zip())));
    }

    [Fact]
    public async Task View_file_still_shows_utf16_with_a_bom_and_latin1_text()
    {
        var utf16 = Write("notes.txt", Encoding.Unicode.GetPreamble().Concat(Encoding.Unicode.GetBytes("línea uno\nlínea dos")).ToArray());
        var latin1 = Write("Pedido.bas", Encoding.Latin1.GetBytes("' Añade la acción\nSub Validación()\n"));

        Assert.Contains("2: línea dos", await ViewAsync(utf16));
        Assert.Contains("2: Sub Validación()", await ViewAsync(latin1));
    }

    [Fact]
    public async Task The_outline_and_the_code_item_tools_refuse_a_binary_file()
    {
        var file = Write("Pedido.cs", Zip());

        var outline = await new ViewFileOutlineTool().ExecuteAsync($$"""{"AbsolutePath": "{{Json(file)}}"}""", new PipelineContext(), "test", NullLogger.Instance);
        var item = await new ViewCodeItemTool().ExecuteAsync(
            $$"""{"File": "{{Json(file)}}", "NodePaths": ["Pedido"]}""", new PipelineContext(), "test", NullLogger.Instance);

        Assert.Contains("is a binary file", outline);
        Assert.Contains("is a binary file", item);
    }

    [Fact]
    public async Task The_edit_tools_refuse_a_binary_file_and_leave_it_as_it_was()
    {
        byte[] bytes = [.. Pdf(), 0x00, 0xFF, .. Encoding.ASCII.GetBytes("old value")];
        var file = Write("doc.pdf", bytes);

        var single = await new ReplaceFileContentTool().ExecuteAsync(
            $$"""{"TargetFile": "{{Json(file)}}", "TargetContent": "old value", "ReplacementContent": "new value"}""",
            new PipelineContext(), "test", NullLogger.Instance);
        var multi = await new MultiReplaceFileContentTool().ExecuteAsync(
            $$"""{"TargetFile": "{{Json(file)}}", "ReplacementChunks": [{"TargetContent": "old value", "ReplacementContent": "new value", "StartLine": 1, "EndLine": 10}]}""",
            new PipelineContext(), "test", NullLogger.Instance);

        Assert.Contains("is a binary file", single);
        Assert.Contains("is a binary file", multi);
        Assert.Equal(bytes, File.ReadAllBytes(file));
    }

    [Fact]
    public async Task Grep_search_skips_a_pdf_without_nul_bytes()
    {
        Write("report.pdf", Pdf());
        Write("notes.txt", Encoding.UTF8.GetBytes("Catalog of parts\n"));

        var result = await new GrepSearchTool().ExecuteAsync(
            $$"""{"SearchPath": "{{Json(_root)}}", "Query": "Catalog"}""", new PipelineContext(), "test", NullLogger.Instance);

        Assert.Contains("notes.txt", result);
        Assert.DoesNotContain("report.pdf", result);
    }
}
