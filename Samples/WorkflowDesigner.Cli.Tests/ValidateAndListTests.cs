using System.Text.Json.Nodes;

namespace WorkflowDesigner.Cli.Tests;

public sealed class ValidateAndListTests : IDisposable
{
    private readonly CliSandbox _sandbox = new();

    public void Dispose() => _sandbox.Dispose();

    private const string DependsYaml = "name: x\nsteps:\n  - id: a\n    type: ScriptStep\n    script: return 1;\n  - id: b\n    type: ScriptStep\n    dependsOn: [a]\n    script: return 2;\n";

    [Fact]
    public async Task Validate_a_good_package_exits_0()
    {
        var zip = _sandbox.Zip("good.zip", Yaml.Double);
        var result = await CliSandbox.InvokeAsync(["validate", zip]);
        Assert.Equal(ExitCodes.Success, result.ExitCode);
        Assert.Contains("valid", result.Out);
        Assert.Equal(string.Empty, result.Err);
    }

    [Fact]
    public async Task Validate_a_folder_dumped_by_unpack_and_a_loose_yaml()
    {
        var zip = _sandbox.Zip("good.zip", Yaml.Double);
        var folder = _sandbox.PathOf("dump");
        await CliSandbox.InvokeAsync(["package", "unpack", zip, "-o", folder]);

        foreach (var empty in new[] { "schemas", "prompts" })
        {
            if (Directory.Exists(Path.Combine(folder, empty)))
            {
                Directory.Delete(Path.Combine(folder, empty), recursive: true);
            }
        }

        var before = Directory.GetFileSystemEntries(folder, "*", SearchOption.AllDirectories).Order().ToArray();
        Assert.Equal(ExitCodes.Success, (await CliSandbox.InvokeAsync(["validate", folder])).ExitCode);
        Assert.Equal(ExitCodes.Success, (await CliSandbox.InvokeAsync(["validate", Path.Combine(folder, "workflow.yaml")])).ExitCode);

        // The Core makes empty schemas/ and prompts/ when it opens a folder: it gets a copy, so the user's folder stays as it was.
        Assert.Equal(before, Directory.GetFileSystemEntries(folder, "*", SearchOption.AllDirectories).Order().ToArray());
    }

    [Fact]
    public async Task Validate_prints_dependsOn_warnings_to_stderr_without_changing_the_exit_code()
    {
        var zip = _sandbox.Zip("deps.zip", DependsYaml);
        var result = await CliSandbox.InvokeAsync(["validate", zip]);
        Assert.Equal(ExitCodes.Success, result.ExitCode);
        Assert.Contains("deps.zip!workflow.yaml: warning: dependsOn puede reordenar la ejecución", result.Err);
        Assert.Contains("[step 'b']", result.Err);
        Assert.Contains("valid", result.Out);
    }

    [Fact]
    public async Task Validate_warns_about_schemas_and_prompts_nothing_uses()
    {
        var zip = _sandbox.Zip("orphans.zip", Yaml.Double, schemas: Yaml.Schemas, prompts: new Dictionary<string, string> { ["unused"] = "hello" });
        var result = await CliSandbox.InvokeAsync(["validate", zip]);
        Assert.Equal(ExitCodes.Success, result.ExitCode);
        Assert.Contains("Approval", result.Err);
        Assert.Contains("unused", result.Err);
    }

    [Fact]
    public async Task Validate_reports_the_error_with_line_and_column_and_exits_1()
    {
        var zip = _sandbox.Zip("broken.zip", Yaml.UnknownType);
        var result = await CliSandbox.InvokeAsync(["validate", zip]);
        Assert.Equal(ExitCodes.ValidationFailed, result.ExitCode);
        Assert.Matches(@"broken\.zip!workflow\.yaml:\d+(:\d+)?: error: .*NoSuchStep", result.Err.Replace("\r", ""));
        Assert.Contains("[step 'bad']", result.Err);
        Assert.Contains("1 error(s).", result.Err);
        Assert.Equal(string.Empty, result.Out);
    }

