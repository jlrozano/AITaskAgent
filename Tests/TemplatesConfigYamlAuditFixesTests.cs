using AITaskAgent.Configuration;
using AITaskAgent.Core.Abstractions;
using AITaskAgent.Core.Execution;
using AITaskAgent.Core.Models;
using AITaskAgent.Core.StepResults;
using AITaskAgent.Core.Steps;
using AITaskAgent.Support.Template;
using AITaskAgent.YAML.Schemas;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Newtonsoft.Json.Linq;
using NJsonSchema;

namespace AITaskAgent.Tests;

/// <summary>
/// Medio/Bajo rows of the 2026-11-15 audit for Core (templates, configuration, schemas) and Yaml.
/// </summary>
public sealed class TemplatesConfigYamlAuditFixesTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("AuditM1").FullName;

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    private sealed class RecordingLogger : ILogger
    {
        public List<(LogLevel Level, string Message)> Entries { get; } = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            => Entries.Add((logLevel, formatter(state, exception)));
    }

    // ── TinyTemplateRendered: filters ───────────────────────────────────

    [Fact]
    public void The_yaml_filter_writes_scalar_values()
    {
        var result = TinyTemplateRendered.Render("{{ data | yaml }}", new { Data = new { A = 1, B = "x" } });

        Assert.Contains("a: 1", result);
        Assert.Contains("b: x", result);
        Assert.DoesNotContain("[]", result);
    }

    [Fact]
    public void The_default_filter_applies_to_a_missing_value()
    {
        var logger = new RecordingLogger();

        var result = TinyTemplateRendered.Render("[{{ missing | default \"n/a\" }}]", new { Other = 1 }, logger: logger);

        Assert.Equal("[n/a]", result);
        Assert.Empty(logger.Entries);
    }

    [Fact]
    public void Every_filter_of_a_chain_is_applied_in_order()
    {
        var result = TinyTemplateRendered.Render("{{ name | strip | upcase }}", new { Name = "  ana  " });

        Assert.Equal("ANA", result);
    }

    [Fact]
    public void An_unknown_filter_leaves_the_value_and_warns()
    {
        var logger = new RecordingLogger();

        var result = TinyTemplateRendered.Render("{{ name | shout }}", new { Name = "ana" }, logger: logger);

        Assert.Equal("ana", result);
        Assert.Contains(logger.Entries, e => e.Level == LogLevel.Warning && e.Message.Contains("shout"));
    }

    // ── TinyTemplateRendered: include errors ────────────────────────────

    [Fact]
    public void An_include_that_fails_is_logged_and_does_not_put_the_absolute_path_in_the_text()
    {
        var logger = new RecordingLogger();
        string outside = Path.Combine(Path.GetTempPath(), "audit-m1-outside.md");
        File.WriteAllText(outside, "secret");
        try
        {
            var result = TinyTemplateRendered.Render("A {{ include '../audit-m1-outside.md' }}", new { X = 1 }, baseDirectory: _dir, logger: logger);

            Assert.Equal("A [Error reading ../audit-m1-outside.md]", result);
            Assert.DoesNotContain(Path.GetTempPath().TrimEnd(Path.DirectorySeparatorChar), result);
            Assert.Contains(logger.Entries, e => e.Level == LogLevel.Warning && e.Message.Contains("audit-m1-outside.md"));
        }
        finally
        {
            File.Delete(outside);
        }
    }

    // ── TemplateExpression.Resolve: case-insensitive like Render ─────────

    [Fact]
    public void Resolve_finds_a_property_written_in_PascalCase()
    {
        var input = new StepResult<object>(new EmptyStep(), new { Order = new { Id = 7 } });
        var context = new PipelineContext(null, new ServiceCollection().BuildServiceProvider());

        JToken? value = TemplateExpression.Resolve("input.Order", input, context);

        Assert.NotNull(value);
        Assert.Equal(7, value!["id"]!.Value<int>());
    }

    // ── FileTemplateProvider with an explicit TinyTemplateRendered ───────

    [Fact]
    public void An_explicit_TinyTemplateRendered_resolves_includes_against_the_template_folder()
    {
        File.WriteAllText(Path.Combine(_dir, "part.md"), "PART");
        File.WriteAllText(Path.Combine(_dir, "main.md"), "main @[part.md]");
        var provider = new FileTemplateProvider(_dir, templateEngine: new TinyTemplateRendered(), enableCache: false);

        Assert.Equal("main PART", provider.Render("main", new { X = 1 }));
    }

    // ── ConfigurationPatchExtensions: lossless numbers ──────────────────

    public sealed class TextOptions
    {
        public string Code { get; set; } = "";
        public string List { get; set; } = "";
        public int Port { get; set; }
        public double Ratio { get; set; }
    }

    [Fact]
    public void Text_that_only_looks_like_a_number_reaches_a_string_property_unchanged()
    {
        IConfiguration config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["S:Code"] = "007",
            ["S:List"] = "1,2,3",
            ["S:Port"] = "8080",
            ["S:Ratio"] = "0.5"
        }).Build();

        TextOptions options = config.GetEx<TextOptions>("S")!;

        Assert.Equal("007", options.Code);
        Assert.Equal("1,2,3", options.List);
        Assert.Equal(8080, options.Port);
        Assert.Equal(0.5, options.Ratio);
    }

    // ── Response schema (StepResultFactory) ─────────────────────────────

    public sealed class Shapes
    {
        public IReadOnlyList<string> Names { get; init; } = [];
        public IList<int> Ints { get; init; } = [];
        public HashSet<string> Set { get; init; } = [];
        public Guid Id { get; init; }
        public short Small { get; init; }
        public Dictionary<int, string> ByNumber { get; init; } = [];
    }

    [Fact]
    public void The_response_schema_types_lists_sets_guids_and_small_integers()
    {
        JsonSchema schema = ResponseSchemaBuilder.Build<Shapes>()!;

        Assert.Equal(JsonObjectType.Array, schema.Properties["names"].Type);
        Assert.Equal(JsonObjectType.String, schema.Properties["names"].Item!.Type);
        Assert.Equal(JsonObjectType.Array, schema.Properties["ints"].Type);
        Assert.Equal(JsonObjectType.Integer, schema.Properties["ints"].Item!.Type);
        Assert.Equal(JsonObjectType.Array, schema.Properties["set"].Type);
        Assert.Equal(JsonObjectType.String, schema.Properties["id"].Type);
        Assert.Equal("uuid", schema.Properties["id"].Format);
        Assert.Equal(JsonObjectType.Integer, schema.Properties["small"].Type);
        Assert.NotEqual(JsonObjectType.Array, schema.Properties["byNumber"].Type);
    }

    // ── TypeSchemaBuilder: T[] ──────────────────────────────────────────

    public sealed class ArrayConfig
    {
        public string[] Args { get; set; } = [];
        public int[] Codes { get; set; } = [];
        public byte[]? Blob { get; set; }
    }

    [Fact]
    public void Arrays_are_typed_in_the_flat_schema()
    {
        JsonSchema schema = TypeSchemaBuilder.Build(typeof(ArrayConfig));

        Assert.Equal(JsonObjectType.Array, schema.Properties["args"].Type);
        Assert.Equal(JsonObjectType.String, schema.Properties["args"].Item!.Type);
        Assert.Equal(JsonObjectType.Integer, schema.Properties["codes"].Item!.Type);
        Assert.Empty(schema.Properties["args"].Items);
        Assert.Equal(JsonObjectType.None, schema.Properties["blob"].Type);
    }

    // ── YAML: original text inside lists of strings ─────────────────────

    [Fact]
    public void A_number_in_a_list_of_strings_keeps_its_YAML_text()
    {
        YamlTestKit kit = new();
        var pipeline = kit.Factory.CreateFromYaml("""
            name: exec
            steps:
              - id: run
                type: ExecStep
                executable: tool
                args: [01234, 1.50, true, plain]
                env:
                  CODE: 007
            """);

        var step = Assert.IsType<ExecStep>(Assert.Single(pipeline.Steps));
        Assert.Equal(["01234", "1.50", "true", "plain"], step.Args!);
        Assert.Equal("007", step.Env!["CODE"]);
    }

    // ── SchemaRegistry: all-or-nothing folder load ──────────────────────

    [Fact]
    public async Task A_folder_with_a_bad_schema_registers_nothing_and_can_be_loaded_again_once_fixed()
    {
        File.WriteAllText(Path.Combine(_dir, "a.json"), """{ "type": "object" }""");
        File.WriteAllText(Path.Combine(_dir, "b.json"), "{ not json");
        var registry = new SchemaRegistry();

        await Assert.ThrowsAsync<InvalidOperationException>(() => registry.LoadFromFolderAsync(_dir));
        Assert.Empty(registry.Names);

        File.WriteAllText(Path.Combine(_dir, "b.json"), """{ "type": "string" }""");
        Assert.Equal(2, await registry.LoadFromFolderAsync(_dir));
    }
}
