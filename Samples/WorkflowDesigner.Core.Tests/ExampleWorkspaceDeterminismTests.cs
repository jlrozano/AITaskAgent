using WorkflowDesigner.Core.Packages;
using WorkflowDesigner.Core.Validation;

namespace WorkflowDesigner.Core.Tests;

/// <summary>
/// Sources of the repository's example workspace (<c>Samples/WorkflowDesignerWeb/workspace-src/&lt;name&gt;/</c>, the layout of
/// specification §4.1) and the zips built from them (<c>workspace/workflows/&lt;name&gt;.zip</c>,
/// <c>workspace/library/configs/&lt;name&gt;.zip</c>).
/// </summary>
internal static class ExampleSources
{
    public static string SourceRoot { get; } = Repo.Path("Samples", "WorkflowDesignerWeb", "workspace-src");

    public static string WorkspaceRoot { get; } = Repo.Path("Samples", "WorkflowDesignerWeb", "workspace");

    /// <summary>The source folders, by name.</summary>
    public static IReadOnlyList<string> Names { get; } =
        Directory.GetDirectories(SourceRoot).Select(d => Path.GetFileName(d)!).Order(StringComparer.Ordinal).ToArray();

    public static string Folder(string name) => Path.Combine(SourceRoot, name);

    /// <summary>
    /// True when the example needs a plugin that is not part of the designer (<c>codebase-analysis</c> needs <c>CodebaseAnalysis</c>): it only
    /// validates and runs where that plugin is installed, which <c>CodebaseAnalysis.Designer.Tests</c> and the browser check cover. A source
    /// that still says <c>requires.extensions</c> is read as <c>requires.plugins</c>.
    /// </summary>
    public static bool NeedsExtension(string name)
        => PackageArchive.FromDirectory(Folder(name)).Manifest.Requires?.Plugins is { Count: > 0 };

    /// <summary>The versioned zip of a source: <c>workflows/</c> for a workflow, <c>library/configs/</c> for a configuration.</summary>
    public static string ZipOf(string name)
    {
        PackageContents contents = PackageArchive.FromDirectory(Folder(name));
        return contents.Manifest.Kind == PackageFormat.KindConfig
            ? Path.Combine(WorkspaceRoot, "library", "configs", name + ".zip")
            : Path.Combine(WorkspaceRoot, "workflows", name + ".zip");
    }

    /// <summary>
    /// Writes the example in the old flat layout (<c>workflows/*.yaml</c>, <c>schemas</c>, <c>prompts</c>, <c>environment.json</c>) into
    /// <paramref name="root"/>, for the tests of the migration.
    /// </summary>
    public static void CopyFlat(string root, bool withEnvironment = true)
    {
        foreach (string name in Names.Where(n => !NeedsExtension(n)))
        {
            string source = Folder(name);
            if (!File.Exists(Path.Combine(source, PackageFormat.WorkflowEntry)))
            {
                continue;
            }

            Directory.CreateDirectory(Path.Combine(root, "workflows"));
            File.Copy(Path.Combine(source, PackageFormat.WorkflowEntry), Path.Combine(root, "workflows", name + ".yaml"), overwrite: true);
            string layout = Path.Combine(source, PackageFormat.LayoutEntry);
            if (File.Exists(layout))
            {
                File.Copy(layout, Path.Combine(root, "workflows", name + ".layout.json"), overwrite: true);
            }

            foreach (string folder in new[] { PackageFormat.SchemasFolder, PackageFormat.PromptsFolder })
            {
                string from = Path.Combine(source, folder);
                if (!Directory.Exists(from))
                {
                    continue;
                }

                Directory.CreateDirectory(Path.Combine(root, folder));
                foreach (string file in Directory.GetFiles(from))
                {
                    File.Copy(file, Path.Combine(root, folder, Path.GetFileName(file)), overwrite: true);
                }
            }
        }

        if (withEnvironment)
        {
            File.Copy(Path.Combine(Folder("default"), PackageFormat.ConfigEntry), Path.Combine(root, "environment.json"), overwrite: true);
        }
    }
}

