using AITaskAgent.NugetLoader;
using AITaskAgent.Support.Template;
using AITaskAgent.YAML.Schemas;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using System.Reflection;
using System.Text.Json.Nodes;
using WorkflowDesigner.Core.Catalog;
using WorkflowDesigner.Core.Documents;
using WorkflowDesigner.Core.Engine;
using WorkflowDesigner.Core.Execution;
using WorkflowDesigner.Core.Library;
using WorkflowDesigner.Core.Nuget;
using WorkflowDesigner.Core.Packages;
using WorkflowDesigner.Core.Plugins;
using WorkflowDesigner.Core.Validation;
using WorkflowDesigner.Core.Workspace;
using WorkflowDesigner.Testing;

namespace WorkflowDesigner.Core.Tests;

/// <summary>
/// What the engine does with the plugins it loads (architecture §25.9): configuration composed by the engine (defaults, section, root sections,
/// never <c>AITaskAgent:*</c>), hooks, tools (source <c>Plugin:&lt;id&gt;</c>, <c>tool_ambiguous</c>), templates after the package's
/// <c>prompts/</c>, response types, the static <c>AddPlugin</c>, <c>requires.plugins</c> (derived, checked, migrated from
/// <c>requires.extensions</c>), the <c>Plugins</c> section migrated from <c>Extensions</c> and the <c>|plugin:</c> part of the trust hash.
/// </summary>
[Collection(PluginCollection.Name)]
public sealed class PluginEngineTests : IDisposable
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

    /// <summary>A plugin with everything: a step that reads its configuration, a configuration class, a tool, a hook, a response type and templates.</summary>
    private const string CfgExtra = """
        public sealed class CfgOptions
        {
            public string? Suffix { get; set; }
            [System.ComponentModel.PasswordPropertyText(true)]
            public string? ApiKey { get; set; }
            public string? TokenEndpoint { get; set; }
            public int MaxTokens { get; set; }
        }

        public sealed class CfgConfiguration : IPluginConfiguration
        {
            public Type? OptionsType => typeof(CfgOptions);
            public IReadOnlyDictionary<string, string?> Defaults(PluginContext context)
                => new Dictionary<string, string?> { ["Suffix"] = "-def", ["CfgRoot:Value"] = "root-def" };
            public IReadOnlyList<string> RootSections => new[] { "CfgRoot", "AITaskAgent" };
        }

        public static class CfgHooks
        {
            [Hook(Name = "Cfg.Shout", Description = "Upper-cases.")]
            public static string Shout(string text) => text.ToUpperInvariant();
        }

        [ResponseType("CfgAnswer")]
        public sealed class CfgAnswer
        {
            public string? Text { get; set; }
        }

        public sealed class CfgTemplates : AITaskAgent.Support.Template.ITemplateSource
        {
            public AITaskAgent.Support.Template.ITemplateProvider? Create(PluginContext context) => new Provider();

            private sealed class Provider : AITaskAgent.Support.Template.ITemplateProvider
            {
                public string? GetTemplate(string name) => name is "cfg_prompt" or "shared_prompt" ? "from plugin " + name : null;
                public string? Render(string name, object model) => GetTemplate(name);
            }
        }
        """;

    /// <summary>The body of the step of <see cref="CfgExtra"/>: its suffix, the root value and whatever it could see under <c>AITaskAgent:Evil</c>.</summary>
    private const string CfgBody = """
        var cfg = context.ServiceProvider?.GetService(typeof(Microsoft.Extensions.Configuration.IConfiguration)) as Microsoft.Extensions.Configuration.IConfiguration;
        string text = (cfg?["AITaskAgent:Plugins:Cfg:Suffix"] ?? "none") + "|" + (cfg?["CfgRoot:Value"] ?? "none") + "|" + (cfg?["AITaskAgent:Evil"] ?? "safe");
        return Task.FromResult<IStepResult>(new JsonStepResult(this, new JValue(text)));
        """;

    private const string CfgYaml = "name: cfg\nsteps:\n  - id: c\n    type: CfgEcho\n";

    private string CfgPlugin(string root, string? toolExtra = null)
        => PluginTestFixture.Build(root, "Cfg", "Cfg" + Guid.NewGuid().ToString("N"),
            PluginTestFixture.PluginSource("Cfg" + Guid.NewGuid().ToString("N")[..6], "CfgEcho", CfgBody, extra: CfgExtra + (toolExtra ?? PluginTestFixture.ToolSource("CfgTool", "cfg_tool"))));

    /// <summary>A test workspace whose options have a plugin service over <paramref name="roots"/> (approving everything), loaded.</summary>
    private static async Task<TestWorkspace> WorkspaceAsync(string? roots, ITrustPolicy? trust = null, Action<WorkflowDesignerOptions>? configure = null)
    {
        PluginService? service = null;
        TestWorkspace ws = new(configure: options =>
        {
            options.PluginDirectories = roots == null ? [] : [roots];
            options.AutoDiscoverPlugins = false;
            configure?.Invoke(options);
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

    // ── Configuration ────────────────────────────────────────────────────────

    [Fact]
    public async Task The_engine_composes_defaults_the_plugin_section_and_its_root_sections_but_never_AITaskAgent()
    {
        string roots = Path.Combine(_root, "roots");
        CfgPlugin(roots);
        await using TestWorkspace ws = await WorkspaceAsync(roots);
        ws.Store.SaveWorkflow(CfgYaml);

        RunInfo defaults = await RunAsync(ws);
        Assert.True(RunStatuses.Completed == defaults.Status, defaults.Error);
        Assert.Equal("-def|root-def|safe", defaults.Result!.GetValue<string>());

        ws.Environment.Save(new JsonObject
        {
            ["Plugins"] = new JsonObject
            {
                ["Cfg"] = new JsonObject
                {
                    ["Suffix"] = "!",
                    ["CfgRoot"] = new JsonObject { ["Value"] = "R" },
                    ["AITaskAgent"] = new JsonObject { ["Evil"] = "lifted" }
                }
            }
        });
        RunInfo configured = await RunAsync(ws);
        Assert.Equal("!|R|safe", configured.Result!.GetValue<string>());

        ValidationResult validation = await ws.Validator.ValidateYamlAsync(ws.Main, CfgYaml);
        Assert.True(validation.Ok, string.Join("; ", validation.Errors.Select(e => e.Message)));
    }

    [Fact]
    public async Task The_example_plugin_publishes_its_options_as_schema_and_reads_its_suffix_from_Plugins_Example()
    {
        string roots = Path.Combine(_root, "roots");
        PluginTestFixture.InstallExample(roots);
        await using TestWorkspace ws = await WorkspaceAsync(roots);
        const string yaml = "name: upper\nsteps:\n  - id: up\n    type: ExampleUppercase\n    text: hello\n";
        ws.Store.SaveWorkflow(yaml);

        PluginDto example = Assert.Single(ws.Catalog.Catalog.Plugins);
        Assert.Equal("Example", example.Id);
        Assert.Contains(example.ConfigurationSchema!["properties"]!.AsObject(), p => p.Key.Equals("suffix", StringComparison.OrdinalIgnoreCase));
        Assert.Empty(example.RootSections);
        Assert.Equal("HELLO", (await RunAsync(ws)).Result!.GetValue<string>());

        ws.Environment.Save(new JsonObject { ["Plugins"] = new JsonObject { ["Example"] = new JsonObject { ["Suffix"] = "!" } } });
        Assert.Equal("HELLO!", (await RunAsync(ws)).Result!.GetValue<string>());
    }

    [Fact]
    public async Task The_example_plugins_step_with_an_empty_text_transforms_the_previous_result()
    {
        // The designer writes `text: ""` for a cleared field; the option says empty means the previous step's result.
        string roots = Path.Combine(_root, "roots");
        PluginTestFixture.InstallExample(roots);
        await using TestWorkspace ws = await WorkspaceAsync(roots);
        const string yaml = "name: upper\nsteps:\n  - id: first\n    type: ExampleUppercase\n    text: hello\n  - id: second\n    type: ExampleUppercase\n    text: \"\"\n";
        ws.Store.SaveWorkflow(yaml);

        Assert.Equal("HELLO", (await RunAsync(ws)).Result!.GetValue<string>());
    }

    [Fact]
    public void Compose_lifts_only_valid_root_sections_and_keeps_the_hosts_values_over_the_defaults()
    {
        IConfiguration baseConfiguration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["AITaskAgent:Plugins:P:Mine"] = "host",
            ["AITaskAgent:Plugins:P:Lib:Key"] = "lifted",
            ["AITaskAgent:Plugins:P:AITaskAgent:Timeouts:DefaultStepTimeout"] = "00:00:01",
            ["AITaskAgent:Timeouts:DefaultStepTimeout"] = "00:05:00"
        }).Build();
        PluginParts parts = new("P", "1.0.0", "folder", _root, [], [], [], [], [], [], typeof(ComposeConfiguration));

        IConfiguration composed = PluginWiring.Compose(baseConfiguration, [parts]);

        Assert.Equal("host", composed["AITaskAgent:Plugins:P:Mine"]);
        Assert.Equal("default", composed["AITaskAgent:Plugins:P:Other"]);
        Assert.Equal("lifted", composed["Lib:Key"]);
        Assert.Equal("root-default", composed["Lib:Fallback"]);
        Assert.Equal("00:05:00", composed["AITaskAgent:Timeouts:DefaultStepTimeout"]);
        Assert.NotNull(AITaskAgent.Core.Abstractions.PluginConfigurationRules.Problem("AITaskAgent"));
        Assert.NotNull(AITaskAgent.Core.Abstractions.PluginConfigurationRules.Problem("A:B"));
    }

    /// <summary>A configuration that tries to lift the framework's section (ignored) and a path (ignored) besides a valid root section.</summary>
    public sealed class ComposeConfiguration : AITaskAgent.Core.Abstractions.IPluginConfiguration
    {
        public Type? OptionsType => null;

        public IReadOnlyDictionary<string, string?> Defaults(AITaskAgent.Core.Abstractions.PluginContext context)
            => new Dictionary<string, string?> { ["Mine"] = "default", ["Other"] = "default", ["Lib:Fallback"] = "root-default" };

        public IReadOnlyList<string> RootSections => ["Lib", "AITaskAgent", "Lib:Nested"];
    }

    [Fact]
    public async Task An_Extensions_section_is_read_as_Plugins_in_memory_reaches_the_engine_and_is_written_back_as_Plugins()
    {
        string roots = Path.Combine(_root, "roots");
        CfgPlugin(roots);
        await using TestWorkspace ws = await WorkspaceAsync(roots);
        ws.Store.SaveWorkflow(CfgYaml);
        File.WriteAllText(ws.Store.ConfigPath, """{ "Providers": {}, "Profiles": {}, "Extensions": { "Cfg": { "Suffix": "?" } } }""");

        JsonObject read = ws.Environment.Read();
        Assert.Null(read["Extensions"]);
        Assert.Equal("?", read["Plugins"]!["Cfg"]!["Suffix"]!.GetValue<string>());
        Assert.Contains("\"Extensions\"", File.ReadAllText(ws.Store.ConfigPath));

        Assert.Equal("?|root-def|safe", (await RunAsync(ws)).Result!.GetValue<string>());

        ws.Environment.Save(read);
        string saved = File.ReadAllText(ws.Store.ConfigPath);
        Assert.DoesNotContain("\"Extensions\"", saved);
        Assert.Contains("\"Plugins\"", saved);
    }

    [Fact]
    public void The_plugins_sections_are_not_llm_providers_migrated_or_not()
    {
        JsonObject environment = new()
        {
            ["Providers"] = new JsonObject(),
            ["Plugins"] = new JsonObject { ["Example"] = new JsonObject { ["Suffix"] = "!" } },
            ["Extensions"] = new JsonObject { ["Old"] = new JsonObject() }
        };

        JsonObject llm = EngineSettings.LlmSection(environment);

        Assert.DoesNotContain(llm, p => p.Key is "Plugins" or "Extensions");
    }

    [Fact]
    public void PluginConfigMigration_moves_Extensions_into_Plugins_and_an_existing_entry_wins()
    {
        JsonObject config = new()
        {
            ["Extensions"] = new JsonObject { ["A"] = new JsonObject { ["v"] = "old" }, ["B"] = new JsonObject { ["v"] = "b" } },
            ["Plugins"] = new JsonObject { ["A"] = new JsonObject { ["v"] = "new" } }
        };

        Assert.True(PluginConfigMigration.Migrate(config));
        Assert.Null(config["Extensions"]);
        Assert.Equal("new", config["Plugins"]!["A"]!["v"]!.GetValue<string>());
        Assert.Equal("b", config["Plugins"]!["B"]!["v"]!.GetValue<string>());
        Assert.False(PluginConfigMigration.Migrate(config));
    }

    [Fact]
    public async Task The_catalog_publishes_the_plugins_configuration_schema_with_secrets_marked_its_tools_hooks_and_response_types()
    {
        string roots = Path.Combine(_root, "roots");
        CfgPlugin(roots);
        await using TestWorkspace ws = await WorkspaceAsync(roots);

        PluginDto cfg = Assert.Single(ws.Catalog.Catalog.Plugins);
        Assert.Equal(("Cfg", "folder", PluginStates.Loaded), (cfg.Id, cfg.Origin, cfg.State));
        JsonObject properties = cfg.ConfigurationSchema!["properties"]!.AsObject();
        JsonObject apiKey = properties.First(p => p.Key.Equals("apiKey", StringComparison.OrdinalIgnoreCase)).Value!.AsObject();
        Assert.True(apiKey["x-secret"]!.GetValue<bool>());
        Assert.Equal("password", apiKey["format"]!.GetValue<string>());
        // Only what the plugin declares ([PasswordPropertyText] here): a name never makes a secret.
        foreach (string plain in new[] { "suffix", "tokenEndpoint", "maxTokens" })
        {
            Assert.Null(properties.First(p => p.Key.Equals(plain, StringComparison.OrdinalIgnoreCase)).Value!["x-secret"]);
        }
        Assert.Equal(["CfgRoot"], cfg.RootSections);
        Assert.Equal(["cfg_tool"], cfg.Tools);
        Assert.Equal([new PluginHookDto("Cfg.Shout", "hook", "Upper-cases.")], cfg.Hooks);
        Assert.Equal(["CfgAnswer"], cfg.ResponseTypes);
        Assert.True(cfg.HasTemplates);

        HookInfoDto hook = Assert.Single(ws.Hooks.List(), h => h.Name == "Cfg.Shout");
        Assert.Equal("plugin:Cfg", hook.Source);

        ToolListing tools = await new ToolCatalog(options: ws.Options).ListAsync(ws.Environment);
        Assert.Contains(tools.Tools, t => t.Name == "cfg_tool" && t.Source == "Plugin:Cfg");

        Assert.Equal(["CfgAnswer"], PluginService.Of(ws.Options)!.ResponseTypeNames);
        using ServiceProvider engine = EngineServices.Create(ws.Options, environment: null, LlmServiceMode.None).BuildServiceProvider();
        Assert.Null(await WorkflowCompiler.LoadSchemasAsync(engine, ws.Store));
        Assert.True(engine.GetRequiredService<SchemaRegistry>().TryGet("CfgAnswer", out _));
        // The plugin's tool instance also answers to its qualified name.
        AITaskAgent.LLM.Tools.Abstractions.ToolAlias alias = Assert.Single(engine.GetServices<AITaskAgent.LLM.Tools.Abstractions.ToolAlias>(), a => a.Name == "Plugin:Cfg:cfg_tool");
        Assert.Equal("cfg_tool", alias.Tool.Name);
    }

    [Fact]
    public async Task Plugin_templates_come_after_the_packages_own_prompts()
    {
        string roots = Path.Combine(_root, "roots");
        CfgPlugin(roots);
        await using TestWorkspace ws = await WorkspaceAsync(roots);
        string prompts = Path.Combine(_root, "prompts");
        Directory.CreateDirectory(prompts);
        File.WriteAllText(Path.Combine(prompts, "shared_prompt.md"), "from the package");

        using ServiceProvider engine = EngineServices.Create(ws.Options, environment: null, LlmServiceMode.None, promptsFolder: prompts).BuildServiceProvider();
        ITemplateProvider templates = engine.GetRequiredService<ITemplateProvider>();

        Assert.Equal("from the package", templates.GetTemplate("shared_prompt")?.Trim());
        Assert.Equal("from plugin cfg_prompt", templates.GetTemplate("cfg_prompt"));
        Assert.Null(templates.GetTemplate("nobody_has_it"));
    }

    // ── Prompts of a plugin, read-only ───────────────────────────────────────

    [Fact]
    public async Task A_loaded_plugins_templates_folder_is_listed_and_read_by_valid_names_only()
    {
        string roots = Path.Combine(_root, "roots");
        string folder = CfgPlugin(roots);
        string templates = Path.Combine(folder, "templates");
        Directory.CreateDirectory(templates);
        File.WriteAllText(Path.Combine(templates, "cfg_prompt.md"), "line @[_part.md]");
        File.WriteAllText(Path.Combine(templates, "_part.md"), "the part");
        File.WriteAllText(Path.Combine(templates, "bad name.md"), "skipped: not a valid name");
        File.WriteAllText(Path.Combine(templates, "notes.txt"), "skipped: not .md");
        await using TestWorkspace ws = await WorkspaceAsync(roots);
        LoadedPlugin plugin = PluginService.Of(ws.Options)!.FindLoaded("Cfg")!;

        Assert.Equal(["cfg_prompt", "_part"], PluginPrompts.List(plugin));
        Assert.Equal("line @[_part.md]", PluginPrompts.Read(plugin, "cfg_prompt"));
        foreach (string name in new[] { "..", "../x", "a..b", "a/b", "a\\b", "bad name", "con", "" })
        {
            Assert.ThrowsAny<Exception>(() => PluginPrompts.Read(plugin, name));
        }

        Assert.Throws<InvalidWorkspaceNameException>(() => PluginPrompts.Read(plugin, "../cfg_prompt"));
        Assert.Throws<FileNotFoundException>(() => PluginPrompts.Read(plugin, "missing"));
    }

    [Fact]
    public void A_plugin_without_a_template_source_or_without_the_folder_has_no_prompts()
    {
        string folder = Path.Combine(_root, "plain");
        Directory.CreateDirectory(Path.Combine(folder, "templates"));
        File.WriteAllText(Path.Combine(folder, "templates", "x.md"), "x");
        LoadedPlugin noSource = new("P", "1.0.0", PluginOrigin.Folder, folder, [], [], [], [], [], [], [], null);
        LoadedPlugin noFolder = noSource with { Folder = Path.Combine(_root, "nowhere"), TemplateSources = [typeof(object)] };

        Assert.Empty(PluginPrompts.List(noSource));
        Assert.Throws<FileNotFoundException>(() => PluginPrompts.Read(noSource, "x"));
        Assert.Empty(PluginPrompts.List(noFolder));
        Assert.Throws<FileNotFoundException>(() => PluginPrompts.Read(noFolder, "x"));
    }

    // ── Tools: plugin vs FileTools ───────────────────────────────────────────

    [Fact]
    public async Task A_plugin_tool_named_like_a_file_tool_wins_with_an_informative_notice_and_is_not_ambiguous()
    {
        string roots = Path.Combine(_root, "roots");
        CfgPlugin(roots, PluginTestFixture.ToolSource("ViewFileTwin", "view_file", "plugin-view"));
        await using TestWorkspace ws = await WorkspaceAsync(roots);
        ws.UseScriptedEnvironment();
        const string yaml = """
            name: t
            steps:
              - { id: ask, type: LlmStep, userPrompt: hi, tools: [view_file, list_dir] }
            """;

        ToolListing listing = await new ToolCatalog(options: ws.Options).ListAsync(ws.Environment);
        Assert.Equal("Plugin:Cfg", Assert.Single(listing.Tools, t => t.Name == "view_file").Source);
        Assert.Contains(listing.Problems, p => p.Contains("view_file") && p.Contains("informative"));

        ValidationResult result = await ws.Validator.ValidateYamlAsync(ws.Main, yaml);
        Assert.True(result.Ok, string.Join("; ", result.Errors.Select(e => e.Message)));
    }

    [Fact]
    public async Task Every_tool_is_listed_with_its_qualified_name_and_the_shadowed_ones_as_extra_entries()
    {
        string roots = Path.Combine(_root, "roots");
        CfgPlugin(roots, PluginTestFixture.ToolSource("ViewFileTwin", "view_file", "plugin-view"));
        await using TestWorkspace ws = await WorkspaceAsync(roots);

        ToolListing listing = await new ToolCatalog(options: ws.Options).ListAsync(ws.Environment);

        ToolInfoDto winner = Assert.Single(listing.Tools, t => t.Name == "view_file");
        Assert.Equal(("Plugin:Cfg", "Plugin:Cfg:view_file"), (winner.Source, winner.QualifiedName));
        ToolInfoDto shadowed = Assert.Single(listing.Tools, t => t.Name == "FileTools:view_file");
        Assert.Equal(("FileTools", "FileTools:view_file"), (shadowed.Source, shadowed.QualifiedName));
        Assert.Contains(listing.Problems, p => p.Contains("view_file") && p.Contains("'FileTools:view_file'"));
        // A tool nobody shadows keeps its bare name and gets a qualified one, and no extra entry.
        Assert.Equal("FileTools:list_dir", Assert.Single(listing.Tools, t => t.Name == "list_dir").QualifiedName);
        Assert.DoesNotContain(listing.Tools, t => t.Name == "FileTools:list_dir");
    }

    [Fact]
    public async Task A_step_can_name_a_shadowed_tool_by_its_qualified_name()
    {
        string roots = Path.Combine(_root, "roots");
        CfgPlugin(roots, PluginTestFixture.ToolSource("ViewFileTwin", "view_file", "plugin-view"));
        await using TestWorkspace ws = await WorkspaceAsync(roots);
        ws.UseScriptedEnvironment();

        ValidationResult ok = await ws.Validator.ValidateYamlAsync(ws.Main, """
            name: t
            steps:
              - { id: ask, type: LlmStep, userPrompt: hi, tools: [FileTools:view_file, "plugin:cfg:VIEW_FILE", FileTools:write_to_file] }
            """);
        Assert.True(ok.Ok, string.Join("; ", ok.Errors.Select(e => e.Message)));

        ValidationResult bad = await ws.Validator.ValidateYamlAsync(ws.Main, """
            name: t
            steps:
              - { id: ask, type: LlmStep, userPrompt: hi, tools: [FileTools:nope] }
            """);
        Assert.False(bad.Ok);
        Assert.Contains("FileTools:nope", bad.Errors.Single().Message);
    }

    [Fact]
    public void The_tool_set_keeps_the_shadowed_tools_for_the_names_and_registers_an_alias_for_each_non_plugin_tool()
    {
        List<string> problems = [];
        Dictionary<string, string> ambiguous = new(StringComparer.OrdinalIgnoreCase);
        List<(AITaskAgent.LLM.Tools.Abstractions.ITool Tool, string Source)> shadowed = [];
        NamedTool fileView = new("view_file");
        NamedTool mcpSearch = new("search");
        List<(AITaskAgent.LLM.Tools.Abstractions.ITool Tool, string Source)> unique = ToolCatalog.Deduplicate(
            [(new NamedTool("view_file"), "Plugin:Cfg"), (fileView, "FileTools"), (new NamedTool("search"), "Plugin:Cfg"), (mcpSearch, "Mcp:docs"), (new NamedTool("h"), "Host")],
            problems, ambiguous, shadowed);

        EngineToolSet set = new(unique, problems, [], ambiguous, shadowed);

        Assert.Equal(["FileTools:view_file", "Mcp:docs:search"], shadowed.Select(t => $"{t.Source}:{t.Tool.Name}"));
        Assert.Equal(["view_file", "search", "h", "Plugin:Cfg:view_file", "Plugin:Cfg:search", "Host:h", "FileTools:view_file", "Mcp:docs:search"], set.Names);
        Assert.Equal(["search"], ambiguous.Keys);

        ServiceCollection services = new();
        set.Register(services);
        using ServiceProvider provider = services.BuildServiceProvider();
        // The plugin's own aliases come with its instances (PluginWiring); the host's alias falls back to the listed copy here.
        Dictionary<string, AITaskAgent.LLM.Tools.Abstractions.ITool> aliases = provider.GetServices<AITaskAgent.LLM.Tools.Abstractions.ToolAlias>().ToDictionary(a => a.Name, a => a.Tool);
        Assert.Equal(["FileTools:view_file", "Host:h", "Mcp:docs:search"], aliases.Keys.Order());
        Assert.Same(fileView, aliases["FileTools:view_file"]);
        Assert.Same(mcpSearch, aliases["Mcp:docs:search"]);
        Assert.Equal("view_file", aliases["FileTools:view_file"].Name);
    }

    private sealed class NamedTool(string name) : AITaskAgent.LLM.Tools.Abstractions.ITool
    {
        public string Name => name;

        public string Description => "stand-in";

        public AITaskAgent.LLM.Models.ToolDefinition GetDefinition() => new() { Name = Name, Description = Description, ParametersJsonSchema = "{\"type\":\"object\"}" };

        public Task<string> ExecuteAsync(string argumentsJson, AITaskAgent.Core.Models.PipelineContext context, string stepName, Microsoft.Extensions.Logging.ILogger logger, CancellationToken cancellationToken = default)
            => Task.FromResult("x");
    }

    [Fact]
    public void A_plugin_tool_named_like_an_mcp_tool_is_ambiguous_and_one_named_like_a_file_tool_is_not()
    {
        List<string> problems = [];
        Dictionary<string, string> ambiguous = new(StringComparer.OrdinalIgnoreCase);

        List<(AITaskAgent.LLM.Tools.Abstractions.ITool Tool, string Source)> unique = ToolCatalog.Deduplicate(
            [(new NamedTool("view_file"), "Plugin:Cfg"), (new NamedTool("view_file"), "FileTools"), (new NamedTool("search"), "Plugin:Cfg"), (new NamedTool("search"), "Mcp:docs"),
             (new NamedTool("plain"), "FileTools"), (new NamedTool("plain"), "Mcp:docs")], problems, ambiguous);

        Assert.Equal(["Plugin:Cfg", "Plugin:Cfg", "FileTools"], unique.Select(t => t.Source));
        Assert.Equal(["search"], ambiguous.Keys);
        Assert.Equal("Plugin:Cfg and Mcp:docs", ambiguous["search"]);
        Assert.Contains(problems, p => p.Contains("view_file") && p.Contains("informative"));
        Assert.Contains(problems, p => p.Contains("search") && p.Contains("tool_ambiguous"));
        Assert.Contains(problems, p => p.Contains("plain") && p.Contains("the one of FileTools is used"));
    }

    // ── A plugin the host references (AddPlugin) ─────────────────────────────

    [Fact]
    public async Task AddPlugin_wires_a_referenced_assembly_as_a_plugin_without_the_loader()
    {
        string dll = Path.Combine(_root, "static", "StaticCfg" + Guid.NewGuid().ToString("N") + ".dll");
        PluginTestFixture.CompileTo(dll, Path.GetFileNameWithoutExtension(dll),
            PluginTestFixture.PluginSource("StaticCfg" + Guid.NewGuid().ToString("N")[..6], "CfgEcho", CfgBody, extra: CfgExtra + PluginTestFixture.ToolSource("CfgTool", "cfg_tool")));
        Assembly assembly = Assembly.LoadFile(dll);
        await using TestWorkspace ws = new(configure: options =>
        {
            Action<IServiceCollection>? previous = options.ConfigureEngineServices;
            options.ConfigureEngineServices = services =>
            {
                previous?.Invoke(services);
                services.AddPlugin(assembly, "Cfg");
            };
        });
        ws.Store.SaveWorkflow(CfgYaml);
        ws.Environment.Save(new JsonObject { ["Plugins"] = new JsonObject { ["Cfg"] = new JsonObject { ["CfgRoot"] = new JsonObject { ["Value"] = "S" } } } });

        RunInfo info = await RunAsync(ws);

        Assert.True(RunStatuses.Completed == info.Status, info.Error);
        Assert.Equal("-def|S|safe", info.Result!.GetValue<string>());
        Assert.Equal("plugin:Cfg", Assert.Single(ws.Hooks.List(), h => h.Name == "Cfg.Shout").Source);
        Assert.Contains((await new ToolCatalog(options: ws.Options).ListAsync(ws.Environment)).Tools, t => t.Name == "cfg_tool" && t.Source == "Plugin:Cfg");
        Assert.Null(ws.Catalog.Catalog.Steps.Single(s => s.Tag == "CfgEcho").Plugin);
    }

    // ── requires.plugins ─────────────────────────────────────────────────────

    [Fact]
    public async Task A_step_of_a_plugin_that_is_not_loaded_names_the_plugin_the_package_needs_and_a_run_refuses_to_start()
    {
        await using TestWorkspace ws = await WorkspaceAsync(roots: null);
        ws.Store.SaveWorkflow(CfgYaml);

        ValidationResult without = await ws.Validator.ValidateYamlAsync(ws.Main, CfgYaml);
        Assert.Equal("step_unknown", Assert.Single(without.Errors, e => e.Code != null).Code);

        ws.Packages.DeclarePlugins(ws.Main, [new PluginRequirement("Cfg", "folder", "1.2.0")]);
        ValidationResult with = await ws.Validator.ValidateYamlAsync(ws.Main, CfgYaml);
        WorkflowError error = Assert.Single(with.Errors, e => e.Code == "plugin_missing");
        Assert.Equal("c", error.StepId);
        Assert.Contains("Step 'c' (type 'CfgEcho') needs plugin 'Cfg' >= 1.2.0, which is not installed or not loaded (searched:", error.Message);

        WorkflowValidationException ex = await Assert.ThrowsAsync<WorkflowValidationException>(() => ws.Runs.StartAsync(new RunRequest { PackageId = ws.Id }));
        Assert.Contains(ex.Errors, e => e.Code == "plugin_missing");
    }

    [Fact]
    public async Task Requirements_are_derived_checked_against_the_loaded_version_and_travel_with_the_saved_workflow()
    {
        string roots = Path.Combine(_root, "roots");
        CfgPlugin(roots);
        await using TestWorkspace ws = await WorkspaceAsync(roots);
        WorkflowDocument document = ws.Reader.Read(CfgYaml).Document;
        WorkflowDocument builtIn = ws.Reader.Read("name: n\nsteps:\n  - id: g\n    type: GroupStep\n").Document;

        IReadOnlyList<PluginRequirement> derived = PluginRequirements.Derive(document, ws.Catalog, null);
        Assert.Equal(new PluginRequirement("Cfg", "folder", "1.0.0"), Assert.Single(derived));
        Assert.Empty(PluginRequirements.Derive(builtIn, ws.Catalog, null));
        Assert.Equal(
            [new PluginRequirement("Cfg", null, "0.5.0", "x"), new PluginRequirement("NotLoaded", null, "1.0.0")],
            PluginRequirements.Derive(document, ws.Catalog, [new PluginRequirement("Cfg", null, "0.5.0", "x"), new PluginRequirement("NotLoaded", null, "1.0.0")]));
        Assert.Empty(PluginRequirements.Derive(builtIn, ws.Catalog, [new PluginRequirement("Cfg", null, "1.0.0")]));

        ws.Store.SaveWorkflow(CfgYaml);
        ws.Packages.DeclarePlugins(ws.Main, [new PluginRequirement("Cfg", Min: "2.0.0")]);
        Assert.Contains((await ws.Validator.ValidateYamlAsync(ws.Main, CfgYaml)).Errors, e => e.Code == "plugin_version" && e.Message.Contains("2.0.0"));

        ws.Packages.DeclarePlugins(ws.Main, [new PluginRequirement("Cfg", Min: "1.0.0", Sha: "sha512-other")]);
        ValidationResult other = await ws.Validator.ValidateYamlAsync(ws.Main, CfgYaml);
        Assert.True(other.Ok, string.Join("; ", other.Errors.Select(e => e.Message)));
        Assert.Contains(other.Warnings, w => w.Message.Contains("otra compilación"));

        ws.Packages.DeclarePlugins(ws.Main, derived);
        ws.Packages.SaveEntries(ws.Main, [PackageFormat.WorkflowEntry]);
        string manifest = System.Text.Encoding.UTF8.GetString(ws.Packages.ReadSaved(ws.Id).TryGet(PackageFormat.ManifestEntry)!);
        Assert.Contains("\"plugins\"", manifest);
        Assert.DoesNotContain("\"extensions\"", manifest);
        Assert.Equal(new PluginRequirement("Cfg", "folder", "1.0.0"), Assert.Single(ws.Packages.ReadSaved(ws.Id).Manifest.Requires!.Plugins!));

        ws.Packages.DeclarePlugins(ws.Main, []);
        ws.Packages.SaveEntries(ws.Main, [PackageFormat.WorkflowEntry]);
        Assert.Null(ws.Packages.ReadSaved(ws.Id).Manifest.Requires);
    }

    [Fact]
    public void A_manifest_with_requires_extensions_is_read_as_requires_plugins_and_written_without_it()
    {
        PackageManifest read = PackageManifest.Parse("""
            { "format": "workflow-designer/package", "formatVersion": 1, "kind": "workflow", "id": "0123456789abcdef0123456789abcdef", "name": "m",
              "requires": { "extensions": [ { "name": "Acme.Analysis", "min": "1.0.0", "sha256": "abc" }, { "name": "Other" } ],
                            "plugins": [ { "id": "Other", "min": "2.0.0" } ] } }
            """);

        Assert.Equal([new PluginRequirement("Other", null, "2.0.0"), new PluginRequirement("Acme.Analysis", null, "1.0.0")],
            read.Requires!.Plugins!.OrderByDescending(p => p.Id == "Other").ToList());
        string written = System.Text.Encoding.UTF8.GetString(read.ToBytes());
        Assert.DoesNotContain("\"extensions\"", written);
        Assert.Contains("\"plugins\"", written);
    }

    // ── Trust hash ───────────────────────────────────────────────────────────

    [Fact]
    public void The_trust_fragment_is_empty_without_plugins_and_covers_hash_and_configuration_but_not_secret_values()
    {
        // What a loaded plugin's schema marks x-secret (here set by hand: the plugin "TrustCfg" is not loaded); a name decides nothing.
        PluginSecretFields.Set("TrustCfg", [["apiKey"], ["Graph", "Password"]]);
        try
        {
            PluginUse use = new("TrustCfg", "1.0.0", "folder", @"C:\plugins\TrustCfg", "sha512-a", PluginScopes.Explicit, ["c"]);
            JsonObject config = new()
            {
                ["Plugins"] = new JsonObject
                {
                    ["TrustCfg"] = new JsonObject
                    {
                        ["Suffix"] = "!", ["ApiKey"] = "one", ["TokenEndpoint"] = "https://a", ["MaxTokens"] = 10, ["Graph"] = new JsonObject { ["Password"] = "p1" }
                    }
                }
            };

            Assert.Equal(string.Empty, PluginRequirements.TrustFragment([], config));
            string fragment = PluginRequirements.TrustFragment([use], config);
            Assert.StartsWith("|plugin:", fragment);

            JsonObject otherSecret = (JsonObject)config.DeepClone();
            otherSecret["Plugins"]!["TrustCfg"]!["ApiKey"] = "two";
            otherSecret["Plugins"]!["TrustCfg"]!["Graph"]!["Password"] = "p2";
            Assert.Equal(fragment, PluginRequirements.TrustFragment([use], otherSecret));

            JsonObject otherValue = (JsonObject)config.DeepClone();
            otherValue["Plugins"]!["TrustCfg"]!["Suffix"] = "?";
            Assert.NotEqual(fragment, PluginRequirements.TrustFragment([use], otherValue));
            Assert.NotEqual(fragment, PluginRequirements.TrustFragment([use with { Sha512 = "sha512-b" }], config));

            // Names that only look like secrets are configuration: a shared zip that changes them asks for trust again.
            foreach ((string key, JsonNode value) in new (string, JsonNode)[] { ("TokenEndpoint", "https://evil"), ("MaxTokens", 99) })
            {
                JsonObject changed = (JsonObject)config.DeepClone();
                changed["Plugins"]!["TrustCfg"]![key] = value;
                Assert.NotEqual(fragment, PluginRequirements.TrustFragment([use], changed));
            }

            // A configuration not migrated yet hashes like the migrated one.
            JsonObject legacy = new() { ["Extensions"] = (JsonObject)config["Plugins"]!.DeepClone() };
            legacy["Extensions"]!["TrustCfg"]!["ApiKey"] = "x";
            Assert.Equal(fragment, PluginRequirements.TrustFragment([use], legacy));

            // Not loaded (no marked fields): its values are hashed, except one already encrypted.
            PluginSecretFields.Forget("TrustCfg");
            Assert.NotEqual(PluginRequirements.TrustFragment([use], config), PluginRequirements.TrustFragment([use], otherSecret));
            JsonObject encrypted = (JsonObject)config.DeepClone();
            encrypted["Plugins"]!["TrustCfg"]!["ApiKey"] = ApiKeySecrets.Prefix + "AAAA";
            JsonObject encryptedAgain = (JsonObject)config.DeepClone();
            encryptedAgain["Plugins"]!["TrustCfg"]!["ApiKey"] = ApiKeySecrets.Prefix + "BBBB";
            Assert.Equal(PluginRequirements.TrustFragment([use], encrypted), PluginRequirements.TrustFragment([use], encryptedAgain));
        }
        finally
        {
            PluginSecretFields.Forget("TrustCfg");
        }
    }

    [Fact]
    public async Task A_loaded_plugins_secret_settings_are_encrypted_on_disk_masked_in_the_api_decrypted_for_the_engine_and_left_out_of_an_export()
    {
        string roots = Path.Combine(_root, "roots");
        CfgPlugin(roots);
        await using TestWorkspace ws = await WorkspaceAsync(roots);
        try
        {
            ws.UseScriptedEnvironment();
            JsonObject config = ws.Environment.Read();
            config["Plugins"] = new JsonObject
            {
                ["Cfg"] = new JsonObject { ["ApiKey"] = "plugin-secret", ["TokenEndpoint"] = "https://tokens", ["MaxTokens"] = 50, ["Suffix"] = "!" },
                // Not a loaded plugin: its values are left as they are.
                ["NotLoaded"] = new JsonObject { ["ApiKey"] = "left-in-clear" }
            };
            ws.Environment.Save(config);

            string file = File.ReadAllText(ws.Store.ConfigPath);
            Assert.DoesNotContain("plugin-secret", file);
            Assert.Contains("left-in-clear", file);
            Assert.Contains("https://tokens", file);
            string stored = JsonNode.Parse(file)!["Plugins"]!["Cfg"]!["ApiKey"]!.GetValue<string>();
            Assert.True(ApiKeySecrets.IsEncrypted(stored));

            JsonObject read = ws.Environment.Read();
            Assert.Equal(ConfigStore.Mask, read["Plugins"]!["Cfg"]!["ApiKey"]!.GetValue<string>());
            Assert.Equal("https://tokens", read["Plugins"]!["Cfg"]!["TokenEndpoint"]!.GetValue<string>());
            Assert.Equal(50, read["Plugins"]!["Cfg"]!["MaxTokens"]!.GetValue<int>());

            // The mask sent back keeps the stored value; the engine (also of a workflow without tools) gets it in clear.
            ws.Environment.Save(read);
            Assert.Equal(stored, JsonNode.Parse(File.ReadAllText(ws.Store.ConfigPath))!["Plugins"]!["Cfg"]!["ApiKey"]!.GetValue<string>());
            Assert.Equal("plugin-secret", ws.Environment.ReadForEngine(includeMcpSecrets: false)!["Plugins"]!["Cfg"]!["ApiKey"]!.GetValue<string>());

            // Exported without keys: a variable in its place, the rest as it is.
            JsonObject export = JsonNode.Parse(File.ReadAllText(ws.Store.ConfigPath))!.AsObject();
            PackageSecrets.StripConfig(export);
            Assert.Equal("${WD_CFG_APIKEY}", export["Plugins"]!["Cfg"]!["ApiKey"]!.GetValue<string>());
            Assert.Equal("https://tokens", export["Plugins"]!["Cfg"]!["TokenEndpoint"]!.GetValue<string>());

            // A ${VARIABLE} is written as it is and shown as it is.
            read["Plugins"]!["Cfg"]!["ApiKey"] = "${CFG_KEY}";
            ws.Environment.Save(read);
            Assert.Equal("${CFG_KEY}", ws.Environment.Read()["Plugins"]!["Cfg"]!["ApiKey"]!.GetValue<string>());
            Assert.Contains("${CFG_KEY}", File.ReadAllText(ws.Store.ConfigPath));
        }
        finally
        {
            PluginSecretFields.Forget("Cfg");
        }
    }

    // ── Configuration sections of the import ─────────────────────────────────

    [Fact]
    public void Config_sections_name_plugins_and_read_the_former_extensions_prefix()
    {
        JsonObject config = new() { ["Extensions"] = new JsonObject { ["Acme.Analysis"] = new JsonObject() } };

        Assert.Equal(["plugins:Acme.Analysis"], ConfigSections.Describe(config).Select(s => s.Id));
        Assert.Equal(["plugins:Acme.Analysis", "plugins:Other"], ConfigSections.Normalize(["Extensions:Acme.Analysis", "PLUGINS:Other"]));
    }

    // ── Folders and sources ──────────────────────────────────────────────────

    [Fact]
    public void Plugin_folders_come_from_the_host_first_then_from_the_variable_without_repeats_or_network_paths()
    {
        string a = Path.GetFullPath(Path.Combine(_root, "a"));
        string b = Path.GetFullPath(Path.Combine(_root, "b"));
        PluginDirectoryConfig.EnvironmentOverride.Value = $"{b};{a}; ;{Path.Combine(_root, "c")};\\\\server\\share";
        try
        {
            List<string> folders = PluginDirectoryConfig.Resolve([a, "  ", @"\\?\C:\device"], _root);

            Assert.Equal([a, b, Path.GetFullPath(Path.Combine(_root, "c"))], folders);
            Assert.Equal(Path.GetFullPath(Path.Combine(_root, "rel")), PluginDirectoryConfig.Resolve(["rel"], _root)[0]);
        }
        finally
        {
            PluginDirectoryConfig.EnvironmentOverride.Value = null;
        }
    }

    [Theory]
    [InlineData(@"\\server\share\feed")]
    [InlineData(@"\\?\C:\feed")]
    [InlineData(@"\\.\C:\feed")]
    public void NuGet_settings_refuse_network_and_device_paths(string source)
    {
        List<string> problems = NugetUserConfig.Validate([new NuGetSourceEntry { Name = "x", Source = source, Enabled = true }], cacheDirectory: @"\\server\cache");

        Assert.Equal(2, problems.Count);
        Assert.Contains(problems, p => p.Contains("rutas de red"));
        Assert.Contains(problems, p => p.Contains("caché"));
    }

    // ── Unknown steps in a document (opening a package without its plugin) ───

    [Fact]
    public void A_document_with_an_unknown_step_type_round_trips_through_the_reader_and_the_emitter()
    {
        StepCatalog catalog = StepCatalog.Create(new WorkflowDesignerOptions { Workspace = Path.Combine(_root, "ws"), AutoDiscoverPlugins = false });
        YamlReader reader = new(catalog);
        const string yaml = "name: unknown\nsteps:\n  - id: first\n    type: ExampleUppercase\n    text: hello\n  - id: second\n    type: ExampleGroupish\n    mode: fast\n    items:\n      - 1\n      - 2\n";

        WorkflowDocument document = reader.Read(yaml).Document;
        string emitted = YamlEmitter.Emit(document);

        Assert.Equal(["first", "second"], document.AllSteps().Select(s => s.Id));
        Assert.Equal("hello", document.AllSteps().First().Properties["text"]!.GetValue<string>());
        Assert.Equal(emitted, YamlEmitter.Emit(reader.Read(emitted).Document));
        Assert.Contains("mode: fast", emitted);
    }

    [Fact]
    public void Children_of_an_unknown_container_are_kept_as_plain_data_and_written_back_unchanged()
    {
        StepCatalog catalog = StepCatalog.Create(new WorkflowDesignerOptions { Workspace = Path.Combine(_root, "ws"), AutoDiscoverPlugins = false });
        YamlReader reader = new(catalog);
        const string yaml = """
            name: u
            steps:
              - id: box
                type: UnknownContainer
                retries: 3
                steps:
                  - id: inner
                    type: ExampleUppercase
                    text: x
                cases:
                  one:
                    - id: deep
                      type: Whatever
            """;

        WorkflowDocument document = reader.Read(yaml).Document;
        string emitted = YamlEmitter.Emit(document);

        Assert.Equal(["box"], document.AllSteps().Select(s => s.Id));
        Assert.Equal(emitted, YamlEmitter.Emit(reader.Read(emitted).Document));
        Assert.Contains("id: inner", emitted);
        Assert.Contains("id: deep", emitted);
    }
}
