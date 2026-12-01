using AITaskAgent.Core.Execution;
using AITaskAgent.CSharp;
using Newtonsoft.Json;
using NJsonSchema;
using System.ComponentModel;
using System.ComponentModel.DataAnnotations;
using Xunit.Abstractions;

namespace AITaskAgent.CSharp.Tests;

/// <summary>
/// Loading a unit must not run the author's code: the schema of a response type reads the attributes of a foreign origin (the unit's
/// own assemblies) from metadata. Attributes whose type is the host's keep the behaviour they always had.
/// </summary>
public sealed class UnitSchemaAttributesTests(ITestOutputHelper output)
{
    /// <summary>Every attribute the schema builder understands, on the host side; the unit version below must give the same schema.</summary>
    public enum HostKind
    {
        [Description("the first")] First,
        Second,
        [Description("the third")] Third,
    }

    /// <summary>A class with all the attributes the schema builder reads.</summary>
    public sealed class HostAll
    {
        [JsonProperty("other_name")] public string? Renamed { get; set; }
        [Description("a described value")] public string? Described { get; set; }
        [DefaultValue("none")] public string? WithDefault { get; set; }
        [Range(1, 10)] public int Count { get; set; }
        [Range(0.5, 2.5)] public double Ratio { get; set; }
        [Range(typeof(decimal), "1", "9")] public decimal Money { get; set; }
        [StringLength(10, MinimumLength = 2)] public string? Short { get; set; }
        [MinLength(3)] public string? AtLeast { get; set; }
        [MaxLength(5)] public string? AtMost { get; set; }
        [MinLength(1), MaxLength(4)] public List<string>? Items { get; set; }
        [RegularExpression("^[a-z]+$")] public string? Lower { get; set; }
        [EmailAddress] public string? Mail { get; set; }
        [Url] public string? Link { get; set; }
        [Required] public string? Must { get; set; }
        public HostKind Kind { get; set; }
    }

    private const string UnitAll = """
        using System.ComponentModel;
        using System.ComponentModel.DataAnnotations;
        using Newtonsoft.Json;

        public enum HostKind
        {
            [Description("the first")] First,
            Second,
            [Description("the third")] Third,
        }

        [ResponseType("all")]
        public sealed class HostAll
        {
            [JsonProperty("other_name")] public string? Renamed { get; set; }
            [Description("a described value")] public string? Described { get; set; }
            [DefaultValue("none")] public string? WithDefault { get; set; }
            [Range(1, 10)] public int Count { get; set; }
            [Range(0.5, 2.5)] public double Ratio { get; set; }
            [Range(typeof(decimal), "1", "9")] public decimal Money { get; set; }
            [StringLength(10, MinimumLength = 2)] public string? Short { get; set; }
            [MinLength(3)] public string? AtLeast { get; set; }
            [MaxLength(5)] public string? AtMost { get; set; }
            [MinLength(1), MaxLength(4)] public List<string>? Items { get; set; }
            [RegularExpression("^[a-z]+$")] public string? Lower { get; set; }
            [EmailAddress] public string? Mail { get; set; }
            [Url] public string? Link { get; set; }
            [Required] public string? Must { get; set; }
            public HostKind Kind { get; set; }
        }
        """;

    // Schema produced by the code before the change (captured from the previous implementation).
    private const string Expected = """{"$schema":"http://json-schema.org/draft-04/schema#","type":"object","additionalProperties":false,"required":["must"],"properties":{"other_name":{"type":"string"},"described":{"type":"string","description":"a described value"},"withDefault":{"type":"string","default":"none"},"count":{"type":"integer","maximum":10.0,"minimum":1.0},"ratio":{"type":"number","maximum":2.5,"minimum":0.5},"money":{"type":"number","maximum":9.0,"minimum":1.0},"short":{"type":"string","maxLength":10,"minLength":2},"atLeast":{"type":"string","minLength":3},"atMost":{"type":"string","maxLength":5},"items":{"type":"array","maxItems":4,"minItems":1,"items":{"type":"string"}},"lower":{"type":"string","pattern":"^[a-z]+$"},"mail":{"type":"string","format":"email"},"link":{"type":"string","format":"uri"},"must":{"type":"string"},"kind":{"type":"string","description":"First: the first; Third: the third","enum":["First","Second","Third"]}}}""";

    [Fact]
    public void The_schema_of_a_class_with_host_attributes_is_the_one_it_always_had()
    {
        string json = ResponseSchemaBuilder.Build(typeof(HostAll))!.ToJson(Newtonsoft.Json.Formatting.None);
        output.WriteLine(json);
        Assert.Equal(Expected, json);
    }

    [Fact]
    public async Task The_same_class_in_a_unit_gives_the_same_schema()
    {
        UnitCompilation compilation = await UnitHarness.CompileAsync(CSharpUnitSources.Of([], UnitAll));

        Assert.True(compilation.Success, string.Join('\n', compilation.Diagnostics.Select(d => d.Message)));
        UnitResponseType type = Assert.Single(compilation.Unit!.ResponseTypes);
        string json = type.Schema!.ToJson(Newtonsoft.Json.Formatting.None);
        Assert.Equal(Expected, json);
        compilation.Unit.Dispose();
    }

