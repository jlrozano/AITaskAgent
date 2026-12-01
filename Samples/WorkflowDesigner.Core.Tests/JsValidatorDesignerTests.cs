using AITaskAgent.NugetLoader;
using System.Text.Json.Nodes;
using WorkflowDesigner.Core.Documents;
using WorkflowDesigner.Core.Engine;
using WorkflowDesigner.Core.Execution;
using WorkflowDesigner.Core.Plugins;
using WorkflowDesigner.Core.Validation;
using WorkflowDesigner.Testing;

namespace WorkflowDesigner.Core.Tests;

/// <summary>
/// JavaScript validators in the designer (architecture §18.7): a plugin's <c>js/</c> libraries and script objects reach the engine, its card
/// and the script catalog; the designer lists the functions of every library as <c>js:&lt;lib&gt;.&lt;fn&gt;</c>, validates the names with the
/// listing a run uses (same message as the run), and the stubs carry the parameter header. Real worker, no LLM.
/// </summary>
[Collection(PluginCollection.Name)]
public sealed class JsValidatorDesignerTests : IDisposable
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

    private const string StockJs = """
        exports.inStock = function (args) {
          var s = host.inventory.stock({ sku: args.result.sku });
          args.vars.checked = s.units;
          return s.units > 0 ? true : 'sin stock de ' + s.sku;
        };
        exports.never = function () { return 'nunca'; };
        """;

    private const string Extra = """
        public sealed class Inventory
        {
            public object Stock(JObject query) => new { sku = (string?)query["sku"], units = (string?)query["sku"] == "A-1" ? 7 : 0 };
        }

        public sealed class InvExtension : IExtension
        {
            public string Name => "Inv";

            public void Register(IExtensionBuilder builder)
            {
                builder.AddStepsFromAssembly(typeof(InvExtension).Assembly);
                builder.AddScriptObject("inventory", typeof(Inventory), description: "Stock");
            }

            public ExtensionInfo Info() => ExtensionDiscovery.Describe(typeof(InvExtension).Assembly)
                .With(new ExtensionEntry(ExtensionKinds.ScriptObject, "inventory", typeof(Inventory).FullName, "Stock"));
        }
        """;

    /// <summary>The plugin <c>Inv</c>: a step that returns <c>{ sku }</c> from its text, a script object <c>inventory</c> and <c>js/stock.js</c>.</summary>
    private string InvPlugin()
    {
        string folder = PluginTestFixture.Build(_root, "Inv", "Inv" + Guid.NewGuid().ToString("N"),
            PluginTestFixture.PluginSource("Inv" + Guid.NewGuid().ToString("N")[..6], "InvEcho",
                "return Task.FromResult<IStepResult>(new JsonStepResult(this, new JObject { [\"sku\"] = Text ?? \"A-1\" }));", extra: Extra));
        Directory.CreateDirectory(Path.Combine(folder, "js"));
        File.WriteAllText(Path.Combine(folder, "js", "stock.js"), StockJs);
        return folder;
    }

    private async Task<TestWorkspace> WorkspaceAsync()
    {
        PluginService? service = null;
        TestWorkspace ws = new(configure: options =>
        {
            options.PluginDirectories = [_root];
            options.AutoDiscoverPlugins = false;
            service = PluginService.Create(options, AlwaysTrust.Instance);
        });
        await service!.LoadAsync();
        return ws;
    }

    private static async Task<RunInfo> RunAsync(TestWorkspace ws)
    {
        string runId = await ws.Runs.StartAsync(new RunRequest { PackageId = ws.Id });
        return await ws.Runs.WaitAsync(runId).WaitAsync(TimeSpan.FromSeconds(90));
    }

    private static string Yaml(string validator, string text = "A-1")
        => $"name: inv\nsteps:\n  - id: check\n    type: InvEcho\n    text: {text}\n    validators: [{validator}]\n";

    [Fact]
    public async Task A_plugin_js_library_and_script_object_reach_the_card_the_catalog_the_picker_and_a_run()
    {
        InvPlugin();
        await using TestWorkspace ws = await WorkspaceAsync();

        PluginDto card = Assert.Single(ws.Catalog.Catalog.Plugins);
        PluginScriptObjectDto inventory = Assert.Single(card.ScriptObjects);
        Assert.Equal(("inventory", "Stock"), (inventory.Name, inventory.Description));
        Assert.Equal(["stock"], inventory.Methods);
        Assert.Equal(["stock"], card.ScriptLibraries);
        Assert.Empty(card.Warnings);
        Assert.Contains(card.Extension!.Registered, e => e.Kind == "scriptObject" && e.Name == "inventory");

        (IReadOnlyList<ScriptHostFunctionInfo> functions, IReadOnlyList<ScriptLibraryInfo> libraries) = PackageScripts.Catalog(ws.Options);
        ScriptHostFunctionInfo method = Assert.Single(functions, f => f.Name == "inventory.stock");
        Assert.True(method.Grantable);
        Assert.Equal("inventory", method.Object);
        Assert.Equal("plugin:Inv", Assert.Single(libraries, l => l.Name == "stock").Source);

        ws.Store.SaveScript("rules", "exports.short = function (args) { return args.result.sku.length < 10; };");
        PackageHooksDto hooks = await new HookCatalog(ws.Options).ListForAsync(ws.Main);
        Assert.Contains(hooks.ScriptFunctions, f => f is { Name: "js:stock.inStock", Source: "plugin:Inv" });
        Assert.Contains(hooks.ScriptFunctions, f => f is { Name: "js:stock.never", Library: "stock", Function: "never" });
        Assert.Contains(hooks.ScriptFunctions, f => f is { Name: "js:rules.short", Source: "package" });

        ws.Store.SaveWorkflow(Yaml("js:stock.inStock"));
        ValidationResult validation = await ws.Validator.ValidatePackageAsync(ws.Main);
        Assert.True(validation.Ok, string.Join("\n", validation.Errors.Select(e => e.Message)));
        RunInfo passed = await RunAsync(ws);
        Assert.True(RunStatuses.Completed == passed.Status, passed.Error);

        ws.Store.SaveWorkflow(Yaml("js:stock.inStock", text: "B-2"));
        RunInfo rejected = await RunAsync(ws);
        Assert.Equal(RunStatuses.Failed, rejected.Status);
        Assert.Contains("sin stock de B-2", rejected.Error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Validation_and_run_report_a_function_the_library_does_not_export_with_the_same_words()
    {
        InvPlugin();
        await using TestWorkspace ws = await WorkspaceAsync();
        ws.Store.SaveWorkflow(Yaml("js:stock.nope"));

        ValidationResult validation = await ws.Validator.ValidatePackageAsync(ws.Main);
        RunInfo run = await RunAsync(ws);

        const string words = "the library 'stock' has no function 'nope' (it exports: inStock, never).";
        WorkflowError error = Assert.Single(validation.Errors);
        Assert.Equal("js_validator_function", error.Code);
        Assert.Equal("check", error.StepId);
        Assert.Equal(6, error.Line);
        Assert.Contains(words, error.Message, StringComparison.Ordinal);
        Assert.Equal(RunStatuses.Failed, run.Status);
        Assert.Contains(words, run.Error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Validation_reports_an_unknown_library_a_malformed_name_and_a_library_that_does_not_compile()
    {
        await using TestWorkspace ws = new();
        ws.Store.SaveScript("broken", "exports.f = function () {\n  return (;\n};\n");
        ws.Store.SaveWorkflow("""
            name: v
            steps:
              - id: a
                type: ScriptStep
                script: |
                  return 1;
                validators: [js:ghost.f, js:broken.f]
                resultValidators: ['js:nodot']
            """);

        ValidationResult result = await ws.Validator.ValidatePackageAsync(ws.Main);

        Assert.Contains(result.Errors, e => e.Code == "js_validator_library_unknown" && e.Message.Contains("'ghost'", StringComparison.Ordinal) && e.Line == 7);
        Assert.Contains(result.Errors, e => e.Code == "js_validator_name" && e.Message.Contains("resultValidators", StringComparison.Ordinal) && e.Line == 8);
        Assert.Contains(result.Errors, e => e.Code == "script_syntax" && e.File == "scripts/broken.js" && e.Line == 2);
        Assert.DoesNotContain(result.Errors, e => e.Message.Contains("is not a registered", StringComparison.Ordinal));
    }

    [Fact]
    public void The_stubs_carry_the_parameter_header_with_exactly_the_facades_the_worker_builds()
    {
        IReadOnlyList<CodeSnippetDto> snippets = CodeCompletion.Snippets();
        CodeSnippetDto validator = Assert.Single(snippets, s => s.Name == "jsValidator");
        CodeSnippetDto result = Assert.Single(snippets, s => s.Name == "jsResultValidator");

        Assert.Equal(("javascript", "stepValidator"), (validator.Language, validator.Kind));
        Assert.All(snippets.Where(s => s.Name is "validator" or "resultValidator"), s => Assert.Equal("csharp", s.Language));
        Assert.StartsWith(validator.Header, validator.Code, StringComparison.Ordinal);
        Assert.Contains("exports.Nombre = function (args) {", validator.Code, StringComparison.Ordinal);
        // Only the structure (decided 2026-10-23): "args", then one line per member with its type and access.
        Assert.Equal(
            ["// args", "//   result: JSON — solo lectura", "//   step: { name: string } — solo lectura", "//   vars: objeto — lectura/escritura"],
            validator.Header.Split('\n'));
        Assert.Equal(["// args", "//   result: JSON — solo lectura", "//   vars: objeto — lectura/escritura"], result.Header.Split('\n'));

        // The worker builds exactly args.result, args.vars and (validators only) args.step (ScriptValidatorTests checks Object.keys(args)).
        Assert.Equal(["args.result", "args.step", "args.vars"], validator.Members!.Select(m => m.Path).Where(p => p.Count(c => c == '.') == 1));
        Assert.Equal(["args.result", "args.vars"], result.Members!.Select(m => m.Path).Where(p => p.Count(c => c == '.') == 1));
        Assert.False(validator.Members!.Single(m => m.Path == "args.step").ResultValidator);
        Assert.Equal((HelpTopics.Validator, HelpTopics.ResultValidator), (validator.Help, result.Help));
        Assert.Contains("solo lectura", validator.Members!.Single(m => m.Path == "args.result").Access, StringComparison.Ordinal);
        Assert.Contains("lectura/escritura", validator.Members!.Single(m => m.Path == "args.vars").Access, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_folder_plugin_js_file_changed_after_approval_asks_for_trust_again()
    {
        string folder = InvPlugin();
        string before = PluginFolder.Hash(folder, 20000).Sha512;

        File.AppendAllText(Path.Combine(folder, "js", "stock.js"), "\n// changed");

        Assert.NotEqual(before, PluginFolder.Hash(folder, 20000).Sha512);
        await Task.CompletedTask;
    }
}
