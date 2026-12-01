using AITaskAgent.NugetLoader;
using AITaskAgent.YAML.Schemas;
using Microsoft.Extensions.DependencyInjection;
using System.Text.Json.Nodes;
using WorkflowDesigner.Core.Catalog;
using WorkflowDesigner.Core.Engine;
using WorkflowDesigner.Core.Execution;
using WorkflowDesigner.Core.Plugins;
using WorkflowDesigner.Core.Validation;
using WorkflowDesigner.Testing;

namespace WorkflowDesigner.Core.Tests;

/// <summary>
/// A plugin driven by its <c>IExtension</c> as the designer wires it (architecture §25.3a, §25.9): the engine uses what <c>Register</c> really
/// registered (tool source with arguments, template source, hooks, response types, services), the extension's configuration (schema, defaults,
/// root sections, secrets), and the plugin's DTO shows the declaration (<c>Info()</c>) and any <c>info-mismatch</c>.
/// </summary>
[Collection(PluginCollection.Name)]
public sealed class PluginExtensionEngineTests : IDisposable
{
    private readonly string _root = PluginTestFixture.NewRoot();

    public void Dispose()
    {
        try
        {
            Directory.Delete(_root, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Temp folder: the OS cleans it eventually.
        }
    }

    private const string Body = """
        var cfg = context.ServiceProvider?.GetService(typeof(Microsoft.Extensions.Configuration.IConfiguration)) as Microsoft.Extensions.Configuration.IConfiguration;
        string text = (cfg?["AITaskAgent:Plugins:Ext:Suffix"] ?? "none") + "|" + (cfg?["ExtRoot:Value"] ?? "none");
        return Task.FromResult<IStepResult>(new JsonStepResult(this, new JValue(text)));
        """;

    private static string Extra(string declared) => $$"""
        public sealed class ExtOptions
        {
            public string? Suffix { get; set; }
            [System.ComponentModel.PasswordPropertyText(true)]
            public string? ApiKey { get; set; }
        }

        public static class ExtHooks
        {
            [Hook(Name = "Ext.Shout", Description = "Upper-cases.")]
            public static string Shout(string text) => text.ToUpperInvariant();
        }

        [ResponseType("ExtAnswer")]
        public sealed class ExtAnswer { public string? Text { get; set; } }

        public sealed class ExtTemplates : AITaskAgent.Support.Template.ITemplateSource
        {
            public AITaskAgent.Support.Template.ITemplateProvider? Create(PluginContext context) => new Provider();

            private sealed class Provider : AITaskAgent.Support.Template.ITemplateProvider
            {
                public string? GetTemplate(string name) => name == "ext_prompt" ? "from the extension" : null;
                public string? Render(string name, object model) => GetTemplate(name);
            }
        }

        {{PluginTestFixture.ToolSource("ExtTool", "ext_tool")}}

        // A tool source with a constructor argument: it cannot be found by scan, only an extension can hand it over.
        public sealed class ExtTools(string label) : AITaskAgent.LLM.Tools.Abstractions.IToolSource
        {
            public IEnumerable<AITaskAgent.LLM.Tools.Abstractions.ITool> Create(PluginContext context) => label == "args" ? [new ExtTool()] : [];
        }

        public sealed class ExtExtension : IExtension
        {
            public string Name => "Ext";
            public Type? ConfigurationType => typeof(ExtOptions);
            public IReadOnlyList<string> RootSections => ["ExtRoot"];
            public IReadOnlyDictionary<string, string?> ConfigurationDefaults(PluginContext context)
                => new Dictionary<string, string?> { ["Suffix"] = "-def", ["ExtRoot:Value"] = "root-def" };

            public void Register(IExtensionBuilder builder)
            {
                builder.AddStepsFromAssembly(typeof(ExtExtension).Assembly);
                builder.AddToolSourceInstance(new ExtTools("args"));
                builder.AddTemplateSourceInstance(new ExtTemplates());
                builder.AddHooksFromAssembly(typeof(ExtExtension).Assembly);
                builder.AddResponseTypesFromAssembly(typeof(ExtExtension).Assembly);
            }

            public ExtensionInfo Info() => new() { Entries = [ {{declared}} ] };
        }
        """;

    private const string FullDeclaration = """
        new ExtensionEntry(ExtensionKinds.Step, "ExtEcho", typeof(ExtExtension).Namespace + ".VariantStep"),
        new ExtensionEntry(ExtensionKinds.ToolSource, "", typeof(ExtTools).FullName),
        new ExtensionEntry(ExtensionKinds.TemplateSource, "", typeof(ExtTemplates).FullName),
        new ExtensionEntry(ExtensionKinds.Hook, "Ext.Shout"),
        new ExtensionEntry(ExtensionKinds.ResponseType, "ExtAnswer"),
        new ExtensionEntry(ExtensionKinds.Configuration, "", typeof(ExtOptions).FullName),
        new ExtensionEntry(ExtensionKinds.RootSection, "ExtRoot")
        """;

    private string ExtPlugin(string root, string declared)
    {
        string name = "Ext" + Guid.NewGuid().ToString("N")[..6];
        return PluginTestFixture.Build(root, "Ext", "Ext" + Guid.NewGuid().ToString("N"),
            PluginTestFixture.PluginSource(name, "ExtEcho", Body, extra: Extra(declared)));
    }

    private static async Task<TestWorkspace> WorkspaceAsync(string roots, ITrustPolicy? trust = null)
    {
        PluginService? service = null;
        TestWorkspace ws = new(configure: options =>
        {
            options.PluginDirectories = [roots];
            options.AutoDiscoverPlugins = false;
            service = PluginService.Create(options, trust ?? AlwaysTrust.Instance);
        });
        await service!.LoadAsync();
        return ws;
    }

    private static async Task<RunInfo> RunAsync(TestWorkspace ws)
    {
        string runId = await ws.Runs.StartAsync(new RunRequest { PackageId = ws.Id });
        return await ws.Runs.WaitAsync(runId).WaitAsync(TimeSpan.FromSeconds(60));
    }

    [Fact]
    public async Task The_engine_wires_what_the_extension_registered_and_its_configuration()
    {
        string roots = Path.Combine(_root, "roots");
        ExtPlugin(roots, FullDeclaration);
        await using TestWorkspace ws = await WorkspaceAsync(roots);
        ws.Store.SaveWorkflow("name: ext\nsteps:\n  - id: e\n    type: ExtEcho\n");

        PluginDto plugin = Assert.Single(ws.Catalog.Catalog.Plugins);
        Assert.Equal(("Ext", PluginStates.Loaded), (plugin.Id, plugin.State));
        Assert.Equal(["ext_tool"], plugin.Tools);
        Assert.Equal([new PluginHookDto("Ext.Shout", "hook", "Upper-cases.")], plugin.Hooks);
        Assert.Equal(["ExtAnswer"], plugin.ResponseTypes);
        Assert.True(plugin.HasTemplates);
        Assert.Equal(["ExtRoot"], plugin.RootSections);
        JsonObject apiKey = plugin.ConfigurationSchema!["properties"]!.AsObject().First(p => p.Key.Equals("apiKey", StringComparison.OrdinalIgnoreCase)).Value!.AsObject();
        Assert.True(apiKey["x-secret"]!.GetValue<bool>());

        PluginExtensionDto extension = plugin.Extension!;
        Assert.EndsWith(".ExtExtension", extension.Type, StringComparison.Ordinal);
        Assert.Equal(7, extension.Declared.Count);
        Assert.Empty(extension.Missing);
        Assert.Empty(extension.Extra);
        Assert.DoesNotContain(plugin.Warnings, w => w.Code == "info-mismatch");

        Assert.Equal("plugin:Ext", Assert.Single(ws.Hooks.List(), h => h.Name == "Ext.Shout").Source);
        ToolListing tools = await new ToolCatalog(options: ws.Options).ListAsync(ws.Environment);
        Assert.Contains(tools.Tools, t => t.Name == "ext_tool" && t.Source == "Plugin:Ext");
        using ServiceProvider engine = EngineServices.Create(ws.Options, environment: null, LlmServiceMode.None).BuildServiceProvider();
        Assert.Null(await WorkflowCompiler.LoadSchemasAsync(engine, ws.Store));
        Assert.True(engine.GetRequiredService<SchemaRegistry>().TryGet("ExtAnswer", out _));
        Assert.Equal("ext_tool", Assert.Single(engine.GetServices<AITaskAgent.LLM.Tools.Abstractions.ToolAlias>(), a => a.Name == "Plugin:Ext:ext_tool").Tool.Name);

        RunInfo defaults = await RunAsync(ws);
        Assert.True(RunStatuses.Completed == defaults.Status, defaults.Error);
        Assert.Equal("-def|root-def", defaults.Result!.GetValue<string>());
        ws.Environment.Save(new JsonObject
        {
            ["Plugins"] = new JsonObject { ["Ext"] = new JsonObject { ["Suffix"] = "!", ["ExtRoot"] = new JsonObject { ["Value"] = "R" } } }
        });
        Assert.Equal("!|R", (await RunAsync(ws)).Result!.GetValue<string>());
        ValidationResult validation = await ws.Validator.ValidateYamlAsync(ws.Main, "name: ext\nsteps:\n  - id: e\n    type: ExtEcho\n");
        Assert.True(validation.Ok, string.Join("; ", validation.Errors.Select(e => e.Message)));
    }

    [Fact]
    public async Task The_plugin_view_shows_an_info_mismatch_with_the_items_and_still_wires_the_real_registration()
    {
        string roots = Path.Combine(_root, "roots");
        ExtPlugin(roots, """
            new ExtensionEntry(ExtensionKinds.Step, "ExtEcho"),
            new ExtensionEntry(ExtensionKinds.Tool, "ghost_tool", "No.Such.Tool")
            """);
        await using TestWorkspace ws = await WorkspaceAsync(roots);

        PluginDto plugin = Assert.Single(ws.Catalog.Catalog.Plugins);

        Assert.Equal(PluginStates.Loaded, plugin.State);
        PluginMessageDto warning = Assert.Single(plugin.Warnings, w => w.Code == "info-mismatch");
        Assert.Contains("ghost_tool", warning.Message, StringComparison.Ordinal);
        Assert.Contains("Ext.Shout", warning.Message, StringComparison.Ordinal);
        Assert.Equal(["ghost_tool"], plugin.Extension!.Missing.Select(e => e.Name));
        Assert.Contains(plugin.Extension.Extra, e => e.Kind == "hook" && e.Name == "Ext.Shout");
        Assert.Equal(["ext_tool"], plugin.Tools);
        Assert.Equal("plugin:Ext", Assert.Single(ws.Hooks.List(), h => h.Name == "Ext.Shout").Source);
    }

    [Fact]
    public async Task A_plugin_that_is_not_approved_shows_its_entry_point_from_metadata_and_nothing_of_it_ran()
    {
        string roots = Path.Combine(_root, "roots");
        ExtPlugin(roots, FullDeclaration);
        string[] contexts = [.. System.Runtime.Loader.AssemblyLoadContext.All.Select(c => c.Name ?? "")];
        await using TestWorkspace ws = await WorkspaceAsync(roots, trust: NeverTrust.Instance);

        PluginDto plugin = Assert.Single((await PluginService.Of(ws.Options)!.ListAsync()).Plugins);

        Assert.Equal(PluginStates.PendingTrust, plugin.State);
        Assert.EndsWith(".ExtExtension", plugin.Extension!.Type, StringComparison.Ordinal);
        Assert.Empty(plugin.Extension.Declared);
        Assert.Empty(plugin.Tools);
        Assert.Equal(contexts, System.Runtime.Loader.AssemblyLoadContext.All.Select(c => c.Name ?? ""));
    }

    [Fact]
    public async Task A_host_referenced_assembly_with_one_extension_is_wired_through_it()
    {
        string roots = Path.Combine(_root, "referenced");
        string path = Path.Combine(roots, "Ext", "ExtRef.dll");
        string name = "Ext" + Guid.NewGuid().ToString("N")[..6];
        PluginTestFixture.CompileTo(path, "ExtRef" + Guid.NewGuid().ToString("N")[..8],
            PluginTestFixture.PluginSource(name, "ExtEcho", Body, extra: Extra(FullDeclaration)));
        System.Reflection.Assembly assembly = System.Reflection.Assembly.LoadFrom(path);
        PluginParts parts = PluginParts.FromAssembly(assembly, "Ext", version: null, folder: null);

        Assert.NotNull(parts.Extension);
        Assert.True(parts.Extension!.Matches);
        Assert.Equal(["ExtEcho"], parts.Steps.Select(s => s.Tag));
        Assert.Equal(["Ext.Shout"], parts.Hooks.Select(h => h.Name));
        Assert.Equal(["ExtAnswer"], parts.ResponseTypes.Select(r => r.Name));
        Assert.Equal(["ext_tool"], PluginWiring.CreateTools(parts, PluginWiring.ContextOf(parts, new Microsoft.Extensions.Configuration.ConfigurationBuilder().Build())).Select(t => t.Name));
        Assert.Equal(["ExtRoot"], PluginWiring.CreateConfiguration(parts)!.RootSections);
    }
}
