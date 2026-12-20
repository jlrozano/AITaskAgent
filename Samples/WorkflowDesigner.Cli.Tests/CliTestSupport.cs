using System.Text.Json.Nodes;
using WorkflowDesigner.Core.Packages;

namespace WorkflowDesigner.Cli.Tests;

/// <summary>Result of one CLI invocation.</summary>
internal sealed record CliResult(int ExitCode, string Out, string Err);

/// <summary>A temporary folder with helpers to write files and invoke the CLI.</summary>
internal sealed class CliSandbox : IDisposable
{
    public CliSandbox() => Root = Path.Combine(Path.GetTempPath(), "wfd-cli-tests", Guid.NewGuid().ToString("N"));

    public string Root { get; }

    /// <summary>The data folder the tests pass with <c>--data</c> (never the user's real one).</summary>
    public string Data => PathOf("data");

    public string Write(string relativePath, string content)
    {
        var path = Path.Combine(Root, relativePath);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
        return path;
    }

    public string PathOf(string relativePath) => Path.Combine(Root, relativePath);

    /// <summary>
    /// Runs the CLI in-process. Its temporary folders (<c>%TEMP%/workflow-designer-cli</c>) go to a root of this call only,
    /// and the call fails if anything is left in it afterwards: every test of every command checks that nothing leaks.
    /// With <paramref name="tempRoot"/> the caller owns that folder and does the checking.
    /// </summary>
    public static async Task<CliResult> InvokeAsync(string[] args, CancellationToken cancellation = default, string? tempRoot = null, string? settingsFile = null)
    {
        var root = tempRoot ?? Path.Combine(Path.GetTempPath(), "wfd-cli-tests-tmp", Guid.NewGuid().ToString("N"));
        TempFolders.RootOverride.Value = root;
        // The user's real settings file must never leak into a test: a file of its own (missing unless the test writes one).
        CliSettings.PathOverride.Value = settingsFile ?? Path.Combine(Path.GetTempPath(), "wfd-cli-tests-settings", Guid.NewGuid().ToString("N"), "settings.json");
        var stdout = new StringWriter();
        var stderr = new StringWriter();
        try
        {
            var code = await CliApp.RunAsync(args, stdout, stderr, cancellation);
            if (tempRoot == null)
            {
                var left = Directory.Exists(root) ? Directory.GetFileSystemEntries(root) : [];
                Assert.True(left.Length == 0, "temporary folders left behind: " + string.Join(", ", left.Select(Path.GetFileName)));
            }

            return new CliResult(code, stdout.ToString(), stderr.ToString());
        }
        finally
        {
            TempFolders.RootOverride.Value = null;
            CliSettings.PathOverride.Value = null;
            if (tempRoot == null)
            {
                TempFolders.TryDelete(root);
            }
        }
    }

    public void Dispose()
    {
        try
        {
            Directory.Delete(Root, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Under the temp directory.
        }
    }

    // ── Packages ─────────────────────────────────────────────────────────────

    /// <summary>The empty configuration the tests use unless a test needs more.</summary>
    public const string EmptyConfig = """{ "Providers": {}, "Profiles": {} }""";

    /// <summary>The contents of a workflow package.</summary>
    public static PackageContents Package(
        string name, string yaml, string? config = null, IReadOnlyDictionary<string, string>? schemas = null,
        IReadOnlyDictionary<string, string>? prompts = null, string? id = null)
    {
        var manifest = PackageManifest.Create(name);
        if (id != null)
        {
            manifest.Id = id;
        }

        var contents = new PackageContents(manifest);
        contents.SetText(PackageFormat.WorkflowEntry, yaml);
        contents.SetText(PackageFormat.ConfigEntry, config ?? EmptyConfig);
        foreach (var (schema, json) in schemas ?? new Dictionary<string, string>())
        {
            contents.SetText($"schemas/{schema}.json", json);
        }

        foreach (var (prompt, text) in prompts ?? new Dictionary<string, string>())
        {
            contents.SetText($"prompts/{prompt}.md", text);
        }

        return contents;
    }

    /// <summary>Writes a package as a zip at <paramref name="relativePath"/> and returns its full path.</summary>
    public string Zip(
        string relativePath, string yaml, string? config = null, IReadOnlyDictionary<string, string>? schemas = null,
        IReadOnlyDictionary<string, string>? prompts = null, string? id = null)
    {
        var path = PathOf(relativePath);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var name = Path.GetFileNameWithoutExtension(path);
        File.WriteAllBytes(path, PackageArchive.Write(Package(name, yaml, config, schemas, prompts, id)));
        return path;
    }

    /// <summary>The <c>config.json</c> of a test that needs a provider with an API key.</summary>
    public static string ProviderConfig(string apiKey, string baseUrl) => $$"""
        { "Providers": { "p": { "ServiceType": "openai", "BaseUrl": "{{baseUrl}}", "ApiKey": "{{apiKey}}" } },
          "Profiles": { "default": { "Provider": "p", "Model": "m" } }, "DefaultProfile": "default" }
        """;

    /// <summary>Entries of <c>&lt;data&gt;/work/run-*</c>: the extractions of runs that are still there.</summary>
    public string[] RunExtractions()
        => Directory.Exists(PathOf("data/work")) ? Directory.GetDirectories(PathOf("data/work"), "run-*") : [];

    /// <summary>A JSON object's text field (test convenience).</summary>
    public static string Str(JsonNode? node, string key) => node![key]!.GetValue<string>();
}

/// <summary>Workflows the tests use. None needs an LLM.</summary>
internal static class Yaml
{
    public const string Double = """
        name: double
        steps:
          - id: twice
            type: ScriptStep
            script: |
              log("doubling " + input.n);
              return { n: input.n * 2 };
          - id: label
            type: ScriptStep
            script: |
              return { label: "n=" + input.n };
        """;

    public const string UnknownType = """
        name: broken
        steps:
          - id: ok
            type: ScriptStep
            script: return 1;
          - id: bad
            type: NoSuchStep
        """;

    public const string Throws = """
        name: boom
        steps:
          - id: bad
            type: ScriptStep
            script: throw new Error("kaboom");
        """;

    public const string Endless = """
        name: endless
        steps:
          - id: spin
            type: ScriptStep
            timeoutMs: 60000
            script: while (true) {}
        """;

    public const string MissingSchema = """
        name: schema
        steps:
          - id: ask
            type: LlmStep
            userPrompt: hello
            inputSchema: nope
        """;

    public const string Ask = """
        name: ask
        steps:
          - id: prepare
            type: ScriptStep
            script: |
              return { order: input.order };
          - id: ask
            type: SuspendStep
            message: "Approve order {{input.order}}?"
            outputSchema: Approval
          - id: finish
            type: ScriptStep
            script: |
              return { approved: input.approved };
        """;

    public const string ApprovalSchema =
        """{ "type": "object", "properties": { "approved": { "type": "boolean" } }, "required": ["approved"] }""";

    public static readonly IReadOnlyDictionary<string, string> Schemas = new Dictionary<string, string> { ["Approval"] = ApprovalSchema };
}
