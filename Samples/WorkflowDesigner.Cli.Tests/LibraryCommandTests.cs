using Microsoft.Extensions.DependencyInjection;
using System.Text.Json.Nodes;
using WorkflowDesigner.Core.Packages;

namespace WorkflowDesigner.Cli.Tests;

/// <summary>
/// <c>library list|import|export|template|config</c> (specification §6 and §7): configurations and step templates of a workspace,
/// and the commands that copy them into a package zip. Cases 22-27 go through the CLI: a template is inserted into a package and
/// the resulting YAML is run without any library. No LLM.
/// </summary>
public sealed class LibraryCommandTests : IDisposable
{
    private const string Stamp = """
        template: Stamp
        description: Adds a header to the input and marks it saved.
        parameters:
          type: object
          properties:
            header: { type: string, default: none, description: Header text }
          additionalProperties: false
        steps:
          - id: contexto
            type: ScriptStep
            script: |
              return Object.assign({}, input, { header: "${{ params.header }}" });
          - id: guardar
            type: ScriptStep
            script: |
              return Object.assign({}, input, { saved: true });
        """;

    private const string Timed = """
        template: Timed
        parameters:
          type: object
          properties:
            n: { type: integer, minimum: 1 }
            m: { type: integer }
          required: [ n ]
          additionalProperties: false
        steps:
          - id: tick
            type: ScriptStep
            timeoutMs: ${{ params.n }}
            maxRetries: ${{ params.m }}
            script: |
              return Object.assign({}, input, { ticked: true });
        """;

    private const string Review = """
        template: Review
        parameters:
          type: object
          properties:
            rol: { type: string, x-editor: role } # the former x-editor, read as profile
          required: [ rol ]
          additionalProperties: false
        steps:
          - id: revisar
            type: LlmStep
            profileName: ${{ params.rol }}
            userPrompt: reviewer_prompt
            outputSchema: Person
            useConversationHistory: false
        """;

    private const string Router = """
        name: route
        steps:
          - id: route
            type: SwitchStep
            on: input.kind
            cases:
              a: []
              b: []
        """;

    private const string PersonSchema = """{ "type": "object", "properties": { "name": { "type": "string" } } }""";

    private readonly CliSandbox _sandbox = new();

    public void Dispose() => _sandbox.Dispose();

    private string Workspace => _sandbox.PathOf("ws");

    private Task<CliResult> Cli(params string[] args) => CliSandbox.InvokeAsync(args);

    private Task<CliResult> Library(params string[] args) => CliSandbox.InvokeAsync([.. args, "--workspace", Workspace]);

