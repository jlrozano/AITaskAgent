namespace AITaskAgent.Docs.Tests;

/// <summary>The checks can fail: a wrong example, a broken directive or a dead link is caught.</summary>
public sealed class CheckerSelfTests
{
    private static IReadOnlyList<string> Compile(string markdown)
    {
        var doc = MarkdownDocument.Parse("self.md", markdown);
        Assert.Empty(doc.DirectiveErrors);
        return SnippetCompiler.Shared.Compile(CSharpSnippetTests.Parts(doc, doc.Blocks.Single(b => b.IsCSharp)));
    }

    [Fact]
    public void A_correct_example_compiles() =>
        Assert.Empty(Compile("```csharp\nvar context = new PipelineContext();\nConsole.WriteLine(context.ServiceProvider);\n```"));

    [Theory]
    [InlineData("var context = new PipelineContext();\nConsole.WriteLine(context.NoSuchMember);", "CS1061")]
    [InlineData("var step = new NoSuchStep();", "CS0246")]
    [InlineData("using AITaskAgent.NoSuchNamespace;", "CS0234")]
    [InlineData("class S : LlmTool { public override string Name => \"\"; }", "CS0534")]
    [InlineData("public void M() { undefinedVariable.Run(); }", "CS0103")]
    public void A_wrong_example_fails(string code, string expected)
    {
        var errors = Compile($"```csharp\n{code}\n```");
        Assert.Contains(errors, e => e.Contains(expected, StringComparison.Ordinal));
        Assert.All(errors, e => Assert.StartsWith("self.md:", e));
    }

    [Fact]
    public void Positions_point_into_the_document()
    {
        var errors = Compile("# Title\n\n```csharp\nvar a = 1;\nvar b = a.NoSuchMember;\n```");
        Assert.Contains(errors, e => e.StartsWith("self.md:5:", StringComparison.Ordinal));
    }

    [Fact]
    public void Context_supplies_declarations_and_is_still_checked()
    {
        const string ok = "<!-- snippet: context\nvar context = new PipelineContext();\n-->\n```csharp\nConsole.WriteLine(context.ServiceProvider);\n```";
        Assert.Empty(Compile(ok));
        const string wrong = "<!-- snippet: context\nvar context = new NoSuchContext();\n-->\n```csharp\nConsole.WriteLine(context);\n```";
        Assert.Contains(Compile(wrong), e => e.StartsWith("self.md:2:", StringComparison.Ordinal));
    }

    [Fact]
    public void Unknown_directives_and_orphans_are_errors()
    {
        Assert.NotEmpty(MarkdownDocument.Parse("self.md", "<!-- snippet: ignore -->\n```csharp\nx\n```").DirectiveErrors);
        Assert.NotEmpty(MarkdownDocument.Parse("self.md", "<!-- snippet: skip why -->\n\nText.\n\n```csharp\nx\n```").DirectiveErrors);
    }

    private const string ToolSummary = """
        public interface ITool
        {
            string Name { get; }
            bool IsReadOnly { get; }
            ToolDefinition GetDefinition();
            Task<string> ExecuteAsync(string argumentsJson, PipelineContext context, string stepName, ILogger logger, CancellationToken cancellationToken = default);
        }
        """;

    [Fact]
    public void A_correct_api_summary_matches() =>
        Assert.Empty(SignatureChecker.Shared.Check(ToolSummary, "self.md", 1, null));

    [Theory]
    [InlineData("string Name { get; }", "string Title { get; }", "no property or field 'Title'")]
    [InlineData("bool IsReadOnly { get; }", "string IsReadOnly { get; }", "is of type bool")]
    [InlineData("ToolDefinition GetDefinition();", "ToolDefinition GetDefinition(string name);", "another signature")]
    [InlineData("string stepName, ILogger logger", "ILogger logger", "another signature")]
    [InlineData("Task<string> ExecuteAsync", "Task<object> ExecuteAsync", "another signature")]
    [InlineData("public interface ITool", "public class ITool", "is an interface")]
    [InlineData("public interface ITool", "public interface IToolX", "no public type 'IToolX'")]
    public void A_wrong_api_summary_fails(string original, string replacement, string expected)
    {
        var errors = SignatureChecker.Shared.Check(ToolSummary.Replace(original, replacement, StringComparison.Ordinal), "self.md", 1, null);
        Assert.Contains(errors, e => e.Contains(expected, StringComparison.Ordinal));
    }

    [Fact]
    public void Nullable_reference_annotations_do_not_matter() =>
        Assert.Empty(SignatureChecker.Shared.Check(
            ToolSummary.Replace("string Name", "string? Name", StringComparison.Ordinal)
                .Replace("string stepName", "string? stepName", StringComparison.Ordinal), "self.md", 1, null));

    [Fact]
    public void Blocks_with_file_scoped_namespaces_combine()
    {
        const string md = "<!-- snippet: name a -->\n```csharp\nnamespace A;\npublic class X { }\n```\n\n"
            + "<!-- snippet: with a -->\n```csharp\nnamespace B;\npublic class Y : A.X { }\n```";
        var doc = MarkdownDocument.Parse("self.md", md);
        Assert.Empty(SnippetCompiler.Shared.Compile(CSharpSnippetTests.Parts(doc, doc.Blocks[1])));
    }

    [Fact]
    public void Statements_shown_alone_compile_inside_nested_wrappers()
    {
        const string md = "<!-- snippet: in class A -->\n<!-- snippet: in string M(int n) -->\n```csharp\nusing System.Text;\n\n"
            + "return new StringBuilder().Append(n).ToString();\n```";
        var doc = MarkdownDocument.Parse("self.md", md);
        Assert.Empty(SnippetCompiler.Shared.Compile(CSharpSnippetTests.Parts(doc, doc.Blocks[0])));
        var wrong = MarkdownDocument.Parse("self.md", md.Replace(".Append(n)", ".Append(m)", StringComparison.Ordinal));
        Assert.Contains(SnippetCompiler.Shared.Compile(CSharpSnippetTests.Parts(wrong, wrong.Blocks[0])),
            e => e.StartsWith("self.md:6:", StringComparison.Ordinal) && e.Contains("CS0103", StringComparison.Ordinal));
    }

    [Fact]
    public void Loose_members_of_a_summary_need_their_type()
    {
        Assert.NotEmpty(SignatureChecker.Shared.Check("bool IsReadOnly { get; }", "self.md", 1, null));
        Assert.Empty(SignatureChecker.Shared.Check("bool IsReadOnly { get; }", "self.md", 1, "ITool"));
        Assert.NotEmpty(SignatureChecker.Shared.Check("bool IsWritable { get; }", "self.md", 1, "ITool"));
    }

    [Fact]
    public void Links_are_read_outside_code_only()
    {
        var doc = MarkdownDocument.Parse("self.md", "# A\n\nSee [b](b.md#c) and ![i](img.png), not `[x](x.md)`.\n\n```text\n[y](y.md)\n```\n\n[r]: r.md\n");
        Assert.Equal(["b.md#c", "img.png", "r.md"], doc.Links.Select(l => l.Target));
        Assert.Contains("a", doc.Anchors);
    }

    [Fact]
    public void Slugs_follow_github()
    {
        Assert.Equal("tool-result-retention", MarkdownDocument.Slug("Tool result retention"));
        Assert.Equal("llmtool-recommended", MarkdownDocument.Slug("`LlmTool` (Recommended)"));
        Assert.Equal("what-is-new-in-010", MarkdownDocument.Slug("What is new in 0.1.0?"));
    }
}
