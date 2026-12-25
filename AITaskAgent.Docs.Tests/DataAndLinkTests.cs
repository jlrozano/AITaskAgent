using System.Text.Json;
using YamlDotNet.RepresentationModel;

namespace AITaskAgent.Docs.Tests;

/// <summary>JSON and YAML blocks parse; relative links and anchors resolve.</summary>
public sealed class DataAndLinkTests
{
    public static TheoryData<string> DataBlocks()
    {
        var data = new TheoryData<string>();
        foreach (var block in DocumentSet.Documents.SelectMany(d => d.Blocks)
                     .Where(b => b.Language is "json" or "jsonc" or "yaml" or "yml"))
        {
            data.Add(block.Id);
        }
        return data;
    }

    [Theory]
    [MemberData(nameof(DataBlocks))]
    public void Block_parses(string block)
    {
        var (_, code) = CSharpSnippetTests.Find(block);
        if (CSharpSnippetTests.Exclusion(code) != null)
        {
            return;
        }

        if (code.Language is "json" or "jsonc")
        {
            // Plain json is strict; jsonc admits the comments and trailing commas of appsettings.json.
            var options = code.Language == "jsonc"
                ? new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true }
                : default;
            var ex = Record.Exception(() => JsonDocument.Parse(code.Code, options).Dispose());
            Assert.True(ex == null, $"{block} is not valid {code.Language}: {ex?.Message}");
        }
        else
        {
            var ex = Record.Exception(() => new YamlStream().Load(new StringReader(code.Code)));
            Assert.True(ex == null, $"{block} is not valid YAML: {ex?.Message}");
        }
    }

    public static TheoryData<string> Documents()
    {
        var data = new TheoryData<string>();
        foreach (var file in DocumentSet.Files)
        {
            data.Add(file);
        }
        return data;
    }

    [Theory]
    [MemberData(nameof(Documents))]
    public void Links_resolve(string file)
    {
        var doc = DocumentSet.Get(file);
        var errors = new List<string>();
        foreach (var link in doc.Links)
        {
            var target = link.Target;
            if (target.Contains("://", StringComparison.Ordinal) || target.StartsWith("mailto:", StringComparison.Ordinal))
            {
                continue;
            }
            if (Path.GetFileName(file) == "PACKAGE.md")
            {
                // PACKAGE.md is the README of the package on nuget.org, where a relative link points nowhere.
                errors.Add($"{file}:{link.Line}: relative link '{target}' in a package README (use an absolute URL)");
                continue;
            }

            var hash = target.IndexOf('#', StringComparison.Ordinal);
            var path = Uri.UnescapeDataString(hash >= 0 ? target[..hash] : target);
            var anchor = hash >= 0 ? target[(hash + 1)..] : null;

            string? targetFile = file;
            if (path.Length > 0)
            {
                var full = path.StartsWith('/')
                    ? Path.Combine(DocumentSet.Root, path.TrimStart('/'))
                    : Path.Combine(DocumentSet.Root, Path.GetDirectoryName(file) ?? "", path);
                full = Path.GetFullPath(full);
                if (!File.Exists(full) && !Directory.Exists(full))
                {
                    errors.Add($"{file}:{link.Line}: '{target}' does not exist");
                    continue;
                }
                targetFile = File.Exists(full) && full.EndsWith(".md", StringComparison.OrdinalIgnoreCase)
                    ? DocumentSet.Relative(full)
                    : null;
            }

            if (!string.IsNullOrEmpty(anchor) && targetFile != null)
            {
                var anchors = DocumentSet.Files.Contains(targetFile)
                    ? DocumentSet.Get(targetFile).Anchors
                    : MarkdownDocument.Parse(targetFile, File.ReadAllText(Path.Combine(DocumentSet.Root, targetFile))).Anchors;
                if (!anchors.Contains(anchor))
                {
                    errors.Add($"{file}:{link.Line}: anchor '#{anchor}' not found in {targetFile}");
                }
            }
        }
        Assert.True(errors.Count == 0, string.Join('\n', errors));
    }
}
