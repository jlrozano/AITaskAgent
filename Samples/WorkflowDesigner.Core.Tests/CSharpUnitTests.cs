using System.IO.Compression;
using System.Text.Json.Nodes;
using WorkflowDesigner.Core.Catalog;
using WorkflowDesigner.Core.Documents;
using WorkflowDesigner.Core.Engine;
using WorkflowDesigner.Core.Execution;
using WorkflowDesigner.Core.Packages;
using WorkflowDesigner.Core.Validation;

namespace WorkflowDesigner.Core.Tests;

/// <summary>
/// The C# unit of a package in the designer (architecture §15): the step in the catalog, the shared file in the package, compile
/// errors located in the YAML, hooks and response types known to validation, trust and the policy of a run. No LLM.
/// </summary>
public sealed class CSharpUnitTests
{
    private const string Shared = """
        using System.ComponentModel;

        public static class Checks
        {
            [Validator]
            public static Task<(bool IsValid, string? Error)> NotEmpty(ValidateArgs args)
                => Task.FromResult(((args.Result.Value?.ToString() ?? "").Length > 0, (string?)"empty"));
        }

        public static class Strings
        {
            public static string Shout(string text) => text.ToUpperInvariant() + "!";
        }

        [ResponseType("Finding")]
        public sealed class FindingDto
        {
            [Description("Short title")]
            public required string Title { get; init; }
        }
        """;

    private static StepNode CSharp(string id, string code) => new()
    {
        Id = id,
        Type = "CSharpStep",
        Properties = new JsonObject { ["code"] = code }
    };

    private static WorkflowDocument Document(params StepNode[] steps) => new() { Name = "csharp", Steps = [.. steps] };

    [Fact]
    public async Task CSharpStep_is_in_its_own_category_with_a_code_editor_hint()
    {
        await using TestWorkspace ws = new();

        StepTypeDto step = Assert.Single(ws.Catalog.Catalog.Steps, s => s.Tag == "CSharpStep");

        Assert.Equal(StepCategories.CSharp, step.Category);
        Assert.Equal("code:csharp", step.Parameters["properties"]!["code"]!["x-editor"]!.GetValue<string>());
        Assert.Contains("hooks", step.Structural);
        Assert.False(string.IsNullOrWhiteSpace(step.Description));
        Assert.DoesNotContain(ws.Catalog.Catalog.Steps.Where(s => s.Tag != "CSharpStep"), s => s.Category == StepCategories.CSharp);
    }

    [Fact]
    public async Task The_scan_finds_the_code_of_nested_steps_and_the_shared_file_and_hashes_ignore_line_ends()
    {
        await using TestWorkspace ws = new();
        WorkflowDocument document = ws.Reader.Read("""
            name: scan
            steps:
              - id: outer
                type: GroupStep
                steps:
                  - id: inner
                    type: CSharpStep
                    code: |
                      return call.Ok(1);
              - id: script
                type: ScriptStep
                script: return 1;
            """).Document;

        PackageCSharp found = CSharpCode.Find(document, ws.Catalog, "class A { }\r\n");
        PackageCSharp same = CSharpCode.Find(document, ws.Catalog, "class A { }\n");

        CSharpCodeSummary step = Assert.Single(found.Steps);
        Assert.Equal("inner", step.StepId);
        Assert.Equal(1, step.LineCount);
        Assert.Equal(found.Shared!.Sha256, same.Shared!.Sha256);
        Assert.Equal(found.Canonical(), same.Canonical());
        Assert.True(CSharpCode.Find(document, ws.Catalog, null).Shared is null);
        Assert.True(CSharpCode.Find(ws.Reader.Read("name: n\nsteps:\n  - id: s\n    type: ScriptStep\n    script: return 1;\n").Document, ws.Catalog, "  ").IsEmpty);
    }