    [Fact]
    public async Task Validate_a_loose_yaml_reports_syntax_errors_with_their_position()
    {
        var file = _sandbox.Write("syntax.yaml", "name: x\nsteps:\n  - id: a\n    type: [ScriptStep\n");
        var result = await CliSandbox.InvokeAsync(["validate", file]);
        Assert.Equal(ExitCodes.ValidationFailed, result.ExitCode);
        Assert.Matches(@"syntax\.yaml:\d+:\d+: error:", result.Err);
    }

    [Fact]
    public async Task Validate_a_loose_yaml_reports_a_step_without_id_at_its_line()
    {
        var file = _sandbox.Write("noid.yaml", "name: x\nsteps:\n  - type: ScriptStep\n    script: return 1;\n");
        var result = await CliSandbox.InvokeAsync(["validate", file]);
        Assert.Equal(ExitCodes.ValidationFailed, result.ExitCode);
        Assert.Matches(@"noid\.yaml:3", result.Err);
    }

    [Fact]
    public async Task Validate_uses_the_schemas_and_profiles_of_the_package()
    {
        var missing = _sandbox.Zip("missing.zip", Yaml.MissingSchema);
        var bad = await CliSandbox.InvokeAsync(["validate", missing]);
        Assert.Equal(ExitCodes.ValidationFailed, bad.ExitCode);
        Assert.Contains("nope", bad.Err);

        const string config = """
            { "Providers": { "p": { "ServiceType": "openai", "BaseUrl": "http://localhost:1", "ApiKey": "${SOME_KEY}" } },
              "Profiles": { "default": { "Provider": "p", "Model": "m" } }, "DefaultProfile": "default" }
            """;
        var known = _sandbox.Zip("known.zip", Yaml.MissingSchema.Replace("nope", "known"), config,
            new Dictionary<string, string> { ["known"] = """{ "type": "object" }""" });
        var ok = await CliSandbox.InvokeAsync(["validate", known]);
        Assert.True(ok.ExitCode == ExitCodes.Success, ok.Err);
    }

    [Fact]
    public async Task Validate_holds_a_provider_to_the_schema_of_its_service_and_takes_ProfileDefaults()
    {
        var schemas = new Dictionary<string, string> { ["known"] = """{ "type": "object" }""" };
        var yaml = Yaml.MissingSchema.Replace("nope", "known");

        // claude-code needs no BaseUrl and no ApiKey; ProfileDefaults is a section of the LLM configuration, not an unknown one.
        const string config = """
            { "Providers": { "code": { "ServiceType": "claude-code" } },
              "Profiles": { "default": { "Provider": "code", "Model": "sonnet" } }, "DefaultProfile": "default",
              "ProfileDefaults": { "Inference": { "MaxTokens": 4000, "Options": { "Effort": "high" } } } }
            """;
        var ok = await CliSandbox.InvokeAsync(["validate", _sandbox.Zip("code.zip", yaml, config, schemas)]);
        Assert.True(ok.ExitCode == ExitCodes.Success, ok.Err);
        Assert.DoesNotContain("ProfileDefaults", ok.Err);

        // openrouter has no default BaseUrl: the error names the provider and the property.
        var router = await CliSandbox.InvokeAsync(["validate", _sandbox.Zip("router.zip", yaml, config.Replace("claude-code", "openrouter"), schemas)]);
        Assert.Equal(ExitCodes.ValidationFailed, router.ExitCode);
        Assert.Contains("Provider 'code' has no BaseUrl (required by service type 'openrouter').", router.Err);

        var defaults = await CliSandbox.InvokeAsync(["validate", _sandbox.Zip("defaults.zip", yaml, config.Replace("4000", "true"), schemas)]);
        Assert.Equal(ExitCodes.ValidationFailed, defaults.ExitCode);
        Assert.Contains("ProfileDefaults.Inference.MaxTokens must be a whole number.", defaults.Err);
    }

    [Fact]
    public async Task Validate_with_a_loose_yaml_takes_config_schemas_and_prompts()
    {
        _sandbox.Write("schemas/known.json", """{ "type": "object" }""");
        var config = _sandbox.Write("config.json", CliSandbox.ProviderConfig("${SOME_KEY}", "http://localhost:1"));
        var file = _sandbox.Write("schema.yaml", Yaml.MissingSchema.Replace("nope", "known"));

        var without = await CliSandbox.InvokeAsync(["validate", file]);
        Assert.Equal(ExitCodes.ValidationFailed, without.ExitCode);

        var with = await CliSandbox.InvokeAsync(["validate", file, "--config", config, "--schemas", _sandbox.PathOf("schemas")]);
        Assert.True(with.ExitCode == ExitCodes.Success, with.Err);
    }

