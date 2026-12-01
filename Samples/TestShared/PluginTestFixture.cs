using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using System.Text;

namespace WorkflowDesigner.Testing;

/// <summary>
/// Plugin folders for tests (architecture §25): the real <c>ExamplePlugin</c> DLL copied next to a <c>plugin.json</c>, and plugin variants
/// compiled on the spot with Roslyn (steps, tools, tool sources, hooks, configuration, template sources, a private library of two versions…).
/// Linked into the designer test projects and the loader's tests; the designer ones reference <c>Samples/ExamplePlugin</c>, so its DLL is in
/// the test's output folder.
/// </summary>
internal static class PluginTestFixture
{
    private static readonly Lazy<IReadOnlyList<MetadataReference>> HostReferences = new(() =>
    {
        List<MetadataReference> references = [];
        foreach (string path in ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!).Split(Path.PathSeparator))
        {
            string name = Path.GetFileNameWithoutExtension(path);
            if (name.StartsWith("System", StringComparison.Ordinal) || name is "netstandard" or "mscorlib" or "Microsoft.CSharp"
                || name.StartsWith("Microsoft.Extensions.", StringComparison.Ordinal))
            {
                references.Add(MetadataReference.CreateFromFile(path));
            }
        }

        foreach (string name in new[] { "AITaskAgent.Abstractions", "AITaskAgent.Core", "AITaskAgent.Extensions.Llm", "Newtonsoft.Json", "NJsonSchema" })
        {
            string file = Path.Combine(AppContext.BaseDirectory, name + ".dll");
            if (File.Exists(file) && !references.Any(r => string.Equals(Path.GetFileNameWithoutExtension(r.Display), name, StringComparison.OrdinalIgnoreCase)))
            {
                references.Add(MetadataReference.CreateFromFile(file));
            }
        }

        return references;
    });

    /// <summary>A new empty folder under the temp directory (the caller deletes it).</summary>
    public static string NewRoot()
    {
        string root = Path.Combine(Path.GetTempPath(), "wd-plugins-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        return root;
    }

    /// <summary>The <c>plugin.json</c> of the example plugin (id <c>Example</c>, contract 1, own assembly <c>ExamplePlugin.dll</c>).</summary>
    public static string ExampleManifest(string version = "1.0.0", int contract = 1, string name = "Example")
        => $$"""{ "id": "{{name}}", "version": "{{version}}", "contract": {{contract}}, "assemblies": [ "ExamplePlugin.dll" ], "description": "Example." }""";

    /// <summary>
    /// Copies the example plugin (its DLL, which the tests' build puts beside the test assembly) into <c>&lt;root&gt;/&lt;folder&gt;</c> with
    /// <paramref name="manifest"/> as its <c>plugin.json</c> (null = no manifest at all). Returns the folder.
    /// </summary>
    public static string InstallExample(string root, string folder = "Example", string? manifest = "default")
    {
        string target = Path.Combine(root, folder);
        Directory.CreateDirectory(target);
        File.Copy(Path.Combine(AppContext.BaseDirectory, "ExamplePlugin.dll"), Path.Combine(target, "ExamplePlugin.dll"), overwrite: true);
        if (manifest != null)
        {
            File.WriteAllText(Path.Combine(target, "plugin.json"), manifest == "default" ? ExampleManifest() : manifest, new UTF8Encoding(false));
        }

        return target;
    }

    /// <summary>Compiles <paramref name="code"/> against the host's framework assemblies (and <paramref name="extra"/> libraries) into <paramref name="path"/>.</summary>
    public static void CompileTo(string path, string assemblyName, string code, params string[] extra)
    {
        List<MetadataReference> references = [.. HostReferences.Value, .. extra.Select(e => MetadataReference.CreateFromFile(e))];
        CSharpCompilation compilation = CSharpCompilation.Create(
            assemblyName, [CSharpSyntaxTree.ParseText(code)], references,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, nullableContextOptions: NullableContextOptions.Enable));
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        using FileStream stream = File.Create(path);
        Microsoft.CodeAnalysis.Emit.EmitResult result = compilation.Emit(stream);
        if (!result.Success)
        {
            throw new InvalidOperationException("The test plugin does not compile: " + string.Join("\n", result.Diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error)));
        }
    }

    /// <summary>
    /// A compiled plugin folder: <c>&lt;root&gt;/&lt;folder&gt;/&lt;assembly&gt;.dll</c> from <paramref name="code"/>, with a <c>plugin.json</c> for it
    /// (id = <paramref name="folder"/>; null = no manifest). Returns the folder.
    /// </summary>
    public static string Build(string root, string folder, string assemblyName, string code, string? manifest = "default", params string[] extra)
    {
        string target = Path.Combine(root, folder);
        CompileTo(Path.Combine(target, assemblyName + ".dll"), assemblyName, code, extra);
        if (manifest != null)
        {
            string text = manifest == "default"
                ? $$"""{ "id": "{{folder}}", "version": "1.0.0", "contract": 1, "assemblies": [ "{{assemblyName}}.dll" ] }"""
                : manifest;
            File.WriteAllText(Path.Combine(target, "plugin.json"), text, new UTF8Encoding(false));
        }

        return target;
    }

    /// <summary>The usings every plugin source of these tests starts with.</summary>
    public const string Usings = """
        using System;
        using System.Collections.Generic;
        using System.Threading;
        using System.Threading.Tasks;
        using AITaskAgent.Core.Abstractions;
        using AITaskAgent.Core.Attributes;
        using AITaskAgent.Core.Hooks;
        using AITaskAgent.Core.Models;
        using AITaskAgent.Core.StepResults;
        using AITaskAgent.Core.Steps;
        using Newtonsoft.Json.Linq;
        """;

    /// <summary>
    /// Source of a plugin in namespace <c>Variant&lt;name&gt;</c> with one step: <c>[StepTag(tag)]</c> (no attribute when <paramref name="tag"/> is
    /// null: its tag is then its full name <c>Variant&lt;name&gt;.VariantStep</c>) whose body is <paramref name="stepBody"/>, plus
    /// <paramref name="extra"/> code of the same namespace (tools, hooks, a configuration…).
    /// </summary>
    public static string PluginSource(string name, string? tag, string stepBody = "return Task.FromResult<IStepResult>(new JsonStepResult(this, new JValue(\"ok\")));", string usings = "", string extra = "")
        => $$"""
            {{Usings}}
            {{usings}}
            namespace Variant{{name}};

            {{(tag != null ? $"[StepTag(\"{tag}\")]" : string.Empty)}}
            public sealed class VariantStep : StepBase
            {
                public VariantStep() : base("{{tag ?? "VariantStep"}}", typeof(IStepResult), typeof(JsonStepResult)) { MaxRetries = 1; }
                public string? Text { get; set; }
                protected override Task<IStepResult> ExecuteAsync(IStepResult input, PipelineContext context, int attempt, IStepResult? last, CancellationToken ct)
                {
                    {{stepBody}}
                }
            }

            {{extra}}
            """;

    /// <summary>Source of a tool class (public, parameterless constructor) called <paramref name="toolName"/> that answers <paramref name="answer"/>.</summary>
    public static string ToolSource(string className, string toolName, string answer = "tool-ok") => $$"""
        public sealed class {{className}} : AITaskAgent.LLM.Tools.Abstractions.ITool
        {
            public string Name => "{{toolName}}";
            public string Description => "A tool of a test plugin.";
            public AITaskAgent.LLM.Models.ToolDefinition GetDefinition() => new() { Name = Name, Description = Description, ParametersJsonSchema = "{\"type\":\"object\"}" };
            public Task<string> ExecuteAsync(string argumentsJson, PipelineContext context, string stepName, Microsoft.Extensions.Logging.ILogger logger, CancellationToken cancellationToken = default)
                => Task.FromResult("{{answer}}");
        }
        """;
}
