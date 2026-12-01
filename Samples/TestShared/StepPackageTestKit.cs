namespace WorkflowDesigner.Testing;

/// <summary>
/// Step packages for tests (architecture §22): step classes compiled with Roslyn against the host's AITaskAgent assemblies
/// (<see cref="PluginTestFixture.CompileTo"/>) and packed into a <see cref="NugetTestFeed"/>. Each package gets a uniquely named assembly,
/// so tests that load packages into the same process do not collide.
/// </summary>
internal static class StepPackageTestKit
{
    private const string Usings = """
        using System.Collections.Generic;
        using System.Threading;
        using System.Threading.Tasks;
        using AITaskAgent.Core.Abstractions;
        using AITaskAgent.Core.Attributes;
        using AITaskAgent.Core.Models;
        using AITaskAgent.Core.StepResults;
        using AITaskAgent.Core.Steps;
        using Newtonsoft.Json.Linq;
        """;

    /// <summary>A step that returns its <c>text</c> property (or its class name when empty); <c>[StepTag(tag)]</c> when <paramref name="tag"/> is given.</summary>
    public static string EchoStep(string className, string? tag = null) => $$"""
        {{(tag != null ? $"[StepTag(\"{tag}\")]" : "")}}
        public sealed class {{className}} : StepBase
        {
            public {{className}}() : base("{{className}}", typeof(IStepResult), typeof(JsonStepResult)) { }
            public string? Text { get; set; }
            protected override Task<IStepResult> ExecuteAsync(IStepResult input, PipelineContext context, int attempt, IStepResult? last, CancellationToken ct)
                => Task.FromResult<IStepResult>(new JsonStepResult(this, new JValue(string.IsNullOrEmpty(Text) ? "{{className}}" : Text)));
        }
        """;

    /// <summary>A step with a container property <c>inner</c> (a list of steps) that only passes its input on.</summary>
    public static string BoxStep(string className, string tag) => $$"""
        [StepTag("{{tag}}")]
        public sealed class {{className}} : StepBase
        {
            public {{className}}() : base("{{className}}", typeof(IStepResult), typeof(JsonStepResult)) { }
            public List<IStep> Inner { get; set; } = new();
            protected override Task<IStepResult> ExecuteAsync(IStepResult input, PipelineContext context, int attempt, IStepResult? last, CancellationToken ct)
                => Task.FromResult<IStepResult>(new JsonStepResult(this, new JValue("box")));
        }
        """;

    /// <summary>Compiles <paramref name="body"/> into a new assembly under <paramref name="buildRoot"/> and packs it as <c>id.version</c>; returns the assembly name.</summary>
    public static string PackSteps(NugetTestFeed feed, string buildRoot, string id, string version, string body)
    {
        string assembly = "Steps" + Guid.NewGuid().ToString("N");
        string dll = Path.Combine(buildRoot, assembly + ".dll");
        PluginTestFixture.CompileTo(dll, assembly, Usings + "\nnamespace " + assembly + ";\n" + body);
        feed.Pack(id, version, new() { [$"lib/net10.0/{assembly}.dll"] = File.ReadAllBytes(dll) });
        return assembly;
    }

    /// <summary>True when an assembly called <paramref name="assembly"/> is loaded in the process (in any load context).</summary>
    public static bool IsLoaded(string assembly)
        => AppDomain.CurrentDomain.GetAssemblies().Any(a => a.GetName().Name == assembly);
}