    [Fact]
    public async Task Validate_a_zip_that_breaks_the_container_rules_exits_2_and_says_which_entry()
    {
        var zip = _sandbox.Zip("evil.zip", Yaml.Double);
        using (var archive = System.IO.Compression.ZipFile.Open(zip, System.IO.Compression.ZipArchiveMode.Update))
        {
            using var writer = new StreamWriter(archive.CreateEntry("scripts/x.exe").Open());
            writer.Write("evil();");
        }

        var result = await CliSandbox.InvokeAsync(["validate", zip]);

        Assert.Equal(ExitCodes.Usage, result.ExitCode);
        Assert.Contains("package rejected", result.Err);
        Assert.Contains("scripts/x.exe", result.Err);
        Assert.Equal(string.Empty, result.Out);
    }

    [Fact]
    public async Task Validate_a_zip_without_manifest_suggests_migrate()
    {
        Directory.CreateDirectory(_sandbox.Root);
        var zip = _sandbox.PathOf("loose.zip");
        using (var archive = System.IO.Compression.ZipFile.Open(zip, System.IO.Compression.ZipArchiveMode.Create))
        {
            using var writer = new StreamWriter(archive.CreateEntry("old.yaml").Open());
            writer.Write(Yaml.Double);
        }

        var result = await CliSandbox.InvokeAsync(["validate", zip]);

        Assert.Equal(ExitCodes.Usage, result.ExitCode);
        Assert.Contains("migrate", result.Err);
    }

    [Fact]
    public async Task Validate_usage_errors_exit_2_and_create_nothing()
    {
        Assert.Equal(ExitCodes.Usage, (await CliSandbox.InvokeAsync(["validate"])).ExitCode);
        Assert.Equal(ExitCodes.Usage, (await CliSandbox.InvokeAsync(["validate", "a.zip", "b.zip"])).ExitCode);

        var missingFile = await CliSandbox.InvokeAsync(["validate", _sandbox.PathOf("nope.zip")]);
        Assert.Equal(ExitCodes.Usage, missingFile.ExitCode);
        Assert.Contains("does not exist", missingFile.Err);

        var zip = _sandbox.Zip("ok.zip", Yaml.Double);
        Assert.Equal(ExitCodes.Usage, (await CliSandbox.InvokeAsync(["validate", zip, "--config", "x.json"])).ExitCode);
        Assert.Equal(ExitCodes.Usage, (await CliSandbox.InvokeAsync(["validate", zip, "--key-file"])).ExitCode);
    }

    [Fact]
    public async Task Validate_leaves_no_folders_next_to_the_package_or_in_the_cwd()
    {
        var cwdFolders = Directory.GetDirectories(Directory.GetCurrentDirectory()).Select(Path.GetFileName).Order().ToArray();
        var zip = _sandbox.Zip("alone/x.zip", Yaml.Double);

        await CliSandbox.InvokeAsync(["validate", zip]);

        Assert.Equal(new[] { "x.zip" }, Directory.GetFileSystemEntries(_sandbox.PathOf("alone")).Select(p => Path.GetFileName(p)!).ToArray());
        Assert.Equal(cwdFolders, Directory.GetDirectories(Directory.GetCurrentDirectory()).Select(Path.GetFileName).Order().ToArray());
    }

    // ── list-steps ───────────────────────────────────────────────────────────

    [Fact]
    public async Task List_steps_text_shows_tags_categories_and_containers()
    {
        var result = await CliSandbox.InvokeAsync(["list-steps"]);
        Assert.Equal(ExitCodes.Success, result.ExitCode);
        Assert.Matches(@"ScriptStep\s+\[script\]", result.Out);
        Assert.Matches(@"LlmStep\s+\[llm\]", result.Out);
        Assert.Contains("container 'branches' (list, parallel)", result.Out);
        Assert.Contains("container 'cases' (map)", result.Out);
    }