/// <summary>
/// The example zips of the repository are the output of <c>package pack</c> on their sources (RN-06): the same folder always
/// gives the same bytes, so the versioned zip must equal what the Core writes today. If a .NET upgrade changes Deflate, this
/// fails: regenerate with <c>workflow-designer package pack workspace-src/&lt;name&gt; -o &lt;zip&gt;</c>.
/// </summary>
public sealed class ExampleWorkspaceDeterminismTests
{
    public static TheoryData<string> Sources()
    {
        TheoryData<string> data = [];
        foreach (string name in ExampleSources.Names)
        {
            data.Add(name);
        }

        return data;
    }

    [Fact]
    public void Every_example_source_has_a_versioned_zip_and_the_other_way_round()
    {
        Assert.Equal(["advanced-story", "ask-and-continue", "default"], ExampleSources.Names);
        string[] zips = Directory.GetFiles(Path.Combine(ExampleSources.WorkspaceRoot, "workflows"), "*.zip")
            .Concat(Directory.GetFiles(Path.Combine(ExampleSources.WorkspaceRoot, "library"), "*.zip", SearchOption.AllDirectories))
            .Select(Path.GetFileNameWithoutExtension).Order(StringComparer.Ordinal).ToArray()!;
        Assert.Equal(ExampleSources.Names, zips);
    }

    [Theory]
    [MemberData(nameof(Sources))]
    public void Packing_the_source_gives_the_versioned_zip_byte_for_byte(string name)
    {
        byte[] packed = PackageArchive.Write(PackageArchive.FromDirectory(ExampleSources.Folder(name)));
        byte[] versioned = File.ReadAllBytes(ExampleSources.ZipOf(name));

        Assert.True(packed.AsSpan().SequenceEqual(versioned), $"{name}: the versioned zip differs from packing workspace-src/{name} (sha256 {PackageArchive.Sha256Of(packed)} vs {PackageArchive.Sha256Of(versioned)}).");
    }

    [Theory]
    [MemberData(nameof(Sources))]
    public void The_sources_have_a_fixed_valid_id_and_the_zip_the_same_one(string name)
    {
        PackageContents source = PackageArchive.FromDirectory(ExampleSources.Folder(name));
        PackageContents zip = PackageArchive.Read(ExampleSources.ZipOf(name));

        Assert.True(PackageFormat.IsValidId(source.Manifest.Id));
        Assert.Equal(source.Manifest.Id, zip.Manifest.Id);
        Assert.Equal(name, source.Manifest.Name);
    }

    [Fact]
    public void No_example_stores_a_key_in_the_clear_or_encrypted()
    {
        foreach (string name in ExampleSources.Names)
        {
            string config = File.ReadAllText(Path.Combine(ExampleSources.Folder(name), PackageFormat.ConfigEntry));
            Assert.DoesNotContain("enc:v", config, StringComparison.Ordinal);
            Assert.Contains("\"Directory\": \"contexts\"", config, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task The_example_workflows_validate_without_errors_or_warnings()
    {
        await using TestWorkspace ws = new();
        foreach (string name in ExampleSources.Names.Where(n => ExampleSources.ZipOf(n).Contains("workflows") && !ExampleSources.NeedsExtension(n)))
        {
            string target = Path.Combine(ws.Root, "workflows", name + ".zip");
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.Copy(ExampleSources.ZipOf(name), target, overwrite: true);
        }

        foreach (PackageSummary summary in ws.Packages.List().Where(p => ExampleSources.Names.Contains(p.Name) && !ExampleSources.NeedsExtension(p.Name)))
        {
            PackageSession session = ws.Packages.Open(summary.Id!).Session!;
            ValidationResult result = await ws.Validator.ValidatePackageAsync(session);
            Assert.True(result.Ok, summary.Name + ": " + string.Join(" | ", result.Errors.Select(e => e.Message)));
            Assert.Empty(result.Warnings);
            ws.Packages.Close(session);
        }
    }
}