    [Fact]
    public async Task The_shared_file_travels_in_the_zip_and_the_manifest_follows_it()
    {
        await using TestWorkspace ws = new();
        ws.Store.SaveWorkflow(YamlEmitter.Emit(Document(CSharp("s", "return call.Ok(1);"))));
        ws.Save();
        string zip = Path.Combine(ws.Root, "workflows", "main.zip");
        Assert.Null(PackageArchive.Read(zip).Manifest.CSharp);
        Assert.DoesNotContain("csharp", ReadEntries(zip));

        ws.Store.SaveSharedCSharp(Shared);
        ws.Packages.SaveEntries(ws.Main, [PackageFormat.SharedCSharpEntry]);

        PackageContents contents = PackageArchive.Read(zip);
        Assert.Equal(Shared, contents.TryGetText("csharp/shared.cs"));
        Assert.Equal("csharp/shared.cs", contents.Manifest.CSharp!.Shared);
        Assert.Contains("csharp/shared.cs", ReadEntries(zip));

        // Extracted to a folder (what a run of the saved zip does), the file is where the workspace store reads it.
        string folder = Path.Combine(ws.Root, "extracted");
        PackageArchive.ExtractTo(contents, folder);
        Assert.Equal(Shared, new WorkflowDesigner.Core.Workspace.WorkspaceStore(folder, readOnly: true, createFolders: false).ReadSharedCSharp());
        Assert.Equal(Shared, PackageArchive.FromDirectory(folder).TryGetText("csharp/shared.cs"));

        ws.Store.DeleteSharedCSharp();
        ws.Packages.SaveEntries(ws.Main, [], [PackageFormat.SharedCSharpEntry]);
        Assert.Null(PackageArchive.Read(zip).Manifest.CSharp);
        Assert.False(PackageArchive.Read(zip).Has("csharp/shared.cs"));
    }

    private static string ReadEntries(string zipPath)
    {
        using ZipArchive zip = ZipFile.OpenRead(zipPath);
        return string.Join(',', zip.Entries.Select(e => e.FullName)) + (zip.GetEntry("manifest.json") is { } m ? new StreamReader(m.Open()).ReadToEnd() : "");
    }

    [Fact]
    public async Task A_workflow_with_valid_csharp_validates_and_unit_hooks_and_response_types_are_known()
    {
        await using TestWorkspace ws = new();
        ws.Store.SaveSharedCSharp(Shared);
        StepNode step = CSharp("s", "return call.Ok(new { title = Strings.Shout(\"x\") });");
        step.Validators = ["Checks.NotEmpty"];
        step.ResultValidators = ["schema:Finding"];

        ValidationResult result = await ws.Validator.ValidateAsync(ws.Main, Document(step));

        Assert.True(result.Ok, string.Join("\n", result.Errors.Select(e => e.Message)));
    }

