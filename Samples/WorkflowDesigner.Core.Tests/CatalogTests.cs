using AITaskAgent.Core.Steps;
using AITaskAgent.Script.Steps;
using AITaskAgent.YAML.Execution;
using System.Collections;
using System.Reflection;
using System.Text.Json.Nodes;
using WorkflowDesigner.Core.Catalog;
using WorkflowDesigner.Core.Documents;

namespace WorkflowDesigner.Core.Tests;

public sealed class CatalogTests
{
    private static readonly StepCatalog Catalog = StepCatalog.Create(new WorkflowDesignerOptions { Workspace = Path.GetTempPath() });

    private static StepTypeDto Step(string tag) => Assert.Single(Catalog.Catalog.Steps, s => s.Tag == tag);

    [Theory]
    [InlineData("GroupStep", "flow")]
    [InlineData("LoopStep", "flow")]
    [InlineData("ParallelStep", "flow")]
    [InlineData("BreakStep", "flow")]
    [InlineData("SwitchStep", "flow")]
    [InlineData("LlmStep", "llm")]
    [InlineData("ScriptStep", "script")]
    public void Lists_the_registered_steps_with_their_category(string tag, string category)
        => Assert.Equal(category, Step(tag).Category);

    [Fact]
    public void Containers_are_split_from_the_parameters()
    {
        Assert.Equal([("steps", "list")], Step("GroupStep").Containers.Select(c => (c.Name, c.Kind)));
        Assert.Equal([("steps", "list")], Step("LoopStep").Containers.Select(c => (c.Name, c.Kind)));
        Assert.Equal([("branches", "list")], Step("ParallelStep").Containers.Select(c => (c.Name, c.Kind)));
        Assert.Equal([("cases", "map"), ("default", "list")], Step("SwitchStep").Containers.Select(c => (c.Name, c.Kind)).Order());
        Assert.Empty(Step("ScriptStep").Containers);
        Assert.Equal("parallel", Step("ParallelStep").Containers[0].Execution);
        Assert.Equal("sequential", Step("LoopStep").Containers[0].Execution);
        Assert.Equal("code:javascript", Step("ScriptStep").Parameters["properties"]!["script"]!["x-editor"]!.GetValue<string>());
        Assert.Equal("template", Step("LlmStep").Parameters["properties"]!["userPrompt"]!["x-editor"]!.GetValue<string>());

        JsonObject switchProperties = Assert.IsType<JsonObject>(Step("SwitchStep").Parameters["properties"]);
        Assert.True(switchProperties.ContainsKey("on"));
        Assert.False(switchProperties.ContainsKey("cases"));
        Assert.False(switchProperties.ContainsKey("default"));
        Assert.False(Assert.IsType<JsonObject>(Step("LoopStep").Parameters["properties"]).ContainsKey("steps"));
    }

    [Fact]
    public void Structural_keys_are_not_parameters()
    {
        foreach (StepTypeDto step in Catalog.Catalog.Steps)
        {
            JsonObject properties = step.Parameters["properties"] as JsonObject ?? [];
            foreach (string key in StepCatalog.StructuralKeys)
            {
                Assert.False(properties.ContainsKey(key), $"{step.Tag} lists structural key {key} as a parameter");
            }

            foreach (JsonNode? required in step.Parameters["required"] as JsonArray ?? [])
            {
                Assert.True(properties.ContainsKey(required!.GetValue<string>()), $"{step.Tag} requires a removed key");
            }
        }

        Assert.Equal(["dependsOn", "inputSchema", "outputSchema", "hooks", "validators", "resultValidators"], Step("LlmStep").Structural);
        Assert.Equal(["dependsOn", "hooks", "validators", "resultValidators"], Step("GroupStep").Structural);
        Assert.True(Assert.IsType<JsonObject>(Step("LlmStep").Parameters["properties"]).ContainsKey("profileName"));
        Assert.True(Assert.IsType<JsonObject>(Step("ScriptStep").Parameters["properties"]).ContainsKey("script"));
    }

    [Fact]
    public void Lists_no_plugins_and_no_problems_without_a_plugin_service()
    {
        // The built-in IExtensions (LLM, Script, C#) are the engine's own composition, not plugins: the catalog no longer lists them.
        Assert.Empty(Catalog.Catalog.Plugins);
        Assert.Empty(Catalog.Catalog.PluginProblems ?? []);
        Assert.All(Catalog.Catalog.Steps, s => Assert.Null(s.Plugin));
    }

    [Fact]
    public void Serializes_to_the_contract_shape()
    {
        JsonObject json = Assert.IsType<JsonObject>(JsonNode.Parse(WorkflowJson.Serialize(Catalog.Catalog)));
        JsonObject first = Assert.IsType<JsonObject>(Assert.IsType<JsonArray>(json["steps"])[0]);
        Assert.Equal(["tag", "description", "category", "parameters", "containers", "structural", "hookSlots"], first.Select(p => p.Key));
        JsonObject slot = Assert.IsType<JsonObject>(json["steps"]!.AsArray().First(s => s!["hookSlots"] is JsonArray { Count: > 0 })!["hookSlots"]![0]);
        // 2026-10-23 (architecture §14.7): additive fields after header; jsUnsupported is left out for a slot that takes JavaScript.
        Assert.Equal(["name", "signature", "description", "returnType", "parameters", "unitCompatible", "header", "signatures", "languages", "jsHeader", "jsMembers", "help"], slot.Select(p => p.Key));
        Assert.NotNull(json["plugins"]);
        Assert.Null(json["extensions"]);
    }

    /// <summary>The factory's container detection is private: this keeps <see cref="ContainerDetection"/> in step with it.</summary>
    [Theory]
    [InlineData(typeof(GroupStep))]
    [InlineData(typeof(LoopStep))]
    [InlineData(typeof(ParallelStep))]
    [InlineData(typeof(DeclarativeSwitchStep))]
    [InlineData(typeof(BreakStep))]
    [InlineData(typeof(ScriptStep))]
    public void Container_detection_matches_the_yaml_factory(Type stepType)
    {
        MethodInfo method = typeof(YamlPipelineFactory).GetMethod("GetContainerProperties", BindingFlags.NonPublic | BindingFlags.Static)
            ?? throw new InvalidOperationException("YamlPipelineFactory.GetContainerProperties no longer exists; update ContainerDetection and this test.");
        IDictionary factory = (IDictionary)method.Invoke(null, [stepType])!;

        Dictionary<string, string> expected = [];
        foreach (DictionaryEntry entry in factory)
        {
            object tuple = entry.Value!;
            object kind = tuple.GetType().GetField("Item2")!.GetValue(tuple)!;
            expected[(string)entry.Key] = kind.ToString() == "StepList" ? "List" : "Map";
        }

        Dictionary<string, string> actual = ContainerDetection.Find(stepType).ToDictionary(kv => kv.Key, kv => kv.Value.Kind.ToString());
        Assert.Equal(expected.OrderBy(kv => kv.Key), actual.OrderBy(kv => kv.Key));
    }
}
