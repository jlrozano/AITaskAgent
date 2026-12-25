using Xunit.Abstractions;

namespace AITaskAgent.Docs.Tests;

/// <summary>Every C# block of the public documentation compiles against the real libraries, or says why it cannot.</summary>
public sealed class CSharpSnippetTests(ITestOutputHelper output)
{
    public static TheoryData<string> Blocks()
    {
        var data = new TheoryData<string>();
        foreach (var block in DocumentSet.Documents.SelectMany(d => d.Blocks).Where(b => b.IsCSharp))
        {
            data.Add(block.Id);
        }
        return data;
    }

    [Theory]
    [MemberData(nameof(Blocks))]
    public void Block_compiles(string block)
    {
        var (doc, code) = Find(block);
        if (code.Find("skip") is { } skip)
        {
            output.WriteLine($"skipped: {skip.Argument}");
            return;
        }
        if (code.Find("signatures") is { } signatures)
        {
            var mismatches = SignatureChecker.Shared.Check(code.Code, doc.File, code.Line,
                signatures.Argument.Length > 0 ? signatures.Argument : null);
            Assert.True(mismatches.Count == 0,
                $"{block} (API summary) does not match the code:\n{string.Join('\n', mismatches)}\n\nFix the summary: the code wins.");
            return;
        }

        var errors = SnippetCompiler.Shared.Compile(Parts(doc, code));

        Assert.True(errors.Count == 0,
            $"{block} does not compile:\n{string.Join('\n', errors)}\n\nFix the example (the code wins), or give it the context it "
            + "assumes with a hidden directive (see AITaskAgent.Docs.Tests/README.md).");
    }

    [Fact]
    public void Directives_are_well_formed()
    {
        var errors = DocumentSet.Documents.SelectMany(d => d.DirectiveErrors).ToList();
        foreach (var doc in DocumentSet.Documents)
        {
            foreach (var block in doc.Blocks)
            {
                if (block.Find("skip") is { } skip && skip.Argument.Length == 0)
                {
                    errors.Add($"{block.Id}: 'skip' needs a reason");
                }
                if (!block.IsCSharp && block.Directives.Any(d => d.Kind != "skip"))
                {
                    errors.Add($"{block.Id}: only 'skip' applies to a {block.Language} block");
                }
                foreach (var with in block.Directives.Where(d => d.Kind == "with"))
                {
                    foreach (var name in with.Argument.Split(' ', StringSplitOptions.RemoveEmptyEntries))
                    {
                        if (!doc.Contexts.ContainsKey(name) && NamedBlock(doc, name) == null)
                        {
                            errors.Add($"{block.Id}: 'with {name}': no snippet-context or block named '{name}' in {doc.File}");
                        }
                    }
                }
            }
        }
        Assert.True(errors.Count == 0, string.Join('\n', errors));
    }

    /// <summary>Counts by outcome, printed for the release notes and the reviewer (run with a detailed console logger).</summary>
    [Fact]
    public void Inventory()
    {
        var blocks = DocumentSet.Documents.SelectMany(d => d.Blocks).Where(b => b.IsCSharp).ToList();
        var skipped = blocks.Where(b => b.Find("skip") != null).ToList();
        var signatures = blocks.Count(b => b.Find("skip") == null && b.Find("signatures") != null);
        var withContext = blocks.Count(b => Exclusion(b) == null && b.Directives.Any(d => d.Kind is "with" or "context" or "in"));
        output.WriteLine($"C# blocks found: {blocks.Count}");
        output.WriteLine($"compiled as written: {blocks.Count - skipped.Count - signatures - withContext}");
        output.WriteLine($"compiled with declared context: {withContext}");
        output.WriteLine($"API summaries checked by name against the code (not compiled): {signatures}");
        output.WriteLine($"skipped: {skipped.Count}");
        foreach (var group in skipped.GroupBy(b => b.Find("skip")!.Argument).OrderByDescending(g => g.Count()))
        {
            output.WriteLine($"  {group.Count(),4}  {group.Key}  ({string.Join(", ", group.Select(b => b.Id))})");
        }
        Assert.NotEmpty(blocks);
    }

    /// <summary>Why a block is not compiled (an API summary or a skip), or null.</summary>
    internal static string? Exclusion(CodeBlock block) =>
        block.Find("skip") is { } skip ? $"skip: {skip.Argument}"
        : block.Find("signatures") != null ? "signatures"
        : null;

    internal static (MarkdownDocument Doc, CodeBlock Block) Find(string id)
    {
        var file = id[..id.LastIndexOf(':')];
        var doc = DocumentSet.Get(file);
        return (doc, doc.Blocks.Single(b => b.Id == id));
    }

    internal static List<SourcePart> Parts(MarkdownDocument doc, CodeBlock block, HashSet<CodeBlock>? visiting = null)
    {
        visiting ??= [];
        if (!visiting.Add(block))
        {
            throw new InvalidOperationException($"{block.Id}: 'with' cycle");
        }
        var parts = new List<SourcePart>();
        foreach (var directive in block.Directives)
        {
            switch (directive.Kind)
            {
                case "with":
                    foreach (var name in directive.Argument.Split(' ', StringSplitOptions.RemoveEmptyEntries))
                    {
                        if (doc.Contexts.TryGetValue(name, out var context))
                        {
                            parts.Add(new SourcePart(context.Code, doc.File, context.Line));
                        }
                        else if (NamedBlock(doc, name) is { } named)
                        {
                            parts.AddRange(Parts(doc, named, visiting));
                        }
                        else
                        {
                            throw new InvalidOperationException($"{block.Id}: 'with {name}': nothing named '{name}'");
                        }
                    }
                    break;
                case "context":
                    parts.Add(new SourcePart(directive.Body, doc.File, directive.BodyLine));
                    break;
            }
        }
        parts.Add(new SourcePart(block.Code, doc.File, block.Line,
            [.. block.Directives.Where(d => d.Kind == "in").Select(d => d.Argument)]));
        return parts;
    }

    private static CodeBlock? NamedBlock(MarkdownDocument doc, string name) =>
        doc.Blocks.FirstOrDefault(b => b.Find("name")?.Argument == name);
}