    [Fact]
    public async Task A_name_the_unit_does_not_declare_is_still_unknown()
    {
        await using TestWorkspace ws = new();
        ws.Store.SaveSharedCSharp(Shared);
        StepNode step = CSharp("s", "return call.Ok(1);");
        step.Validators = ["Checks.Missing"];
        step.ResultValidators = ["schema:Nope"];

        ValidationResult result = await ws.Validator.ValidateAsync(ws.Main, Document(step));

        Assert.False(result.Ok);
        Assert.Contains(result.Errors, e => e.Message.Contains("Checks.Missing", StringComparison.Ordinal));
        Assert.Contains(result.Errors, e => e.Message.Contains("Nope", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_compile_error_is_located_on_the_line_of_the_emitted_yaml_and_stops_the_other_checks()
    {
        await using TestWorkspace ws = new();
        WorkflowDocument document = Document(CSharp("broken", "var a = 1;\nvar b = missing + a;\nreturn call.Ok(b);"));
        string yaml = YamlEmitter.Emit(document);

        ValidationResult result = await ws.Validator.ValidateAsync(ws.Main, document);

        Assert.False(result.Ok);
        WorkflowError error = Assert.Single(result.Errors);
        Assert.Equal("broken", error.StepId);
        Assert.Equal(2, error.CodeLine);
        Assert.Null(error.File);
        Assert.Contains("CS0103", error.Message);
        Assert.Equal("    var b = missing + a;".TrimStart(), yaml.Split('\n')[error.Line!.Value - 1].Trim().TrimEnd('\r'));
    }

    [Fact]
    public async Task A_single_line_code_is_located_on_the_key_line()
    {
        await using TestWorkspace ws = new();
        WorkflowDocument document = Document(CSharp("one", "return missing;"));
        string yaml = YamlEmitter.Emit(document);

        ValidationResult result = await ws.Validator.ValidateAsync(ws.Main, document);

        WorkflowError error = Assert.Single(result.Errors);
        Assert.Equal(1, error.CodeLine);
        Assert.Contains("code:", yaml.Split('\n')[error.Line!.Value - 1]);
    }

    [Fact]
    public async Task A_compile_error_in_the_shared_file_names_the_file()
    {
        await using TestWorkspace ws = new();
        ws.Store.SaveSharedCSharp("public static class A\n{\n    public static int X() => nope;\n}\n");

        ValidationResult result = await ws.Validator.ValidateAsync(ws.Main, Document(CSharp("s", "return call.Ok(1);")));

        WorkflowError error = Assert.Single(result.Errors);
        Assert.Equal("csharp/shared.cs", error.File);
        Assert.Equal(3, error.Line);
        Assert.Null(error.StepId);
    }

    [Fact]
    public async Task Compiler_warnings_do_not_block()
    {
        await using TestWorkspace ws = new();

        ValidationResult result = await ws.Validator.ValidateAsync(ws.Main, Document(CSharp("w", "int unused = 1;\nreturn call.Ok(1);")));

        Assert.True(result.Ok, string.Join("\n", result.Errors.Select(e => e.Message)));
        Assert.Contains(result.Warnings, w => w.StepId == "w" && w.Message.Contains("CS0219", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_schema_of_the_package_is_a_class_of_the_unit()
    {
        await using TestWorkspace ws = new();
        await ws.Store.SaveSchemaAsync("Person", """{ "type": "object", "properties": { "name": { "type": "string" } }, "required": ["name"] }""");
        ws.Store.SaveWorkflow(YamlEmitter.Emit(Document(CSharp("s", "return call.Ok(new Person { Name = \"Ana\" });"))));

        ValidationResult result = await ws.Validator.ValidatePackageAsync(ws.Main);

        Assert.True(result.Ok, string.Join("\n", result.Errors.Select(e => e.Message)));
    }

    [Fact]
    public async Task A_run_executes_the_code_only_when_the_run_is_trusted()
    {
        await using TestWorkspace ws = new();
        ws.Store.SaveSharedCSharp(Shared);
        ws.Store.SaveWorkflow(YamlEmitter.Emit(Document(CSharp("go", "return call.Ok(Strings.Shout(call.InputAs<string>() ?? \"\"));"))));

        string denied = await ws.Runs.StartAsync(new RunRequest { PackageId = ws.Id, Input = JsonValue.Create("hi") });
        RunInfo deniedInfo = await ws.Runs.WaitAsync(denied).WaitAsync(TimeSpan.FromSeconds(60));
        Assert.Equal(RunStatuses.Failed, deniedInfo.Status);
        Assert.Contains("not trusted", deniedInfo.Error);

        string trusted = await ws.Runs.StartAsync(new RunRequest { PackageId = ws.Id, Input = JsonValue.Create("hi"), ExecTrusted = true });
        RunInfo info = await ws.Runs.WaitAsync(trusted).WaitAsync(TimeSpan.FromSeconds(60));
        Assert.Equal(RunStatuses.Completed, info.Status);
        Assert.Equal("HI!", info.Result!.GetValue<string>());
        Assert.True(Directory.GetFiles(ws.DataPath("csharp-cache"), "*.dll").Length > 0, "the emitted assembly is cached under the data folder");
    }

    [Fact]
    public async Task A_resume_without_trust_denies_the_hooks_of_the_unit_too()
    {
        await using TestWorkspace ws = new();
        ws.Store.SaveSharedCSharp(Shared);
        await ws.Store.SaveSchemaAsync("Approval", """{ "type": "object", "properties": { "approved": { "type": "boolean" } }, "required": ["approved"] }""");
        ws.Store.SaveWorkflow("""
            name: ask
            steps:
              - id: ask
                type: SuspendStep
                message: "Approve?"
                outputSchema: Approval
              - id: done
                type: ScriptStep
                script: |
                  return "ok";
                validators: [Checks.NotEmpty]
            """);
        string runId = await ws.Runs.StartAsync(new RunRequest { PackageId = ws.Id, ExecTrusted = true });
        Assert.Equal(RunStatuses.Suspended, (await ws.Runs.WaitAsync(runId).WaitAsync(TimeSpan.FromSeconds(60))).Status);

        // The package is no longer trusted when the answer comes: the unit's validator is not handed to the resumed run.
        WorkflowValidationException denied = await Assert.ThrowsAsync<WorkflowValidationException>(
            () => ws.Runs.ResumeAsync(runId, JsonNode.Parse("""{ "approved": true }"""), execTrusted: false));
        WorkflowError error = Assert.Single(denied.Errors);
        Assert.Contains("'Checks.NotEmpty' of 'unit:main' is denied", error.Message);
        Assert.Contains("not trusted", error.Message);
        Assert.Equal("done", error.StepId);

        // Nothing was lost: trusted again, the same suspended run resumes.
        string resumed = await ws.Runs.ResumeAsync(runId, JsonNode.Parse("""{ "approved": true }"""), execTrusted: true);
        RunInfo info = await ws.Runs.WaitAsync(resumed).WaitAsync(TimeSpan.FromSeconds(60));
        Assert.True(info.Status == RunStatuses.Completed, info.Error);
    }

    [Fact]
    public async Task A_run_of_the_saved_zip_carries_the_shared_file()
    {
        await using TestWorkspace ws = new();
        ws.Store.SaveSharedCSharp(Shared);
        ws.Store.SaveWorkflow(YamlEmitter.Emit(Document(CSharp("go", "return call.Ok(Strings.Shout(\"zip\"));"))));
        ws.Save();

        string runId = await ws.Runs.StartAsync(new RunRequest { PackageId = ws.Id, Source = PackageSource.Saved, ExecTrusted = true });
        RunInfo info = await ws.Runs.WaitAsync(runId).WaitAsync(TimeSpan.FromSeconds(60));

        Assert.Equal(RunStatuses.Completed, info.Status);
        Assert.Equal("ZIP!", info.Result!.GetValue<string>());
    }

    [Fact]
    public async Task A_run_with_a_compile_error_does_not_start()
    {
        await using TestWorkspace ws = new();
        ws.Store.SaveWorkflow(YamlEmitter.Emit(Document(CSharp("broken", "return nope;"))));

        WorkflowValidationException error = await Assert.ThrowsAsync<WorkflowValidationException>(
            () => ws.Runs.StartAsync(new RunRequest { PackageId = ws.Id, ExecTrusted = true }));

        Assert.Contains("CS0103", error.Errors[0].Message);
        Assert.Equal("broken", error.Errors[0].StepId);
    }

    [Fact]
    public async Task The_hooks_of_a_package_come_from_its_shared_file_and_a_broken_file_reports_why()
    {
        await using TestWorkspace ws = new();
        HookCatalog catalog = ws.Hooks;

        PackageHooksDto none = await catalog.ListForAsync(ws.Main);
        Assert.DoesNotContain(none.Hooks, h => h.Source.StartsWith("unit:", StringComparison.Ordinal));
        Assert.Empty(none.Diagnostics);

        ws.Store.SaveSharedCSharp(Shared);
        PackageHooksDto with = await catalog.ListForAsync(ws.Main);
        HookInfoDto hook = Assert.Single(with.Hooks, h => h.Name == "Checks.NotEmpty");
        Assert.Equal("stepValidator", hook.Kind);
        Assert.Equal("unit:main", hook.Source);
        Assert.Contains("ValidateArgs", hook.Signature);
        Assert.Equal(["Finding"], with.ResponseTypes);

        ws.Store.SaveSharedCSharp("public static class Broken { int x = ; }");
        PackageHooksDto broken = await catalog.ListForAsync(ws.Main);
        Assert.DoesNotContain(broken.Hooks, h => h.Source.StartsWith("unit:", StringComparison.Ordinal));
        Assert.NotEmpty(broken.Diagnostics);
        Assert.Equal("csharp/shared.cs", broken.Diagnostics[0].File);
    }
}