    [Fact]
    public async Task List_steps_json_is_an_array_with_description_and_containers()
    {
        var result = await CliSandbox.InvokeAsync(["list-steps", "--json"]);
        Assert.Equal(ExitCodes.Success, result.ExitCode);

        var steps = JsonNode.Parse(result.Out)!.AsArray();
        var tags = steps.Select(s => s!["tag"]!.GetValue<string>()).ToList();
        Assert.Contains("ScriptStep", tags);
        Assert.Contains("ParallelStep", tags);

        var parallel = steps.Single(s => s!["tag"]!.GetValue<string>() == "ParallelStep")!;
        Assert.Equal("branches", parallel["containers"]![0]!["name"]!.GetValue<string>());
        Assert.Equal("parallel", parallel["containers"]![0]!["execution"]!.GetValue<string>());
        Assert.Equal("script", steps.Single(s => s!["tag"]!.GetValue<string>() == "ScriptStep")!["category"]!.GetValue<string>());
        Assert.All(steps, s => Assert.NotNull(s!["description"]));
    }

    [Fact]
    public async Task List_steps_rejects_arguments()
    {
        Assert.Equal(ExitCodes.Usage, (await CliSandbox.InvokeAsync(["list-steps", "extra"])).ExitCode);
        Assert.Equal(ExitCodes.Usage, (await CliSandbox.InvokeAsync(["list-steps", "--nope"])).ExitCode);
    }

    // ── hooks ────────────────────────────────────────────────────────────────

    [Fact]
    public async Task List_steps_shows_the_hook_slots_of_each_step()
    {
        var text = await CliSandbox.InvokeAsync(["list-steps"]);
        var json = await CliSandbox.InvokeAsync(["list-steps", "--json"]);

        Assert.Matches(@"hook slots: .*postProcess", text.Out);
        var script = JsonNode.Parse(json.Out)!.AsArray().Single(s => s!["tag"]!.GetValue<string>() == "ScriptStep")!;
        Assert.Contains("onFinalize", script["hookSlots"]!.AsArray().Select(h => h!["name"]!.GetValue<string>()));
        var llm = JsonNode.Parse(json.Out)!.AsArray().Single(s => s!["tag"]!.GetValue<string>() == "LlmStep")!;
        Assert.Contains("onToolLimit", llm["hookSlots"]!.AsArray().Select(h => h!["name"]!.GetValue<string>()));
    }

    [Fact]
    public async Task List_hooks_says_when_nothing_is_registered_and_rejects_arguments()
    {
        var text = await CliSandbox.InvokeAsync(["list-hooks"]);
        var json = await CliSandbox.InvokeAsync(["list-hooks", "--json"]);

        Assert.Equal(ExitCodes.Success, text.ExitCode);
        Assert.Contains("No hooks or validators are registered", text.Out);
        Assert.Empty(JsonNode.Parse(json.Out)!.AsArray());
        Assert.Equal(ExitCodes.Usage, (await CliSandbox.InvokeAsync(["list-hooks", "extra"])).ExitCode);
    }

    [Fact]
    public async Task Validate_reports_an_unknown_hook_name_with_its_step_and_exits_1()
    {
        var zip = _sandbox.Zip("hooked.zip", "name: x\nsteps:\n  - id: a\n    type: ScriptStep\n    validators: [Nope.Check]\n    script: return 1;\n");
        var result = await CliSandbox.InvokeAsync(["validate", zip]);

        Assert.Equal(ExitCodes.ValidationFailed, result.ExitCode);
        Assert.Contains("'Nope.Check' is not a registered step validator", result.Err);
        Assert.Contains("[step 'a']", result.Err);
    }

    [Fact]
    public async Task Validate_warns_about_a_validator_on_a_script_with_retries()
    {
        // Unknown validator name: the warning is still emitted next to the error.
        var zip = _sandbox.Zip("retries.zip", "name: x\nsteps:\n  - id: a\n    type: ScriptStep\n    maxRetries: 3\n    validators: [Nope.Check]\n    script: return 1;\n");
        var result = await CliSandbox.InvokeAsync(["validate", zip]);

        Assert.Contains("maxRetries: 1", result.Err);
    }
}
