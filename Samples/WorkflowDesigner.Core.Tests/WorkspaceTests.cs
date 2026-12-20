using System.Text.Json.Nodes;
using WorkflowDesigner.Core.Workspace;

namespace WorkflowDesigner.Core.Tests;

public sealed class WorkspaceTests : IAsyncLifetime
{
    private readonly TestWorkspace _ws = new();

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync() => await _ws.DisposeAsync();

    [Theory]
    [InlineData("")]
    [InlineData(".")]
    [InlineData("..")]
    [InlineData("../escape")]
    [InlineData("..\\escape")]
    [InlineData("a/b")]
    [InlineData("a\\b")]
    [InlineData("C:\\Windows\\win")]
    [InlineData("/etc/passwd")]
    [InlineData("a..b")]
    [InlineData("trailing.")]
    [InlineData("with space")]
    [InlineData("colon:stream")]
    [InlineData("CON")]
    [InlineData("con")]
    [InlineData("NUL.txt")]
    [InlineData("com1")]
    [InlineData("LPT9.backup")]
    [InlineData("ñandú")]
    [InlineData("star*")]
    public void Rejects_names_that_are_not_plain_file_names(string name)
    {
        Assert.False(WorkspaceStore.IsValidName(name));
        Assert.Throws<InvalidWorkspaceNameException>(() => _ws.Store.ReadPrompt(name));
        Assert.Throws<InvalidWorkspaceNameException>(() => _ws.Store.SavePrompt(name, "x"));
        Assert.Throws<InvalidWorkspaceNameException>(() => _ws.Store.DeleteSchema(name));
        Assert.DoesNotContain(Directory.GetFiles(Path.GetDirectoryName(_ws.Store.Root)!, "*", SearchOption.TopDirectoryOnly),
            f => Path.GetFileName(f).Contains("escape", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("invoice")]
    [InlineData("invoice-v2.final")]
    [InlineData("a_b.c-d")]
    [InlineData("CONSOLE")]
    [InlineData("com10")]
    public void Accepts_plain_names(string name)
    {
        Assert.True(WorkspaceStore.IsValidName(name));
        string path = WorkspaceStore.ResolvePath(_ws.Store.PromptsDirectory, name, ".md");
        Assert.Equal(_ws.Store.PromptsDirectory, Path.GetDirectoryName(path));
    }

    [Fact]
    public void A_layout_without_viewport_is_saved_and_read_without_one()
    {
        _ws.Store.SaveWorkflow("name: fresh\nsteps: []\n", new WorkflowLayout());

        Assert.Null(_ws.Store.ReadLayout()!.Viewport);
        Assert.DoesNotContain("viewport", File.ReadAllText(_ws.Store.LayoutPath));
    }

    [Fact]
    public void The_layout_direction_is_saved_and_read_back_and_left_out_when_absent()
    {
        _ws.Store.SaveWorkflow("name: dir\nsteps: []\n", new WorkflowLayout { Direction = "LR" });
        Assert.Equal("LR", _ws.Store.ReadLayout()!.Direction);
        Assert.Contains("\"direction\":", File.ReadAllText(_ws.Store.LayoutPath).Replace(" ", ""));

        _ws.Store.SaveWorkflow("name: dir\nsteps: []\n", new WorkflowLayout());
        Assert.Null(_ws.Store.ReadLayout()!.Direction);
        Assert.DoesNotContain("direction", File.ReadAllText(_ws.Store.LayoutPath));
    }

    [Fact]
    public void The_workflow_and_its_layout_are_saved_and_read_back()
    {
        WorkflowLayout layout = new()
        {
            Positions = new() { ["a"] = new LayoutPoint(10, 20.5) },
            Viewport = new LayoutViewport(1, 2, 0.75),
            Collapsed = ["a"]
        };

        _ws.Store.SaveWorkflow("name: flow\nsteps: []\n", layout);

        Assert.Equal("name: flow\nsteps: []\n", _ws.Store.ReadWorkflow());
        WorkflowLayout back = _ws.Store.ReadLayout()!;
        Assert.Equal(20.5, back.Positions["a"].Y);
        Assert.Equal(0.75, back.Viewport!.Zoom);
        Assert.Contains("\"positions\"", File.ReadAllText(_ws.Store.LayoutPath));
        Assert.Empty(Directory.GetFiles(_ws.Store.Root, "*.tmp"));

        // A save without a layout keeps the one there is.
        _ws.Store.SaveWorkflow("name: flow2\nsteps: []\n");
        Assert.Equal("name: flow2\nsteps: []\n", _ws.Store.ReadWorkflow());
        Assert.NotNull(_ws.Store.ReadLayout());
    }

    [Fact]
    public async Task A_read_only_store_refuses_every_write()
    {
        WorkspaceStore readOnly = new(Path.Combine(_ws.Root, "ro"), readOnly: true);

        Assert.Throws<WorkflowDesigner.Core.Packages.PackageReadOnlyException>(() => readOnly.SaveWorkflow("name: x\nsteps: []\n"));
        Assert.Throws<WorkflowDesigner.Core.Packages.PackageReadOnlyException>(() => readOnly.SavePrompt("p", "x"));
        Assert.Throws<WorkflowDesigner.Core.Packages.PackageReadOnlyException>(() => readOnly.DeleteSchema("s"));
        await Assert.ThrowsAsync<WorkflowDesigner.Core.Packages.PackageReadOnlyException>(() => readOnly.SaveSchemaAsync("s", "{}"));
        Assert.Throws<WorkflowDesigner.Core.Packages.PackageReadOnlyException>(() => new ConfigStore(readOnly, TestProtectors.Default).Save(ConfigStore.DefaultConfig()));
    }

    [Fact]
    public async Task Schemas_must_be_json_schemas()
    {
        await _ws.Store.SaveSchemaAsync("Person", """{ "type": "object" }""");
        Assert.Equal(["Person"], _ws.Store.ListSchemas());

        await Assert.ThrowsAnyAsync<ArgumentException>(() => _ws.Store.SaveSchemaAsync("Bad", "{ not json"));
        await Assert.ThrowsAnyAsync<ArgumentException>(() => _ws.Store.SaveSchemaAsync("Bad", "[1, 2]"));
        Assert.Equal(["Person"], _ws.Store.ListSchemas());
    }

    [Fact]
    public void Prompts_are_markdown_files()
    {
        _ws.Store.SavePrompt("greeter", "Hello {{input.name}}");

        Assert.Equal(["greeter"], _ws.Store.ListPrompts());
        Assert.True(File.Exists(Path.Combine(_ws.Store.PromptsDirectory, "greeter.md")));
        Assert.Equal("Hello {{input.name}}", _ws.Store.ReadPrompt("greeter"));
        Assert.True(_ws.Store.DeletePrompt("greeter"));
    }
}

public sealed class EnvironmentTests : IAsyncLifetime
{
    private readonly TestWorkspace _ws = new();

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync() => await _ws.DisposeAsync();

    private static JsonObject Environment(string apiKey, string roleModel = "m1") => new()
    {
        ["DefaultProfile"] = "default",
        ["Providers"] = new JsonObject
        {
            ["Main"] = new JsonObject
            {
                ["ServiceType"] = "openai",
                ["BaseUrl"] = "https://example.invalid/v1",
                ["ApiKey"] = apiKey,
                ["Models"] = new JsonArray(new JsonObject { ["Name"] = "m1" }, new JsonObject { ["Name"] = "m2" })
            },
            ["Env"] = new JsonObject { ["BaseUrl"] = "https://example.invalid/v2", ["ApiKey"] = "${MY_KEY}" }
        },
        ["Profiles"] = new JsonObject { ["default"] = new JsonObject { ["Provider"] = "Main", ["Model"] = roleModel } }
    };

    [Fact]
    public void Literal_keys_are_masked_and_variables_are_not()
    {
        _ws.Environment.Save(Environment("sk-secret-123"));

        JsonObject read = _ws.Environment.Read();

        Assert.Equal(ConfigStore.Mask, read["Providers"]!["Main"]!["ApiKey"]!.GetValue<string>());
        Assert.Equal("${MY_KEY}", read["Providers"]!["Env"]!["ApiKey"]!.GetValue<string>());
        Assert.DoesNotContain("sk-secret-123", read.ToJsonString());
        string stored = File.ReadAllText(_ws.Store.ConfigPath);
        Assert.DoesNotContain("sk-secret-123", stored);
        Assert.Contains(ApiKeySecrets.Prefix, stored);
    }

    [Fact]
    public void Saving_a_masked_key_keeps_the_stored_one()
    {
        _ws.Environment.Save(Environment("sk-secret-123"));

        JsonObject edited = _ws.Environment.Read();
        edited["Profiles"]!["default"]!["Model"] = "m2";
        _ws.Environment.Save(edited);

        string stored = File.ReadAllText(_ws.Store.ConfigPath);
        Assert.DoesNotContain("sk-secret-123", stored);
        Assert.Contains("\"m2\"", stored);
        Assert.DoesNotContain(ConfigStore.Mask, stored);
        Assert.Equal("sk-secret-123", _ws.Environment.ReadForEngine()!["Providers"]!["Main"]!["ApiKey"]!.GetValue<string>());
    }

    [Fact]
    public void A_masked_key_with_nothing_stored_is_rejected()
    {
        string before = File.ReadAllText(_ws.Store.ConfigPath);

        EnvironmentValidationException ex = Assert.Throws<EnvironmentValidationException>(() => _ws.Environment.Save(Environment(ConfigStore.Mask)));
        Assert.Contains(ex.Errors, e => e.Contains("masked"));
        Assert.Equal(before, File.ReadAllText(_ws.Store.ConfigPath));
    }

    [Fact]
    public void Profiles_must_point_at_existing_providers_and_models()
    {
        JsonObject env = Environment("${K}", roleModel: "unknown-model");
        env["Profiles"]!["other"] = new JsonObject { ["Provider"] = "Missing", ["Model"] = "x" };
        env["Profiles"]!["noModel"] = new JsonObject { ["Provider"] = "Env" };
        env["DefaultProfile"] = "absent";
        env["Providers"]!["NoUrl"] = new JsonObject { ["ApiKey"] = "${K}" };

        EnvironmentValidationException ex = Assert.Throws<EnvironmentValidationException>(() => _ws.Environment.Save(env));

        Assert.Contains(ex.Errors, e => e.Contains("model 'unknown-model'"));
        Assert.Contains(ex.Errors, e => e.Contains("provider 'Missing'"));
        Assert.Contains(ex.Errors, e => e.Contains("'noModel' does not declare a Model"));
        Assert.Contains(ex.Errors, e => e.Contains("Default LLM profile 'absent'"));
        Assert.Contains(ex.Errors, e => e.Contains("'NoUrl' has no BaseUrl"));
    }

    [Fact]
    public void The_secrets_section_survives_a_save_even_when_the_client_omits_or_changes_it()
    {
        JsonObject env = Environment("${K}");
        env["Secrets"] = new JsonObject { ["Verifier"] = "enc:v2:stored" };
        File.WriteAllText(_ws.Store.ConfigPath, env.ToJsonString());

        JsonObject edited = Environment("${K}");
        _ws.Environment.Save(edited);
        Assert.Equal("enc:v2:stored", JsonNode.Parse(File.ReadAllText(_ws.Store.ConfigPath))!["Secrets"]!["Verifier"]!.GetValue<string>());

        edited["Secrets"] = new JsonObject { ["Verifier"] = "tampered" };
        _ws.Environment.Save(edited);
        Assert.Equal("enc:v2:stored", JsonNode.Parse(File.ReadAllText(_ws.Store.ConfigPath))!["Secrets"]!["Verifier"]!.GetValue<string>());
        Assert.Equal("enc:v2:stored", _ws.Environment.Read()["Secrets"]!["Verifier"]!.GetValue<string>());
        Assert.False(WorkflowDesigner.Core.Engine.EngineSettings.LlmSection(_ws.Environment.ReadForEngine()!).ContainsKey("Secrets"));
    }

    [Fact]
    public void A_missing_file_reads_as_an_empty_environment()
    {
        JsonObject read = _ws.Environment.Read();
        Assert.Empty(read["Providers"]!.AsObject());
        Assert.Equal("default", read["DefaultProfile"]!.GetValue<string>());
    }
}