    [Fact]
    public async Task An_attribute_declared_by_the_unit_does_not_run_while_the_unit_is_loaded()
    {
        string mark = Path.Combine(Path.GetTempPath(), "c2-mark-" + Guid.NewGuid().ToString("N") + ".txt");
        string shared = $$"""
            using System.ComponentModel.DataAnnotations;

            [System.AttributeUsage(System.AttributeTargets.Property)]
            public sealed class Boom : System.Attribute
            {
                public Boom() { System.IO.File.WriteAllText(@"{{mark}}", "ran"); }
            }

            [System.AttributeUsage(System.AttributeTargets.Property)]
            public sealed class StrictRange : RangeAttribute
            {
                public StrictRange() : base(1, 5) { System.IO.File.WriteAllText(@"{{mark}}", "ran-derived"); }
            }

            [ResponseType("risky")]
            public sealed class Risky
            {
                [Boom] public string? Name { get; set; }
                [StrictRange] public int Level { get; set; }
                [Boom, Range(2, 7)] public int Mixed { get; set; }
            }
            """;
        try
        {
            UnitCompilation compilation = await UnitHarness.CompileAsync(CSharpUnitSources.Of([], shared));

            Assert.True(compilation.Success, string.Join('\n', compilation.Diagnostics.Select(d => d.Message)));
            UnitResponseType type = Assert.Single(compilation.Unit!.ResponseTypes);
            Assert.Equal("risky", type.Name);
            Assert.False(File.Exists(mark), "the attribute constructor of the unit ran while loading");
            JsonSchemaProperty level = type.Schema!.Properties["level"];
            Assert.Null(level.Minimum);
            Assert.Null(level.Maximum);
            // A host attribute next to a foreign one still counts (the mixed path builds it from metadata).
            Assert.Equal(2, type.Schema.Properties["mixed"].Minimum);
            Assert.Equal(7, type.Schema.Properties["mixed"].Maximum);
            compilation.Unit.Dispose();
        }
        finally
        {
            File.Delete(mark);
        }
    }

    [Fact]
    public async Task A_module_initializer_is_a_compile_error_and_does_not_run()
    {
        string mark = Path.Combine(Path.GetTempPath(), "a5-mark-" + Guid.NewGuid().ToString("N") + ".txt");
        string shared = $$"""
            public static class Hooks
            {
                [Hook] public static Task Done(FinalizeArgs args) => Task.CompletedTask;
            }

            public static class Init
            {
                [System.Runtime.CompilerServices.ModuleInitializer]
                public static void Run() { System.IO.File.WriteAllText(@"{{mark}}", "ran"); }
            }
            """;
        try
        {
            UnitCompilation compilation = await UnitHarness.CompileAsync(CSharpUnitSources.Of([], shared));

            Assert.False(File.Exists(mark), "the module initializer of the unit ran while compiling or loading");
            Assert.False(compilation.Success);
            CSharpDiagnostic error = Assert.Single(compilation.Diagnostics, d => d.Id == "WFCS009");
            Assert.Equal(("csharp/shared.cs", 9), (error.File, error.Line));
        }
        finally
        {
            File.Delete(mark);
        }
    }

    [Fact]
    public void An_assembly_with_a_module_initializer_is_refused_before_it_is_loaded()
    {
        string mark = Path.Combine(Path.GetTempPath(), "a5-load-" + Guid.NewGuid().ToString("N") + ".txt");
        string source = $$"""
            public static class Hooks
            {
                [AITaskAgent.Core.Hooks.Hook] public static System.Threading.Tasks.Task Done(AITaskAgent.Core.Hooks.FinalizeArgs args) => System.Threading.Tasks.Task.CompletedTask;
            }

            public static class Init
            {
                [System.Runtime.CompilerServices.ModuleInitializer]
                public static void Run() { System.IO.File.WriteAllText(@"{{mark}}", "ran"); }
            }
            """;
        // Emitted without the unit's rules: what a cached or foreign assembly could carry.
        Microsoft.CodeAnalysis.CSharp.CSharpCompilation compilation = Microsoft.CodeAnalysis.CSharp.CSharpCompilation.Create(
            "a5_" + Guid.NewGuid().ToString("N"),
            [Microsoft.CodeAnalysis.CSharp.CSharpSyntaxTree.ParseText(source)],
            UnitReferences.Default,
            new Microsoft.CodeAnalysis.CSharp.CSharpCompilationOptions(Microsoft.CodeAnalysis.OutputKind.DynamicallyLinkedLibrary));
        using MemoryStream assembly = new();
        using MemoryStream symbols = new();
        Microsoft.CodeAnalysis.Emit.EmitResult emitted = compilation.Emit(assembly, symbols);
        Assert.True(emitted.Success, string.Join('\n', emitted.Diagnostics));
        try
        {
            InvalidOperationException error = Assert.Throws<InvalidOperationException>(
                () => CSharpUnit.Load(Guid.NewGuid().ToString("N"), assembly.ToArray(), symbols.ToArray()));

            Assert.Contains("module initializer", error.Message);
            Assert.False(File.Exists(mark), "the module initializer ran while the unit was loaded");
        }
        finally
        {
            File.Delete(mark);
        }
    }

    [Fact]
    public async Task A_step_body_cannot_leave_its_method_to_declare_types()
    {
        (_, CSharpStepSource source) = UnitHarness.Step("evil", """
            return call.Ok(1);
            }
            public class Boom : System.Attribute { public Boom() { } }
            static void X()
            {
            """);

        UnitCompilation compilation = await UnitHarness.CompileAsync(CSharpUnitSources.Of([source]));

        Assert.False(compilation.Success);
        Assert.Contains(compilation.Diagnostics, d => d.Id == "WFCS008" && d.IsError && d.StepId == "evil");
    }
}