    private string TemplateZip(string relativePath, string name, string yaml, IReadOnlyDictionary<string, string>? prompts = null, IReadOnlyDictionary<string, string>? schemas = null, string? layout = null)
    {
        var contents = new PackageContents(PackageManifest.Create(name, PackageFormat.KindTemplate));
        contents.SetText(PackageFormat.TemplateEntry, yaml);
        if (layout != null)
        {
            contents.SetText(PackageFormat.LayoutEntry, layout);
        }

        foreach (var (prompt, text) in prompts ?? new Dictionary<string, string>())
        {
            contents.SetText($"prompts/{prompt}.md", text);
        }

        foreach (var (schema, json) in schemas ?? new Dictionary<string, string>())
        {
            contents.SetText($"schemas/{schema}.json", json);
        }

        var path = _sandbox.PathOf(relativePath);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, PackageArchive.Write(contents));
        return path;
    }

    /// <summary>Imports a template through the CLI (so the import is exercised too).</summary>
    private async Task ImportTemplate(string name, string yaml, IReadOnlyDictionary<string, string>? prompts = null, IReadOnlyDictionary<string, string>? schemas = null)
    {
        var zip = TemplateZip($"src/{name}.zip", name, yaml, prompts, schemas);
        var result = await Library("library", "import", "templates", zip);
        Assert.True(result.ExitCode == ExitCodes.Success, result.Err + result.Out);
    }

    private static string WorkflowOf(string zip) => PackageArchive.Read(zip).TryGetText("workflow.yaml")!;

    private static string[] StepIds(string zip)
        => [.. WorkflowOf(zip).Split('\n').Select(l => l.Trim()).Where(l => l.StartsWith("- id:") || l.StartsWith("id:"))
            .Select(l => l[(l.IndexOf("id:", StringComparison.Ordinal) + 3)..].Trim())];

    private async Task<JsonNode> RunZip(string zip, string inputJson)
    {
        var run = await Cli("run", zip, "--data", _sandbox.Data, "--input-json", inputJson, "--events", "none");
        Assert.True(run.ExitCode == ExitCodes.Success, run.Err + run.Out);
        return JsonNode.Parse(run.Out)!["result"]!;
    }

    // ── list, import, export ────────────────────────────────────────────────

    [Fact]
    public async Task List_an_empty_library_then_import_a_template_and_list_it()
    {
        Directory.CreateDirectory(Workspace);
        var empty = await Library("library", "list");
        Assert.Equal(ExitCodes.Success, empty.ExitCode);
        Assert.Contains("configs:", empty.Out);
        Assert.Contains("templates:", empty.Out);
        Assert.Equal("[]", (await Library("library", "list", "--json")).Out.Trim());

        await ImportTemplate("Stamp", Stamp);

        var list = await Library("library", "list", "templates");
        Assert.Contains("Stamp  [2 step(s); parameters: header; Adds a header", list.Out);
        Assert.DoesNotContain("configs:", list.Out);
        var json = JsonNode.Parse((await Library("library", "list", "--json")).Out)!.AsArray();
        Assert.Equal("Stamp", json.Single()!["name"]!.GetValue<string>());
        Assert.Equal("template", json.Single()!["kind"]!.GetValue<string>());
    }

    [Fact]
    public async Task Import_refuses_a_name_in_use_the_wrong_kind_and_a_broken_template_leaving_the_library_alone()
    {
        Directory.CreateDirectory(Workspace);
        await ImportTemplate("Stamp", Stamp);
        var zip = TemplateZip("again/Stamp.zip", "Stamp", Stamp);

        var twice = await Library("library", "import", "templates", zip);
        Assert.Equal(ExitCodes.Usage, twice.ExitCode);
        Assert.Contains("Stamp", twice.Err);

        var renamed = await Library("library", "import", "templates", zip, "--name", "Stamp2");
        Assert.Equal(ExitCodes.Success, renamed.ExitCode);

        // A workflow package is not a configuration nor a template.
        var asConfig = await Library("library", "import", "configs", _sandbox.Zip("wf.zip", Yaml.Double));
        Assert.Equal(ExitCodes.Usage, asConfig.ExitCode);
        Assert.Contains("rejected", asConfig.Err);

        // A template that names a parameter it does not declare.
        var broken = TemplateZip("broken.zip", "Broken", "template: Broken\nsteps:\n  - id: a\n    type: ScriptStep\n    script: '${{ params.zzz }}'\n");
        var refused = await Library("library", "import", "templates", broken);
        Assert.Equal(ExitCodes.Usage, refused.ExitCode);
        Assert.DoesNotContain("Broken", (await Library("library", "list", "templates")).Out);

        Assert.Equal(ExitCodes.Usage, (await Library("library", "import", "gadgets", zip)).ExitCode);
        Assert.Equal(ExitCodes.Usage, (await Library("library", "import", "templates", _sandbox.PathOf("missing.zip"))).ExitCode);
    }

    [Fact]
    public async Task Export_writes_the_item_as_it_is_in_the_library()
    {
        Directory.CreateDirectory(Workspace);
        await ImportTemplate("Stamp", Stamp);
        var target = _sandbox.PathOf("out/Stamp-copy.zip");

        var result = await Library("library", "export", "templates", "Stamp", "-o", target);

        Assert.Equal(ExitCodes.Success, result.ExitCode);
        Assert.Equal(File.ReadAllBytes(Path.Combine(Workspace, "library", "templates", "Stamp.zip")), File.ReadAllBytes(target));
        Assert.Equal(ExitCodes.Usage, (await Library("library", "export", "templates", "Nope", "-o", target)).ExitCode);
        Assert.Equal(ExitCodes.Usage, (await Library("library", "export", "templates", "Stamp")).ExitCode);
        Assert.Equal(ExitCodes.Usage, (await Library("library", "export", "templates", "Stamp", "-o", target, "--strip")).ExitCode);
    }

    [Fact]
    public async Task Show_describes_the_parameters_and_what_the_template_needs()
    {
        Directory.CreateDirectory(Workspace);
        await ImportTemplate("Review", Review, new Dictionary<string, string> { ["reviewer_prompt"] = "Review it" }, new Dictionary<string, string> { ["Person"] = PersonSchema });

        var text = await Library("library", "template", "show", "Review");
        Assert.Equal(ExitCodes.Success, text.ExitCode);
        Assert.Contains("rol (string, required)", text.Out);
        Assert.Contains("profile parameters rol", text.Out);
        Assert.Contains("schemas Person", text.Out);
        Assert.Contains("prompts reviewer_prompt", text.Out);

        var json = JsonNode.Parse((await Library("library", "template", "show", "Review", "--json")).Out)!;
        Assert.Equal("Review", json["manifest"]!["name"]!.GetValue<string>());
        Assert.Equal("rol", json["requires"]!["profileParameters"]![0]!.GetValue<string>());
        Assert.Equal(ExitCodes.Usage, (await Library("library", "template", "show", "Nope")).ExitCode);
    }

    // ── Cases 22 and 23: insert and run ─────────────────────────────────────

    [Fact]
    public async Task Case_22_insert_a_template_twice_in_two_cases_of_a_switch_and_run_the_yaml_without_the_library()
    {
        Directory.CreateDirectory(Workspace);
        await ImportTemplate("Stamp", Stamp);
        var zip = _sandbox.Zip("route.zip", Router);
        var original = PackageArchive.Read(zip);

        var a = await Library("library", "template", "instantiate", "Stamp", "--package", zip, "--into", "route/cases/a", "--param", "header=Case A");
        var b = await Library("library", "template", "instantiate", "Stamp", "--package", zip, "--into", "route/cases/b", "--param", "header=Case B");

        Assert.True(a.ExitCode == ExitCodes.Success, a.Err);
        Assert.True(b.ExitCode == ExitCodes.Success, b.Err);
        Assert.Contains("into 'route/cases/a'", a.Out);
        Assert.Contains("contexto, guardar", a.Out);
        Assert.Contains("contexto_2, guardar_2", b.Out);
        Assert.Equal(["route", "contexto", "guardar", "contexto_2", "guardar_2"], StepIds(zip));

        // Plain steps: nothing of the template is left in the YAML.
        var yaml = WorkflowOf(zip);
        Assert.DoesNotContain("${{", yaml);
        Assert.DoesNotContain("params.", yaml);

        // The package keeps its identity, its configuration and its name; the manifest records where the steps came from.
        var after = PackageArchive.Read(zip);
        Assert.Equal(original.Manifest.Id, after.Manifest.Id);
        Assert.Equal(original.Manifest.Name, after.Manifest.Name);
        Assert.Equal(original.TryGetText("config.json"), after.TryGetText("config.json"));
        Assert.Equal(2, after.Manifest.Templates!.Count);
        Assert.Equal("Stamp", after.Manifest.Templates[0]!["template"]!.GetValue<string>());
        Assert.Equal(["contexto_2", "guardar_2"], after.Manifest.Templates[1]!["stepIds"]!.AsArray().Select(n => n!.GetValue<string>()));

        // It runs with no workspace and no library (this run never passes --workspace).
        var viaA = await RunZip(zip, """{ "kind": "a" }""");
        var viaB = await RunZip(zip, """{ "kind": "b" }""");
        Assert.Equal("Case A", viaA["header"]!.GetValue<string>());
        Assert.True(viaA["saved"]!.GetValue<bool>());
        Assert.Equal("Case B", viaB["header"]!.GetValue<string>());
    }

    [Fact]
    public async Task Case_23_a_prefix_gives_every_id_the_instance_name()
    {
        Directory.CreateDirectory(Workspace);
        await ImportTemplate("Stamp", Stamp);
        var zip = _sandbox.Zip("double.zip", Yaml.Double);

        var result = await Library("library", "template", "instantiate", "Stamp", "--package", zip, "--prefix", "revisar", "--param", "header=H");

        Assert.True(result.ExitCode == ExitCodes.Success, result.Err);
        Assert.Equal(["twice", "label", "revisar_contexto", "revisar_guardar"], StepIds(zip));
        var run = await RunZip(zip, """{ "n": 2 }""");
        Assert.Equal("H", run["header"]!.GetValue<string>());
        Assert.Equal("n=4", run["label"]!.GetValue<string>());
        Assert.Contains("at the end of the root", result.Out);
    }

    [Fact]
    public async Task Without_where_the_steps_go_at_the_end_of_the_root_and_after_puts_them_next_to_a_step()
    {
        Directory.CreateDirectory(Workspace);
        await ImportTemplate("Stamp", Stamp);
        var zip = _sandbox.Zip("double.zip", Yaml.Double);

        var after = await Library("library", "template", "instantiate", "Stamp", "--package", zip, "--after", "twice", "--prefix", "mid");
        Assert.True(after.ExitCode == ExitCodes.Success, after.Err);
        Assert.Contains("after step 'twice'", after.Out);
        Assert.Equal(["twice", "mid_contexto", "mid_guardar", "label"], StepIds(zip));

        var json = await Library("library", "template", "instantiate", "Stamp", "--package", zip, "--prefix", "end", "--json");
        var summary = JsonNode.Parse(json.Out)!;
        Assert.Equal("at the end of the root", summary["destination"]!.GetValue<string>());
        Assert.Equal(["end_contexto", "end_guardar"], summary["stepIds"]!.AsArray().Select(n => n!.GetValue<string>()));
        Assert.Equal(["twice", "mid_contexto", "mid_guardar", "label", "end_contexto", "end_guardar"], StepIds(zip));

        // Defaults: the parameter's default is used when none is given (the steps at the end see what 'label' returned).
        var run = await RunZip(zip, """{ "n": 1 }""");
        Assert.Equal("none", run["header"]!.GetValue<string>());
        Assert.Equal("n=2", run["label"]!.GetValue<string>());
    }

    [Fact]
    public async Task A_new_step_goes_below_what_the_layout_already_places()
    {
        Directory.CreateDirectory(Workspace);
        var laidOut = TemplateZip("src/Stamp.zip", "Stamp", Stamp, layout: """{ "version": 1, "positions": { "contexto": { "x": 0, "y": 0 }, "guardar": { "x": 0, "y": 100 } }, "collapsed": [] }""");
        Assert.Equal(ExitCodes.Success, (await Library("library", "import", "templates", laidOut)).ExitCode);
        var contents = CliSandbox.Package("laid", Yaml.Double);
        contents.SetText("layout.json", """{ "version": 1, "positions": { "twice": { "x": 10, "y": 20 }, "label": { "x": 10, "y": 220 } }, "collapsed": [] }""");
        var zip = _sandbox.PathOf("laid.zip");
        File.WriteAllBytes(zip, PackageArchive.Write(contents));

        var result = await Library("library", "template", "instantiate", "Stamp", "--package", zip);

        Assert.True(result.ExitCode == ExitCodes.Success, result.Err);
        var layout = JsonNode.Parse(PackageArchive.Read(zip).TryGetText("layout.json")!)!["positions"]!;
        Assert.Equal(20, layout["twice"]!["y"]!.GetValue<double>());
        Assert.Equal(220, layout["label"]!["y"]!.GetValue<double>());
        Assert.True(layout["contexto"]!["y"]!.GetValue<double>() > 220);
        Assert.NotNull(layout["guardar"]);
    }

    // ── Case 24: typed parameters ───────────────────────────────────────────

    [Fact]
    public async Task Case_24_an_integer_parameter_becomes_the_integer_a_text_is_refused_and_an_absent_optional_disappears()
    {
        Directory.CreateDirectory(Workspace);
        await ImportTemplate("Timed", Timed);
        var zip = _sandbox.Zip("double.zip", Yaml.Double);
        var before = File.ReadAllBytes(zip);

        // A text where an integer goes: the Core refuses it and nothing is written.
        var asText = await Library("library", "template", "instantiate", "Timed", "--package", zip, "--params-json", """{ "n": "3000" }""");
        Assert.Equal(ExitCodes.Usage, asText.ExitCode);
        Assert.Contains("parameter 'n'", asText.Err);
        Assert.Equal(before, File.ReadAllBytes(zip));

        var missing = await Library("library", "template", "instantiate", "Timed", "--package", zip);
        Assert.Equal(ExitCodes.Usage, missing.ExitCode);
        Assert.Equal(before, File.ReadAllBytes(zip));

        var unknown = await Library("library", "template", "instantiate", "Timed", "--package", zip, "--param", "n=3000", "--param", "zzz=1");
        Assert.Equal(ExitCodes.Usage, unknown.ExitCode);
        Assert.Equal(before, File.ReadAllBytes(zip));

        // --param n=3000 is read as JSON because the schema says integer.
        var ok = await Library("library", "template", "instantiate", "Timed", "--package", zip, "--param", "n=3000");
        Assert.True(ok.ExitCode == ExitCodes.Success, ok.Err);
        var yaml = WorkflowOf(zip);
        Assert.Contains("timeoutMs: 3000", yaml);
        Assert.DoesNotContain("maxRetries", yaml);
        Assert.DoesNotContain("${{", yaml);
        Assert.True((await RunZip(zip, """{ "n": 1 }"""))["ticked"]!.GetValue<bool>());

        var both = await Library("library", "template", "instantiate", "Timed", "--package", zip, "--param", "n=4000", "--param", "m=2", "--prefix", "second");
        Assert.True(both.ExitCode == ExitCodes.Success, both.Err);
        Assert.Contains("maxRetries: 2", WorkflowOf(zip));
    }

    // ── Cases 25-27: resources and warnings ─────────────────────────────────

    [Fact]
    public async Task Cases_26_and_27_schemas_and_prompts_are_copied_reused_or_renamed_and_a_missing_role_only_warns()
    {
        Directory.CreateDirectory(Workspace);
        await ImportTemplate("Review", Review, new Dictionary<string, string> { ["reviewer_prompt"] = "Review it" }, new Dictionary<string, string> { ["Person"] = PersonSchema });
        var zip = _sandbox.Zip("double.zip", Yaml.Double);

        var first = await Library("library", "template", "instantiate", "Review", "--package", zip, "--param", "rol=ghost");
        Assert.True(first.ExitCode == ExitCodes.Success, first.Err);
        Assert.Contains("copied: schemas/Person, prompts/reviewer_prompt", first.Out);
        Assert.Contains("warning:", first.Err);
        Assert.Contains("ghost", first.Err);                                   // case 27: the role does not exist, the insertion went ahead
        var contents = PackageArchive.Read(zip);
        Assert.Equal("Review it", contents.TryGetText("prompts/reviewer_prompt.md"));
        Assert.Contains("revisar", WorkflowOf(zip));

        // Same content: reused, nothing new copied.
        var second = await Library("library", "template", "instantiate", "Review", "--package", zip, "--param", "rol=ghost");
        Assert.True(second.ExitCode == ExitCodes.Success, second.Err);
        Assert.Contains("reused: schemas/Person", second.Out);
        Assert.Contains("reused: prompts/reviewer_prompt", second.Out);
        Assert.Contains("revisar_2", second.Out);
        Assert.DoesNotContain("copied:", second.Out);

        // Another schema under the same name: the new one is copied as Person_2 and the step points to it.
        var edited = PackageArchive.Read(zip);
        edited.SetText("schemas/Person.json", """{ "type": "object", "properties": { "age": { "type": "integer" } } }""");
        PackageArchive.WriteFile(zip, edited);
        var third = await Library("library", "template", "instantiate", "Review", "--package", zip, "--param", "rol=ghost");
        Assert.True(third.ExitCode == ExitCodes.Success, third.Err);
        Assert.Contains("renamed: schemas/Person -> Person_2", third.Out);
        Assert.Contains("outputSchema: Person_2", WorkflowOf(zip));
        Assert.True(PackageArchive.Read(zip).Has("schemas/Person_2.json"));
    }

    [Fact]
    public async Task Where_errors_leave_the_package_untouched()
    {
        Directory.CreateDirectory(Workspace);
        await ImportTemplate("Stamp", Stamp);
        var zip = _sandbox.Zip("route.zip", Router);
        var before = File.ReadAllBytes(zip);

        string[][] attempts =
        [
            ["--after", "ghost"],
            ["--into", "ghost"],
            ["--into", "route"],                      // a Switch has cases and default: which one?
            ["--into", "route/cases"],                // cases are named
            ["--into", "route/cases/zzz"],
            ["--into", "route/nope/a"],
            ["--after", "route", "--into", "route/cases/a"]
        ];
        foreach (var attempt in attempts)
        {
            var result = await Library(["library", "template", "instantiate", "Stamp", "--package", zip, .. attempt]);
            Assert.True(result.ExitCode == ExitCodes.Usage, string.Join(' ', attempt) + ": " + result.Err);
            Assert.Equal(before, File.ReadAllBytes(zip));
        }

        Assert.Equal(ExitCodes.Usage, (await Library("library", "template", "instantiate", "Nope", "--package", zip)).ExitCode);
        Assert.Equal(ExitCodes.Usage, (await Library("library", "template", "instantiate", "Stamp", "--package", _sandbox.PathOf("missing.zip"))).ExitCode);
        Assert.Equal(ExitCodes.Usage, (await Library("library", "template", "instantiate", "Stamp")).ExitCode);
        Assert.Equal(ExitCodes.Usage, (await Library("library", "template", "instantiate", "Stamp", "--package", zip, "--prefix", "9bad")).ExitCode);
        Assert.Equal(ExitCodes.Usage, (await Library("library", "template", "instantiate", "Stamp", "--package", zip, "--param", "header")).ExitCode);
        Assert.Equal(ExitCodes.Usage, (await Library("library", "template", "instantiate", "Stamp", "--package", zip, "--param", "header=a", "--param", "header=b")).ExitCode);
        Assert.Equal(before, File.ReadAllBytes(zip));
    }

    // ── Configurations ──────────────────────────────────────────────────────

    private static string Config(string provider, string baseUrl, string apiKey = "${KEY}", string role = "default")
        => $$"""{ "Providers": { "{{provider}}": { "ServiceType": "openai", "BaseUrl": "{{baseUrl}}", "ApiKey": "{{apiKey}}" } }, "Profiles": { "{{role}}": { "Provider": "{{provider}}", "Model": "m" } }, "DefaultProfile": "{{role}}" }""";

    private static JsonNode ConfigOf(string zip) => JsonNode.Parse(PackageArchive.Read(zip).TryGetText("config.json")!)!;

    [Fact]
    public async Task Config_save_takes_the_package_name_by_default_and_refuses_to_overwrite()
    {
        Directory.CreateDirectory(Workspace);
        var zip = _sandbox.Zip("shop.zip", Yaml.Double, Config("p", "http://127.0.0.1:9"));

        var saved = await Library("library", "config", "save", "--from", zip, "--description", "Shop setup");
        Assert.True(saved.ExitCode == ExitCodes.Success, saved.Err);
        Assert.Contains("library/configs/shop.zip", saved.Err);
        var item = JsonNode.Parse((await Library("library", "list", "configs", "--json")).Out)!.AsArray().Single()!;
        Assert.Equal("shop", item["name"]!.GetValue<string>());
        Assert.Equal("Shop setup", item["description"]!.GetValue<string>());
        Assert.True(JsonNode.DeepEquals(ConfigOf(zip), ConfigOf(Path.Combine(Workspace, "library", "configs", "shop.zip"))));

        var again = await Library("library", "config", "save", "--from", zip);
        Assert.Equal(ExitCodes.Usage, again.ExitCode);
        Assert.Equal(ExitCodes.Success, (await Library("library", "config", "save", "--from", zip, "--overwrite")).ExitCode);
        Assert.Equal(ExitCodes.Success, (await Library("library", "config", "save", "named", "--from", zip)).ExitCode);
        Assert.Contains("named", (await Library("library", "list", "configs")).Out);

        Assert.Equal(ExitCodes.Usage, (await Library("library", "config", "save")).ExitCode);
        Assert.Equal(ExitCodes.Usage, (await Library("library", "config", "save", "x", "--from", _sandbox.PathOf("nope.zip"))).ExitCode);
        Assert.Equal(ExitCodes.Usage, (await Library("library", "config", "save", "x", "--from", zip, "--empty")).ExitCode);
    }

    [Fact]
    public async Task Config_save_with_strip_keeps_no_key_and_lists_the_variables_and_export_strip_does_the_same()
    {
        Directory.CreateDirectory(Workspace);
        const string secret = "sk-library-SECRET-000111";
        var zip = _sandbox.Zip("shop.zip", Yaml.Double, Config("p", "http://127.0.0.1:9", secret));
        var key = _sandbox.Write("key.txt", "a library password");
        var rekey = await Cli("package", "rekey", zip, "--from-v1", "--key-file", key);
        Assert.Equal(ExitCodes.Success, rekey.ExitCode);

        var kept = await Library("library", "config", "save", "kept", "--from", zip);
        Assert.Equal(ExitCodes.Success, kept.ExitCode);
        Assert.Contains("with its encrypted keys", kept.Err);
        Assert.Contains("enc:v2:", PackageArchive.Read(Path.Combine(Workspace, "library", "configs", "kept.zip")).TryGetText("config.json"));

        var stripped = await Library("library", "config", "save", "clean", "--from", zip, "--strip");
        Assert.Equal(ExitCodes.Success, stripped.ExitCode);
        Assert.Equal("WD_P_APIKEY", stripped.Out.Trim());
        var text = PackageArchive.Read(Path.Combine(Workspace, "library", "configs", "clean.zip")).TryGetText("config.json")!;
        Assert.DoesNotContain("enc:", text);
        Assert.DoesNotContain("Secrets", text);
        Assert.Contains("${WD_P_APIKEY}", text);

        var exported = await Library("library", "export", "configs", "kept", "-o", _sandbox.PathOf("kept-clean.zip"), "--strip");
        Assert.Equal(ExitCodes.Success, exported.ExitCode);
        Assert.Equal("WD_P_APIKEY", exported.Out.Trim());
        Assert.DoesNotContain("enc:", PackageArchive.Read(_sandbox.PathOf("kept-clean.zip")).TryGetText("config.json"));

        foreach (var output in new[] { rekey.Out + rekey.Err, kept.Out + kept.Err, stripped.Out + stripped.Err, exported.Out + exported.Err })
        {
            Assert.DoesNotContain(secret, output);
            Assert.DoesNotContain("a library password", output);
            Assert.DoesNotContain("enc:v2:", output);
        }
    }

    [Fact]
    public async Task Config_apply_replace_makes_the_package_configuration_the_librarys_and_leaves_the_rest()
    {
        Directory.CreateDirectory(Workspace);
        var source = _sandbox.Zip("source.zip", Yaml.Double, Config("lib", "http://lib.test/v1", role: "writers"));
        Assert.Equal(ExitCodes.Success, (await Library("library", "config", "save", "base", "--from", source)).ExitCode);
        var target = _sandbox.Zip("target.zip", Yaml.Double, Config("mine", "http://mine.test/v1"), Yaml.Schemas);
        var before = PackageArchive.Read(target);

        var result = await Library("library", "config", "apply", "base", "--package", target);

        Assert.True(result.ExitCode == ExitCodes.Success, result.Err);
        Assert.Contains("applied configuration 'base'", result.Out);
        var after = PackageArchive.Read(target);
        Assert.True(JsonNode.DeepEquals(ConfigOf(source), ConfigOf(target)));
        Assert.Equal(before.TryGetText("workflow.yaml"), after.TryGetText("workflow.yaml"));
        Assert.Equal(before.TryGetText("schemas/Approval.json"), after.TryGetText("schemas/Approval.json"));
        Assert.Equal(before.Manifest.Id, after.Manifest.Id);

        // Applying it again changes nothing.
        var bytes = File.ReadAllBytes(target);
        Assert.Equal(ExitCodes.Success, (await Library("library", "config", "apply", "base", "--package", target)).ExitCode);
        Assert.Equal(bytes, File.ReadAllBytes(target));
    }

    [Fact]
    public async Task Config_apply_merge_adds_what_is_missing_and_keeps_the_packages_own_on_a_conflict()
    {
        Directory.CreateDirectory(Workspace);
        var library = _sandbox.Zip("library.zip", Yaml.Double, Config("shared", "http://library.test/v1", role: "lib-role"));
        Assert.Equal(ExitCodes.Success, (await Library("library", "config", "save", "base", "--from", library)).ExitCode);
        var target = _sandbox.Zip("target.zip", Yaml.Double, Config("shared", "http://package.test/v1", role: "own-role"));

        var result = await Library("library", "config", "apply", "base", "--package", target, "--mode", "merge");

        Assert.True(result.ExitCode == ExitCodes.Success, result.Err);
        Assert.Contains("kept the package's provider 'shared'", result.Out);
        var merged = ConfigOf(target);
        Assert.Equal("http://package.test/v1", merged["Providers"]!["shared"]!["BaseUrl"]!.GetValue<string>());
        Assert.NotNull(merged["Profiles"]!["own-role"]);
        Assert.NotNull(merged["Profiles"]!["lib-role"]);

        Assert.Equal(ExitCodes.Usage, (await Library("library", "config", "apply", "base", "--package", target, "--mode", "union")).ExitCode);
        Assert.Equal(ExitCodes.Usage, (await Library("library", "config", "apply", "nope", "--package", target)).ExitCode);
        Assert.Equal(ExitCodes.Usage, (await Library("library", "config", "apply", "base")).ExitCode);
    }

    [Fact]
    public async Task Config_apply_copies_encrypted_keys_that_still_open_with_the_same_password_and_never_prints_them()
    {
        Directory.CreateDirectory(Workspace);
        const string secret = "sk-portable-SECRET-424242";
        const string password = "the shared password";
        var key = _sandbox.Write("key.txt", password);
        const string llm = """
            name: greet
            steps:
              - id: greet
                type: LlmStep
                userPrompt: hello
                useConversationHistory: false
            """;
        var source = _sandbox.Zip("source.zip", llm, Config("p", "http://127.0.0.1:9", secret));
        Assert.Equal(ExitCodes.Success, (await Cli("package", "rekey", source, "--from-v1", "--key-file", key)).ExitCode);
        Assert.Equal(ExitCodes.Success, (await Library("library", "config", "save", "base", "--from", source)).ExitCode);
        var target = _sandbox.Zip("target.zip", llm, Config("q", "http://127.0.0.1:9", "${Q_KEY}"));

        // Applied without the password: the encrypted value travels as it is.
        var withoutKey = await Library("library", "config", "apply", "base", "--package", target);
        Assert.True(withoutKey.ExitCode == ExitCodes.Success, withoutKey.Err);
        Assert.StartsWith("enc:v2:", ConfigOf(target)["Providers"]!["p"]!["ApiKey"]!.GetValue<string>());

        // And with the password, the package opens it (validate decrypts the keys of a workflow with an LLM step).
        var validate = await Cli("validate", target, "--key-file", key);
        Assert.True(validate.ExitCode == ExitCodes.Success, validate.Err);
        var locked = await Cli("validate", target);
        Assert.Equal(ExitCodes.Usage, locked.ExitCode);

        // Applying with the password resets the package's salt on save and still opens.
        var withKey = await Library("library", "config", "apply", "base", "--package", target, "--key-file", key);
        Assert.True(withKey.ExitCode == ExitCodes.Success, withKey.Err);
        Assert.Equal(ExitCodes.Success, (await Cli("validate", target, "--key-file", key)).ExitCode);

        foreach (var output in new[] { withoutKey.Out + withoutKey.Err, validate.Out + validate.Err, locked.Out + locked.Err, withKey.Out + withKey.Err })
        {
            Assert.DoesNotContain(secret, output);
            Assert.DoesNotContain(password, output);
            Assert.DoesNotContain("enc:v2:", output);
        }
    }

    [Fact]
    public async Task Config_import_takes_the_configuration_of_another_package_zip_without_the_library_and_never_prints_keys()
    {
        Directory.CreateDirectory(Workspace);
        const string secret = "sk-import-SECRET-777";
        var source = _sandbox.Zip("source.zip", Yaml.Double, Config("shared", "http://source.test/v1", secret, role: "src-role"));
        var target = _sandbox.Zip("target.zip", Yaml.Double, Config("shared", "http://package.test/v1", role: "own-role"));

        var merged = await Library("library", "config", "import", "--source", source, "--package", target);

        Assert.True(merged.ExitCode == ExitCodes.Success, merged.Err);
        Assert.Contains("kept the package's provider 'shared'", merged.Out);
        var config = ConfigOf(target);
        Assert.Equal("http://package.test/v1", config["Providers"]!["shared"]!["BaseUrl"]!.GetValue<string>());
        Assert.NotNull(config["Profiles"]!["own-role"]);
        Assert.NotNull(config["Profiles"]!["src-role"]);

        var replaced = await Library("library", "config", "import", "--source", source, "--package", target, "--mode", "replace");
        Assert.True(replaced.ExitCode == ExitCodes.Success, replaced.Err);
        Assert.Equal("http://source.test/v1", ConfigOf(target)["Providers"]!["shared"]!["BaseUrl"]!.GetValue<string>());

        Assert.Equal(ExitCodes.Usage, (await Library("library", "config", "import", "--package", target)).ExitCode);
        Assert.Equal(ExitCodes.Usage, (await Library("library", "config", "import", "--source", target, "--package", target)).ExitCode);
        Assert.Equal(ExitCodes.Usage, (await Library("library", "config", "import", "--source", source, "--package", target, "--mode", "union")).ExitCode);

        foreach (var output in new[] { merged.Out + merged.Err, replaced.Out + replaced.Err })
        {
            Assert.DoesNotContain(secret, output);
        }
    }

    [Fact]
    public async Task Config_import_with_sections_takes_only_those_and_can_list_what_the_source_has()
    {
        Directory.CreateDirectory(Workspace);
        var source = _sandbox.Zip("sections-source.zip", Yaml.Double, Config("src", "http://source.test/v1", role: "src-role"));
        var target = _sandbox.Zip("sections-target.zip", Yaml.Double, Config("own", "http://package.test/v1", role: "own-role"));

        var listed = await Library("library", "config", "import", "--source", source, "--list-sections");
        Assert.True(listed.ExitCode == ExitCodes.Success, listed.Err);
        Assert.Contains("providers\t1\tsrc", listed.Out);
        Assert.Contains("profiles\t1\tsrc-role", listed.Out);
        Assert.DoesNotContain("own", listed.Out);

        var imported = await Library("library", "config", "import", "--source", source, "--package", target, "--sections", "providers");
        Assert.True(imported.ExitCode == ExitCodes.Success, imported.Err);
        var config = ConfigOf(target);
        Assert.NotNull(config["Providers"]!["src"]);
        Assert.NotNull(config["Providers"]!["own"]);
        Assert.Null(config["Profiles"]!["src-role"]);

        var roles = await Library("library", "config", "import", "--source", source, "--package", target, "--sections", "roles");
        Assert.True(roles.ExitCode == ExitCodes.Success, roles.Err);
        Assert.NotNull(ConfigOf(target)["Profiles"]!["src-role"]);

        Assert.Equal(ExitCodes.Usage, (await Library("library", "config", "import", "--source", source, "--package", target, "--sections", "secrets")).ExitCode);
        Assert.Equal(ExitCodes.Usage, (await Library("library", "config", "import", "--source", source, "--package", target, "--sections", ",")).ExitCode);
    }

    [Fact]
    public async Task The_cli_reads_the_nuget_sources_and_cache_of_the_user_settings_and_skips_disabled_ones()
    {
        var feed = _sandbox.PathOf("feed");
        var cache = _sandbox.PathOf("cache");
        var settings = _sandbox.Write("settings.json", $$"""
            { "nuget": { "cacheDirectory": {{System.Text.Json.JsonSerializer.Serialize(cache)}},
              "sources": [ { "name": "on", "source": {{System.Text.Json.JsonSerializer.Serialize(feed)}}, "enabled": true },
                           { "name": "off", "source": "https://off.example/index.json", "enabled": false } ] } }
            """);
        Directory.CreateDirectory(Workspace);
        CliSettings.PathOverride.Value = settings;
        try
        {
            await using var host = CliHost.Open(Workspace, _sandbox.Data);
            var options = host.Services.GetRequiredService<WorkflowDesigner.Core.WorkflowDesignerOptions>();
            Assert.Equal([feed], options.NuGetSources);
            Assert.Equal(Path.GetFullPath(cache), options.NuGetCacheDirectory);
            await using var explicitCache = CliHost.Open(Workspace, _sandbox.Data, nugetCache: _sandbox.PathOf("other"));
            Assert.Equal(Path.GetFullPath(_sandbox.PathOf("other")), explicitCache.Services.GetRequiredService<WorkflowDesigner.Core.WorkflowDesignerOptions>().NuGetCacheDirectory);
        }
        finally
        {
            CliSettings.PathOverride.Value = null;
        }
    }

    // ── Usage ───────────────────────────────────────────────────────────────

    [Fact]
    public async Task Misuse_exits_2()
    {
        Directory.CreateDirectory(Workspace);

        Assert.Equal(ExitCodes.Usage, (await Cli("library")).ExitCode);
        Assert.Equal(ExitCodes.Usage, (await Cli("library", "list")).ExitCode);                                 // no --workspace
        Assert.Equal(ExitCodes.Usage, (await Library("library", "fly")).ExitCode);
        Assert.Equal(ExitCodes.Usage, (await Library("library", "template")).ExitCode);
        Assert.Equal(ExitCodes.Usage, (await Library("library", "template", "fly", "x")).ExitCode);
        Assert.Equal(ExitCodes.Usage, (await Library("library", "config", "fly")).ExitCode);
        Assert.Equal(ExitCodes.Usage, (await Library("library", "list", "--param", "a=b")).ExitCode);           // an option of another action
        Assert.Equal(ExitCodes.Usage, (await Library("library", "list", "gadgets")).ExitCode);
        Assert.Equal(ExitCodes.Usage, (await Cli("library", "list", "--workspace", _sandbox.PathOf("nowhere"))).ExitCode);
        Assert.Equal(ExitCodes.Success, (await Cli("library", "--help")).ExitCode);
    }
}
