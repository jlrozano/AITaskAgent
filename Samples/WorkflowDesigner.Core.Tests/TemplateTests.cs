using System.Text.Json.Nodes;
using WorkflowDesigner.Core.Documents;
using WorkflowDesigner.Core.Execution;
using WorkflowDesigner.Core.Library;
using WorkflowDesigner.Core.Packages;
using WorkflowDesigner.Core.Validation;
using WorkflowDesigner.Core.Workspace;

namespace WorkflowDesigner.Core.Tests;

/// <summary>
/// P3b: step templates (specification §7): the <c>template.yaml</c> format, validation, insertion by copy (typed substitution, id
/// remapping, schemas and prompts, warnings), saving a selection as a template, origin tracking. Acceptance cases 22-30.
/// </summary>
public sealed class TemplateTests
{
    /// <summary>The example of §7.1 with a bundled prompt for the user prompt.</summary>
    private const string ConCuentoActual = """
        template: ConCuentoActual
        description: Antepone el último cuento a la petición, llama a un LLM y guarda la respuesta en la memoria.
        parameters:
          type: object
          properties:
            encabezado:    { type: string, default: Petición, description: Título de la petición bajo el cuento }
            rol:           { type: string, description: Perfil LLM, x-editor: profile }
            promptSistema: { type: string, description: Nombre del prompt de sistema, x-editor: prompt }
            claveGuardado: { type: string, default: "", description: "Clave de context.set; vacío = no guardar" }
            maxTokens:     { type: integer, minimum: 1 }
          required: [ rol, promptSistema ]
          additionalProperties: false
        steps:
          - id: contexto
            type: ScriptStep
            script: |
              const story = context.get("lastStory");
              if (typeof story !== "string" || story.length === 0) return input;
              return Object.assign({}, input, {
                detailedPrompt: "## Cuento actual\n" + story + "\n\n## ${{ params.encabezado }}\n" + input.detailedPrompt });
          - id: responder
            type: LlmStep
            profileName: ${{ params.rol }}
            useConversationHistory: false
            systemPrompt: ${{ params.promptSistema }}
            userPrompt: reviewer_prompt
          - id: guardar
            type: ScriptStep
            script: |
              const key = "${{ params.claveGuardado }}";
              if (key) context.set(key, input);
              return input;
        """;

    private static readonly JsonObject UsualParams = (JsonObject)JsonNode.Parse("""{ "rol": "default", "promptSistema": "Eres un revisor" }""")!;

    private static TemplateContent ContentFrom(TestWorkspace ws, string yaml, IDictionary<string, string>? prompts = null, IDictionary<string, string>? schemas = null, WorkflowLayout? layout = null)
    {
        TemplateDocument document = ws.Reader.ReadTemplate(yaml).Template;
        return new TemplateContent
        {
            Description = document.Description,
            Parameters = document.Parameters,
            Steps = document.Steps,
            Layout = layout,
            Prompts = prompts == null ? [] : new Dictionary<string, string>(prompts),
            Schemas = schemas == null ? [] : new Dictionary<string, string>(schemas)
        };
    }

    private static Task<LibraryItemSummary> CreateConCuentoActualAsync(TestWorkspace ws, string name = "ConCuentoActual", WorkflowLayout? layout = null)
        => ws.Library.CreateTemplateAsync(name, ContentFrom(ws, ConCuentoActual, new Dictionary<string, string> { ["reviewer_prompt"] = "Revisión (${{ params.encabezado }})" }, layout: layout));

    [Fact]
    public async Task Replacing_a_template_without_sending_resources_keeps_its_schemas_and_prompts_and_sending_them_replaces_them()
    {
        await using TestWorkspace ws = new();
        await ws.Library.CreateTemplateAsync("T", ContentFrom(
            ws, ConCuentoActual,
            new Dictionary<string, string> { ["reviewer_prompt"] = "Revisión (${{ params.encabezado }})" },
            new Dictionary<string, string> { ["S"] = """{ "type": "object" }""" }));
        TemplateDetail detail = await ws.Library.GetTemplateAsync("T");

        // The editor GETs only the names of the resources: a PUT without them must not drop them.
        await ws.Library.SaveTemplateAsync("T", new TemplateContent { Description = "otra", Parameters = detail.Parameters, Steps = detail.Template.Steps });

        TemplateDetail kept = await ws.Library.GetTemplateAsync("T");
        Assert.Equal(["reviewer_prompt"], kept.Prompts);
        Assert.Equal(["S"], kept.Schemas);
        Assert.Equal("otra", kept.Template.Description);

        // Sending one kind replaces that kind only.
        await ws.Library.SaveTemplateAsync("T", new TemplateContent
        {
            Parameters = detail.Parameters, Steps = detail.Template.Steps,
            Prompts = new Dictionary<string, string> { ["reviewer_prompt"] = "nuevo (${{ params.encabezado }})" }
        });
        TemplateDetail replaced = await ws.Library.GetTemplateAsync("T");
        Assert.Equal(["reviewer_prompt"], replaced.Prompts);
        Assert.Equal(["S"], replaced.Schemas);
    }

    private static WorkflowDocument SwitchDocument() => new()
    {
        Name = "demo",
        Steps =
        [
            new StepNode
            {
                Id = "route",
                Type = "SwitchStep",
                Properties = new JsonObject { ["on"] = "input.kind" },
                Containers = new() { ["cases"] = StepContainer.FromMap(new OrderedDictionary<string, List<StepNode>> { ["a"] = [], ["b"] = [] }) }
            }
        ]
    };

    private static List<StepNode> Cases(WorkflowDocument document, string name) => document.Steps[0].Containers!["cases"].Map![name];

    private static Dictionary<string, object?> Flat(StepNode step) => step.Properties.ToDictionary(p => p.Key, p => (object?)p.Value?.ToJsonString());

    private static async Task<InvalidTemplateException> RejectedAsync(TestWorkspace ws, string yaml, IDictionary<string, string>? prompts = null)
        => await Assert.ThrowsAsync<InvalidTemplateException>(() => ws.Library.CreateTemplateAsync("Broken", ContentFrom(ws, yaml, prompts)));

    // ── The format (§7.1) ────────────────────────────────────────────────────

    [Fact]
    public async Task The_template_yaml_reads_and_writes_in_the_style_of_the_workflow_yaml_and_round_trips()
    {
        await using TestWorkspace ws = new();

        TemplateReadResult read = ws.Reader.ReadTemplate(ConCuentoActual);

        Assert.Equal("ConCuentoActual", read.Template.Name);
        Assert.StartsWith("Antepone el último cuento", read.Template.Description);
        Assert.Equal(["contexto", "responder", "guardar"], read.Template.Steps.Select(s => s.Id));
        Assert.Equal("${{ params.rol }}", read.Template.Steps[1].Properties["profileName"]!.GetValue<string>());
        Assert.Equal("profile", read.Template.Parameters!["properties"]!["rol"]!["x-editor"]!.GetValue<string>());
        Assert.Equal(["rol", "promptSistema"], read.Template.Parameters["required"]!.AsArray().Select(n => n!.GetValue<string>()));
        Assert.Equal(1L, read.Template.Parameters["properties"]!["maxTokens"]!["minimum"]!.GetValue<long>());
        Assert.Equal(string.Empty, read.Template.Parameters["properties"]!["claveGuardado"]!["default"]!.GetValue<string>());
        Assert.True(read.LineMap.LineOf("responder") > 0);

        string emitted = YamlEmitter.EmitTemplate(read.Template);
        Assert.StartsWith("template: ConCuentoActual\ndescription:", emitted);
        Assert.Contains("\nparameters:\n  type: object\n  properties:\n    encabezado:\n      type: string\n", emitted);
        Assert.Contains("\nsteps:\n  - id: contexto\n    type: ScriptStep\n    script: |\n", emitted);
        TemplateDocument again = ws.Reader.ReadTemplate(emitted).Template;
        Assert.Equal(WorkflowJson.Serialize(read.Template), WorkflowJson.Serialize(again));
        Assert.Equal(emitted, YamlEmitter.EmitTemplate(again));

        // `name:` is a workflow key: passing a template to the engine (or a workflow here) fails with an unknown key.
        WorkflowYamlException asTemplate = Assert.Throws<WorkflowYamlException>(() => ws.Reader.ReadTemplate("name: x\nsteps: []\n"));
        Assert.Contains("Unknown key 'name' in a template", asTemplate.Errors[0].Message);
        WorkflowYamlException asWorkflow = Assert.Throws<WorkflowYamlException>(() => ws.Reader.Read(ConCuentoActual));
        Assert.Contains("Unknown key 'template'", asWorkflow.Errors[0].Message);
        Assert.Contains(Assert.Throws<WorkflowYamlException>(() => ws.Reader.ReadTemplate("template: x\nparameters: 5\nsteps: []\n")).Errors, e => e.Message.Contains("parameters"));
    }

    [Fact]
    public async Task A_template_is_stored_as_a_zip_of_kind_template_with_the_entries_of_the_format()
    {
        await using TestWorkspace ws = new();
        WorkflowLayout layout = new() { Positions = { ["contexto"] = new LayoutPoint(10, 20), ["responder"] = new LayoutPoint(10, 120) } };
        LibraryItemSummary summary = await CreateConCuentoActualAsync(ws, layout: layout);

        Assert.Equal("template", summary.Kind);
        Assert.Equal(3, summary.Steps);
        Assert.Equal(["encabezado", "rol", "promptSistema", "claveGuardado", "maxTokens"], summary.Parameters);
        Assert.Equal(["reviewer_prompt"], summary.Requires!.Prompts);
        Assert.Equal(["rol"], summary.Requires.ProfileParameters);
        Assert.Empty(summary.Requires.Profiles);
        Assert.Matches("^[0-9a-f]{64}$", summary.Sha256!);

        PackageContents zip = PackageArchive.Read(Path.Combine(ws.Root, "library", "templates", "ConCuentoActual.zip"), ws.Reader);
        Assert.Equal(PackageFormat.KindTemplate, zip.Manifest.Kind);
        Assert.Equal(["layout.json", "manifest.json", "prompts/reviewer_prompt.md", "template.yaml"], zip.Entries.Keys.Order(StringComparer.Ordinal));

        TemplateDetail detail = await ws.Library.GetTemplateAsync("ConCuentoActual");
        Assert.Equal(3, detail.Template.Steps.Count);
        Assert.Equal(new LayoutPoint(10, 120), detail.Layout!.Positions["responder"]);
        Assert.Equal(["reviewer_prompt"], detail.Prompts);
        Assert.Equal(summary.Sha256, detail.Sha256);
        Assert.NotNull(detail.Parameters);
        Assert.Contains(detail.Warnings, w => w.Contains("maxTokens"));
    }

    [Fact]
    public async Task A_template_that_breaks_the_rules_is_not_saved()
    {
        await using TestWorkspace ws = new();
        string Steps(string body) => "template: Broken\nparameters:\n  type: object\n  properties:\n    x: { type: string }\n" + body;

        InvalidTemplateException duplicate = await RejectedAsync(ws, "template: Broken\nsteps:\n  - id: a\n    type: ScriptStep\n    script: x\n  - id: a\n    type: ScriptStep\n    script: y\n");
        Assert.Contains(duplicate.Errors, e => e.Contains("'a' está repetido"));

        InvalidTemplateException dependsOn = await RejectedAsync(ws, "template: Broken\nsteps:\n  - id: a\n    type: ScriptStep\n    script: x\n  - id: b\n    type: ScriptStep\n    dependsOn: [a]\n    script: y\n");
        Assert.Contains(dependsOn.Errors, e => e.Contains("dependsOn"));

        InvalidTemplateException undeclared = await RejectedAsync(ws, Steps("steps:\n  - id: a\n    type: ScriptStep\n    script: 'return \"${{ params.nope }}\";'\n"));
        Assert.Contains(undeclared.Errors, e => e.Contains("'nope'") && e.Contains("no declara"));

        InvalidTemplateException malformed = await RejectedAsync(ws, Steps("steps:\n  - id: a\n    type: ScriptStep\n    script: 'return \"${{ x }}\";'\n"));
        Assert.Contains(malformed.Errors, e => e.Contains("mal formado"));

        InvalidTemplateException inPrompt = await RejectedAsync(ws, Steps("steps:\n  - id: a\n    type: ScriptStep\n    script: x\n"), new Dictionary<string, string> { ["p"] = "Hola ${{ params.ghost }}" });
        Assert.Contains(inPrompt.Errors, e => e.Contains("prompts/p.md") && e.Contains("'ghost'"));

        InvalidTemplateException reserved = await RejectedAsync(ws, "template: Broken\nparameters:\n  type: object\n  properties:\n    id: { type: string }\n    steps: { type: string }\n    ok: { type: string }\n    '1x': { type: string }\nsteps:\n  - id: a\n    type: ScriptStep\n    script: x\n");
        Assert.Equal(3, reserved.Errors.Count(e => e.Contains("no es válido")));

        InvalidTemplateException required = await RejectedAsync(ws, "template: Broken\nparameters:\n  type: object\n  properties:\n    x: { type: string }\n  required: [y]\nsteps:\n  - id: a\n    type: ScriptStep\n    script: x\n");
        Assert.Contains(required.Errors, e => e.Contains("parameters.required") && e.Contains("y"));

        InvalidTemplateException notObject = await RejectedAsync(ws, "template: Broken\nparameters:\n  type: string\nsteps:\n  - id: a\n    type: ScriptStep\n    script: x\n");
        Assert.Contains(notObject.Errors, e => e.Contains("tipo object"));

        InvalidTemplateException inId = await RejectedAsync(ws, Steps("steps:\n  - id: '${{ params.x }}'\n    type: ScriptStep\n    script: x\n"));
        Assert.Contains(inId.Errors, e => e.Contains("id y el type"));

        InvalidTemplateException empty = await RejectedAsync(ws, "template: Broken\nsteps: []\n");
        Assert.Contains(empty.Errors, e => e.Contains("ningún step"));

        Assert.Empty(ws.Library.List(LibraryKind.Template));
        await Assert.ThrowsAsync<InvalidWorkspaceNameException>(() => ws.Library.CreateTemplateAsync("../x", new TemplateContent()));
    }

    [Fact]
    public async Task A_literal_dollar_dollar_brace_brace_stays_as_text_and_a_literal_one_in_a_selection_is_escaped_on_save()
    {
        await using TestWorkspace ws = new();
        await ws.Library.CreateTemplateAsync("Literal", ContentFrom(ws, "template: Literal\nsteps:\n  - id: a\n    type: ScriptStep\n    script: 'return \"$${{ params.x }} and $$${{ here }}\";'\n"));
        PackageSession target = ws.NewPackage("target");

        InstantiateResult result = await ws.Library.InstantiateAsync("Literal", target, new InstantiateRequest());

        Assert.Equal("return \"${{ params.x }} and $${{ here }}\";", result.Steps[0].Properties["script"]!.GetValue<string>());

        // Saving existing steps whose text has ${{: escaped, so inserting them back gives the same text.
        WorkflowDocument document = new() { Name = "d", Steps = [new StepNode { Id = "s", Type = "ScriptStep", Properties = new JsonObject { ["script"] = "return '${{ keep }}';" } }] };
        target.Workspace.SaveWorkflow(YamlEmitter.Emit(document));
        await ws.Library.CreateTemplateFromSelectionAsync(target, new CreateTemplateRequest { Name = "Escaped", StepIds = ["s"] });
        PackageSession other = ws.NewPackage("other");
        InstantiateResult back = await ws.Library.InstantiateAsync("Escaped", other, new InstantiateRequest());
        Assert.Equal("return '${{ keep }}';", back.Steps[0].Properties["script"]!.GetValue<string>());
    }

    // ── Case 22: two insertions into the cases of a Switch ───────────────────

    [Fact]
    public async Task Inserting_a_template_twice_into_two_cases_remaps_the_ids_and_gives_a_plain_runnable_yaml()
    {
        await using TestWorkspace ws = new(respond: _ => "reviewed");
        ws.UseScriptedEnvironment();
        await CreateConCuentoActualAsync(ws);
        WorkflowDocument document = SwitchDocument();

        InstantiateResult first = await ws.Library.InstantiateAsync("ConCuentoActual", ws.Main, new InstantiateRequest { Params = UsualParams, ExistingIds = ["route"] });
        Cases(document, "a").AddRange(first.Steps);
        ws.Store.SaveWorkflow(YamlEmitter.Emit(document));
        // No ExistingIds this time: the Core reads the ids of the working copy's workflow.yaml.
        InstantiateResult second = await ws.Library.InstantiateAsync("ConCuentoActual", ws.Main, new InstantiateRequest { Params = UsualParams });
        Cases(document, "b").AddRange(second.Steps);

        Assert.Equal(["contexto", "responder", "guardar"], first.StepIds);
        Assert.Equal(["contexto_2", "responder_2", "guardar_2"], second.StepIds);
        string yaml = YamlEmitter.Emit(document);
        Assert.DoesNotContain("${{", yaml);
        Assert.DoesNotContain("params.", yaml);
        Assert.Equal(7, document.AllSteps().Count());
        Assert.Equal(7, document.AllSteps().Select(s => s.Id).Distinct().Count());

        // The YAML is a plain workflow: it validates and runs with no library involved.
        ws.Store.SaveWorkflow(yaml);
        ValidationResult validation = await ws.Validator.ValidateAsync(ws.Main, document);
        Assert.True(validation.Ok, string.Join(" | ", validation.Errors.Select(e => e.Message)));
        string runId = await ws.Runs.StartAsync(new RunRequest { PackageId = ws.Id, Document = document, Input = JsonNode.Parse("""{ "kind": "b", "detailedPrompt": "hola" }""") });
        RunInfo info = await ws.Runs.WaitAsync(runId).WaitAsync(TimeSpan.FromSeconds(60));
        Assert.Equal(RunStatuses.Completed, info.Status);
        Assert.Equal("reviewed", info.Result!.GetValue<string>());

        // And the values came through: the role, the inline system prompt and the default of `encabezado` inside the script.
        StepNode responder = first.Steps[1];
        Assert.Equal("default", responder.Properties["profileName"]!.GetValue<string>());
        Assert.Equal("Eres un revisor", responder.Properties["systemPrompt"]!.GetValue<string>());
        Assert.Contains("## Petición\\n", first.Steps[0].Properties["script"]!.GetValue<string>());
        Assert.Contains("const key = \"\";", first.Steps[2].Properties["script"]!.GetValue<string>());
        Assert.Equal("Revisión (Petición)", ws.Store.ReadPrompt("reviewer_prompt"));

        // Each insertion left its origin in the manifest.
        Assert.Equal(2, ws.Main.Manifest.Templates!.Count);
    }

    [Fact]
    public async Task An_instance_prefix_goes_in_front_of_every_id_and_the_numeric_suffix_still_resolves_collisions()
    {
        await using TestWorkspace ws = new();
        await CreateConCuentoActualAsync(ws);

        InstantiateResult first = await ws.Library.InstantiateAsync("ConCuentoActual", ws.Main, new InstantiateRequest { Params = UsualParams, Prefix = "revisar" });
        Assert.Equal(["revisar_contexto", "revisar_responder", "revisar_guardar"], first.StepIds);

        InstantiateResult second = await ws.Library.InstantiateAsync("ConCuentoActual", ws.Main, new InstantiateRequest
        {
            Params = UsualParams, Prefix = "revisar", ExistingIds = [.. first.StepIds]
        });
        Assert.Equal(["revisar_contexto_2", "revisar_responder_2", "revisar_guardar_2"], second.StepIds);

        // Ids taken by something else, and ids of the same insertion that collide with each other.
        InstantiateResult third = await ws.Library.InstantiateAsync("ConCuentoActual", ws.Main, new InstantiateRequest { Params = UsualParams, ExistingIds = ["contexto", "contexto_2", "guardar"] });
        Assert.Equal(["contexto_3", "responder", "guardar_2"], third.StepIds);

        foreach (string bad in new[] { "1x", "a b", "a/b", "" + new string('a', 61) })
        {
            await Assert.ThrowsAsync<ArgumentException>(() => ws.Library.InstantiateAsync("ConCuentoActual", ws.Main, new InstantiateRequest { Params = UsualParams, Prefix = bad }));
        }
    }

    // ── Case 24: typed substitution ──────────────────────────────────────────

    private const string LoopTemplate = """
        template: Reintento
        parameters:
          type: object
          properties:
            n:    { type: integer, minimum: 1 }
            flag: { type: boolean }
            lista: { type: array, items: { type: string } }
            nombre: { type: string }
          additionalProperties: false
        steps:
          - id: bucle
            type: LoopStep
            maxIterations: ${{ params.n }}
            steps:
              - id: dentro
                type: ScriptStep
                script: 'return "n=${{ params.n }} flag=${{ params.flag }} lista=${{ params.lista }} nombre=${{ params.nombre }}";'
                note: ${{ params.nombre }}
                flags: ${{ params.lista }}
                useIt: ${{ params.flag }}
        """;

    [Fact]
    public async Task A_value_that_is_exactly_one_reference_keeps_its_type_and_an_absent_optional_removes_the_property()
    {
        await using TestWorkspace ws = new();
        await ws.Library.CreateTemplateAsync("Reintento", ContentFrom(ws, LoopTemplate));
        PackageSession target = ws.NewPackage("target");

        InstantiateResult typed = await ws.Library.InstantiateAsync("Reintento", target, new InstantiateRequest
        {
            Params = (JsonObject)JsonNode.Parse("""{ "n": 3, "flag": true, "lista": ["a", "b"], "nombre": "Ana" }""")!
        });
        StepNode loop = typed.Steps[0];
        JsonValue iterations = Assert.IsAssignableFrom<JsonValue>(loop.Properties["maxIterations"]);
        Assert.Equal(System.Text.Json.JsonValueKind.Number, iterations.GetValueKind());
        Assert.Equal(3L, iterations.GetValue<long>());
        StepNode inner = loop.Containers!["steps"].Steps![0];
        Assert.Equal(System.Text.Json.JsonValueKind.True, inner.Properties["useIt"]!.GetValueKind());
        Assert.Equal(["a", "b"], inner.Properties["flags"]!.AsArray().Select(n => n!.GetValue<string>()));
        Assert.Equal("Ana", inner.Properties["note"]!.GetValue<string>());
        // Inside a text, the text form: invariant numbers, true/false, compact JSON for lists.
        Assert.Equal("return \"n=3 flag=true lista=[\"a\",\"b\"] nombre=Ana\";", inner.Properties["script"]!.GetValue<string>());

        // Optional, without default and not given: the property is removed (the step keeps its default); in a text it is empty, with a warning.
        InstantiateResult absent = await ws.Library.InstantiateAsync("Reintento", target, new InstantiateRequest { Params = new JsonObject(), Prefix = "p" });
        Assert.False(absent.Steps[0].Properties.ContainsKey("maxIterations"));
        StepNode innerAbsent = absent.Steps[0].Containers!["steps"].Steps![0];
        Assert.False(innerAbsent.Properties.ContainsKey("useIt"));
        Assert.False(innerAbsent.Properties.ContainsKey("flags"));
        Assert.False(innerAbsent.Properties.ContainsKey("note"));
        Assert.Equal("return \"n= flag= lista= nombre=\";", innerAbsent.Properties["script"]!.GetValue<string>());
        Assert.Contains(absent.Warnings, w => w.Contains("'n'") && w.Contains("vacío"));
        Assert.Contains(absent.Warnings, w => w.Contains("'lista'"));
        Assert.DoesNotContain("${{", YamlEmitter.Emit(new WorkflowDocument { Name = "x", Steps = absent.Steps.ToList() }));
    }

    [Fact]
    public async Task Values_that_do_not_fit_the_parameters_are_refused_before_anything_is_written()
    {
        await using TestWorkspace ws = new();
        await ws.Library.CreateTemplateAsync("Reintento", ContentFrom(ws, LoopTemplate));
        await CreateConCuentoActualAsync(ws);
        PackageSession target = ws.NewPackage("target");
        string before = File.ReadAllText(Path.Combine(target.Workspace.Root, "manifest.json"));

        TemplateParameterException text = await Assert.ThrowsAsync<TemplateParameterException>(
            () => ws.Library.InstantiateAsync("Reintento", target, new InstantiateRequest { Params = (JsonObject)JsonNode.Parse("""{ "n": "3" }""")! }));
        Assert.Equal("n", Assert.Single(text.Errors).Parameter);
        Assert.Contains("entero", text.Errors[0].Message);

        TemplateParameterException small = await Assert.ThrowsAsync<TemplateParameterException>(
            () => ws.Library.InstantiateAsync("Reintento", target, new InstantiateRequest { Params = (JsonObject)JsonNode.Parse("""{ "n": 0 }""")! }));
        Assert.Contains("mínimo", Assert.Single(small.Errors).Message);

        TemplateParameterException unknown = await Assert.ThrowsAsync<TemplateParameterException>(
            () => ws.Library.InstantiateAsync("Reintento", target, new InstantiateRequest { Params = (JsonObject)JsonNode.Parse("""{ "n": 2, "ghost": 1 }""")! }));
        Assert.Equal("ghost", Assert.Single(unknown.Errors).Parameter);

        TemplateParameterException missing = await Assert.ThrowsAsync<TemplateParameterException>(
            () => ws.Library.InstantiateAsync("ConCuentoActual", target, new InstantiateRequest { Params = new JsonObject() }));
        Assert.Equal(["promptSistema", "rol"], missing.Errors.Select(e => e.Parameter).Order(StringComparer.Ordinal));
        Assert.All(missing.Errors, e => Assert.Contains("obligatorio", e.Message));

        // Nothing was written: no prompt, no manifest entry.
        Assert.Empty(target.Workspace.ListPrompts());
        Assert.Equal(before, File.ReadAllText(Path.Combine(target.Workspace.Root, "manifest.json")));
        await Assert.ThrowsAsync<LibraryItemNotFoundException>(() => ws.Library.InstantiateAsync("Nope", target, new InstantiateRequest()));
    }

    // ── Case 25: parameters inside a prompt .md ──────────────────────────────

    [Fact]
    public async Task A_parameter_inside_a_bundled_prompt_is_substituted_and_a_clash_creates_a_numbered_copy()
    {
        await using TestWorkspace ws = new();
        const string yaml = """
            template: Saludo
            parameters:
              type: object
              properties:
                nombre: { type: string, default: mundo }
            steps:
              - id: saluda
                type: LlmStep
                useConversationHistory: false
                userPrompt: intro
            """;
        await ws.Library.CreateTemplateAsync("Saludo", ContentFrom(ws, yaml, new Dictionary<string, string> { ["intro"] = "Hola ${{ params.nombre }}, bienvenido." }));
        PackageSession target = ws.NewPackage("target");

        InstantiateResult first = await ws.Library.InstantiateAsync("Saludo", target, new InstantiateRequest { Params = (JsonObject)JsonNode.Parse("""{ "nombre": "Ana" }""")! });
        Assert.Equal("Hola Ana, bienvenido.", target.Workspace.ReadPrompt("intro"));
        Assert.Equal("intro", first.Steps[0].Properties["userPrompt"]!.GetValue<string>());
        Assert.Equal(["intro"], first.Resources.Prompts);
        Assert.Empty(first.Resources.Renamed);

        // Another value, same name: a copy under the first free name, and the step uses it.
        InstantiateResult second = await ws.Library.InstantiateAsync("Saludo", target, new InstantiateRequest { Params = (JsonObject)JsonNode.Parse("""{ "nombre": "Luis" }""")!, Prefix = "b" });
        Assert.Equal("Hola Luis, bienvenido.", target.Workspace.ReadPrompt("intro_2"));
        Assert.Equal("Hola Ana, bienvenido.", target.Workspace.ReadPrompt("intro"));
        Assert.Equal("intro_2", second.Steps[0].Properties["userPrompt"]!.GetValue<string>());
        Assert.Equal(["intro_2"], second.Resources.Prompts);
        Assert.Equal("intro_2", second.Resources.Renamed["prompts/intro"]);

        // The same text again is reused, not copied once more.
        InstantiateResult third = await ws.Library.InstantiateAsync("Saludo", target, new InstantiateRequest { Params = (JsonObject)JsonNode.Parse("""{ "nombre": "Luis" }""")!, Prefix = "c" });
        Assert.Equal("intro_2", third.Steps[0].Properties["userPrompt"]!.GetValue<string>());
        Assert.Empty(third.Resources.Prompts);
        Assert.Equal(["prompts/intro_2"], third.Resources.Reused);
        Assert.Equal(["intro", "intro_2"], target.Workspace.ListPrompts());

        // The default fills in when the value is not given, and the same text as the package's is reused.
        InstantiateResult defaults = await ws.Library.InstantiateAsync("Saludo", target, new InstantiateRequest { Prefix = "d" });
        Assert.Equal("Hola mundo, bienvenido.", target.Workspace.ReadPrompt("intro_3"));
        Assert.Equal("intro_3", defaults.Steps[0].Properties["userPrompt"]!.GetValue<string>());
    }

    // ── Case 26: schemas ─────────────────────────────────────────────────────

    [Fact]
    public async Task A_schema_of_the_template_is_copied_reused_when_equal_and_renamed_when_different()
    {
        await using TestWorkspace ws = new();
        const string person = """{ "type": "object", "properties": { "name": { "type": "string" } }, "required": ["name"] }""";
        const string personSameMeaning = """{ "required": ["name"], "properties": { "name": { "type": "string" } }, "type": "object" }""";
        const string personOther = """{ "type": "object", "properties": { "name": { "type": "string" }, "age": { "type": "integer" } } }""";
        const string yaml = """
            template: Persona
            steps:
              - id: extrae
                type: LlmStep
                useConversationHistory: false
                outputSchema: Person
                userPrompt: dame los datos
              - id: usa
                type: LlmStep
                useConversationHistory: false
                inputSchema: Person
                userPrompt: usa los datos
            """;
        await ws.Library.CreateTemplateAsync("Persona", ContentFrom(ws, yaml, schemas: new Dictionary<string, string> { ["Person"] = person }));

        // Not in the package: copied.
        PackageSession empty = ws.NewPackage("empty");
        InstantiateResult copied = await ws.Library.InstantiateAsync("Persona", empty, new InstantiateRequest());
        Assert.Equal(["Person"], copied.Resources.Schemas);
        Assert.Equal(["Person"], empty.Workspace.ListSchemas());
        Assert.Equal("Person", copied.Steps[0].OutputSchema);

        // Equal content (even written differently): reused.
        PackageSession same = ws.NewPackage("same");
        await same.Workspace.SaveSchemaAsync("Person", personSameMeaning);
        InstantiateResult reused = await ws.Library.InstantiateAsync("Persona", same, new InstantiateRequest());
        Assert.Empty(reused.Resources.Schemas);
        Assert.Equal(["schemas/Person"], reused.Resources.Reused);
        Assert.Equal(personSameMeaning, same.Workspace.ReadSchema("Person"));

        // Other content: Person_2, and every reference of the fragment is rewritten.
        PackageSession different = ws.NewPackage("different");
        await different.Workspace.SaveSchemaAsync("Person", personOther);
        InstantiateResult renamed = await ws.Library.InstantiateAsync("Persona", different, new InstantiateRequest());
        Assert.Equal(["Person_2"], renamed.Resources.Schemas);
        Assert.Equal("Person_2", renamed.Resources.Renamed["schemas/Person"]);
        Assert.Equal("Person_2", renamed.Steps[0].OutputSchema);
        Assert.Equal("Person_2", renamed.Steps[1].InputSchema);
        Assert.Equal(personOther, different.Workspace.ReadSchema("Person"));
        Assert.Equal(["Person", "Person_2"], different.Workspace.ListSchemas());
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(person), JsonNode.Parse(different.Workspace.ReadSchema("Person_2"))));

        // Inserting the same template again reuses Person_2 (same content) instead of creating Person_3.
        InstantiateResult again = await ws.Library.InstantiateAsync("Persona", different, new InstantiateRequest { Prefix = "x" });
        Assert.Equal("Person_2", again.Steps[0].OutputSchema);
        Assert.Empty(again.Resources.Schemas);
        Assert.Equal(["schemas/Person_2"], again.Resources.Reused);
        Assert.Equal(["Person", "Person_2"], different.Workspace.ListSchemas());
    }

    // ── Case 27: roles and tools ─────────────────────────────────────────────

    [Fact]
    public async Task A_role_or_tool_the_package_lacks_is_a_warning_with_what_it_has_and_the_insertion_goes_ahead()
    {
        await using TestWorkspace ws = new();
        const string yaml = """
            template: Herramientas
            steps:
              - id: pregunta
                type: LlmStep
                useConversationHistory: false
                profileName: Escritor
                tools: [read_file, web_search]
                userPrompt: hola
              - id: raro
                type: PasoQueNoExiste
            """;
        await ws.Library.CreateTemplateAsync("Herramientas", ContentFrom(ws, yaml));
        ws.UseScriptedEnvironment("Otro");

        InstantiateResult result = await ws.Library.InstantiateAsync("Herramientas", ws.Main, new InstantiateRequest(), availableTools: ["read_file", "list_dir"]);

        Assert.Equal(["pregunta", "raro"], result.StepIds);
        Assert.Contains(result.Warnings, w => w.Contains("'Escritor'") && w.Contains("default") && w.Contains("Otro"));
        Assert.Contains(result.Warnings, w => w.Contains("'web_search'") && w.Contains("list_dir"));
        Assert.DoesNotContain(result.Warnings, w => w.Contains("'read_file'"));
        Assert.Contains(result.Warnings, w => w.Contains("PasoQueNoExiste"));

        // Without the tool listing the tools are not checked; with no roles configured the warning says so.
        PackageSession bare = ws.NewPackage("bare");
        InstantiateResult unchecked_ = await ws.Library.InstantiateAsync("Herramientas", bare, new InstantiateRequest());
        Assert.DoesNotContain(unchecked_.Warnings, w => w.Contains("web_search"));
        Assert.Contains(unchecked_.Warnings, w => w.Contains("'Escritor'") && w.Contains("(ninguno configurado)"));

        // The requirements are derived from the content.
        LibraryItemSummary summary = ws.Library.Get(LibraryKind.Template, "Herramientas");
        Assert.Equal(["Escritor"], summary.Requires!.Profiles);
        Assert.Equal(["read_file", "web_search"], summary.Requires.Tools);
    }

    // ── Case 28: save a selection as a template ──────────────────────────────

    private const string DemoWorkflow = """
        name: demo
        steps:
          - id: prepare
            type: ScriptStep
            script: |
              context.set("draft1", input);
              return input;
          - id: ask
            type: LlmStep
            profileName: default
            useConversationHistory: false
            systemPrompt: writer_system
            userPrompt: writer_prompt
            outputSchema: Story
          - id: loop
            type: LoopStep
            maxIterations: 4
            steps:
              - id: inner
                type: ScriptStep
                script: |
                  return context.get('draft1');
          - id: finish
            type: ScriptStep
            script: |
              return context.get("lastStory");
        """;

    private static async Task<PackageSession> DemoPackageAsync(TestWorkspace ws, string name = "demo")
    {
        PackageSession session = ws.NewPackage(name);
        session.Workspace.SaveWorkflow(DemoWorkflow);
        session.Workspace.SavePrompt("writer_system", "Eres escritor ${notAParam}.");
        session.Workspace.SavePrompt("writer_prompt", "Escribe sobre {{ input }}");
        await session.Workspace.SaveSchemaAsync("Story", """{ "type": "object", "properties": { "text": { "type": "string" } } }""");
        session.Workspace.SaveWorkflow(DemoWorkflow, new WorkflowLayout
        {
            Positions =
            {
                ["prepare"] = new LayoutPoint(100, 50), ["ask"] = new LayoutPoint(100, 150), ["loop"] = new LayoutPoint(100, 250),
                ["inner"] = new LayoutPoint(140, 290), ["finish"] = new LayoutPoint(100, 400)
            },
            Collapsed = ["loop"]
        });
        return session;
    }

    [Fact]
    public async Task The_dialog_proposes_candidates_for_a_range_of_siblings_and_accepting_one_turns_it_into_a_parameter_with_its_current_value_as_default()
    {
        await using TestWorkspace ws = new();
        PackageSession demo = await DemoPackageAsync(ws);

        TemplateSelectionInfo info = ws.Library.SuggestTemplateParameters(demo, ["finish", "prepare", "loop", "ask"]);

        Assert.Equal(["prepare", "ask", "loop", "finish"], info.StepIds);
        Assert.Equal(["prepare", "ask"], ws.Library.SuggestTemplateParameters(demo, ["ask", "prepare"]).StepIds);
        Assert.Equal(["Story"], info.Schemas);
        Assert.Equal(["writer_system", "writer_prompt"], info.Prompts);
        ParameterCandidate role = Assert.Single(info.Candidates, c => c.Kind == "profile");
        Assert.Equal("profileName:ask", role.Key);
        Assert.Equal("default", role.Value.GetValue<string>());
        Assert.True(role.Selected);
        Assert.Equal("perfil", role.SuggestedName);
        Assert.All(info.Candidates.Where(c => c.Kind != "profile"), c => Assert.False(c.Selected));
        ParameterCandidate key = Assert.Single(info.Candidates, c => c.Kind == "contextKey" && c.Key == "contextKey:draft1");
        Assert.Equal("draft1", key.Value.GetValue<string>());
        Assert.Contains(info.Candidates, c => c.Key == "contextKey:lastStory");
        Assert.Contains(info.Candidates, c => c.Key == "prompt:ask:systemPrompt" && c.Value.GetValue<string>() == "writer_system");
        Assert.Contains(info.Candidates, c => c.Key == "prompt:ask:userPrompt");
        Assert.Contains(info.Candidates, c => c.Key == "maxIterations:loop" && c.Value.GetValue<long>() == 4);
        Assert.Equal(info.Candidates.Count, info.Candidates.Select(c => c.SuggestedName).Distinct().Count());

        LibraryItemSummary saved = await ws.Library.CreateTemplateFromSelectionAsync(demo, new CreateTemplateRequest
        {
            Name = "Redactar",
            Description = "Prepara, escribe y cierra",
            StepIds = ["prepare", "ask", "loop", "finish"],
            Parameters =
            [
                new TemplateParameterChoice { Key = "profileName:ask", Name = "rol" },
                new TemplateParameterChoice { Key = "contextKey:draft1", Name = "claveBorrador", Description = "Dónde se guarda el borrador" },
                new TemplateParameterChoice { Key = "maxIterations:loop", Name = "vueltas" }
            ]
        });

        Assert.Equal(5, saved.Steps);
        Assert.Equal(["rol", "claveBorrador", "vueltas"], saved.Parameters);
        Assert.Equal(["rol"], saved.Requires!.ProfileParameters);
        TemplateDetail template = await ws.Library.GetTemplateAsync("Redactar");
        JsonObject properties = template.Parameters!["properties"]!.AsObject();
        Assert.Equal("default", properties["rol"]!["default"]!.GetValue<string>());
        Assert.Equal("profile", properties["rol"]!["x-editor"]!.GetValue<string>());
        Assert.Equal("draft1", properties["claveBorrador"]!["default"]!.GetValue<string>());
        Assert.Equal("Dónde se guarda el borrador", properties["claveBorrador"]!["description"]!.GetValue<string>());
        Assert.Equal(4L, properties["vueltas"]!["default"]!.GetValue<long>());
        Assert.Equal("integer", properties["vueltas"]!["type"]!.GetValue<string>());
        Assert.False(template.Parameters["additionalProperties"]!.GetValue<bool>());

        string yaml = YamlEmitter.EmitTemplate(template.Template);
        Assert.Contains("${{ params.rol }}", yaml);
        Assert.Contains("context.set(\"${{ params.claveBorrador }}\", input)", yaml);
        Assert.Contains("context.get('${{ params.claveBorrador }}')", yaml);
        Assert.Contains("maxIterations: \"${{ params.vueltas }}\"", yaml);
        Assert.Equal("return context.get(\"lastStory\");", template.Template.Steps[3].Properties["script"]!.GetValue<string>());

        // Carries the schema and the prompts the steps reference, and the layout relative to the top-left step.
        Assert.Equal(["Story"], template.Schemas);
        Assert.Equal(["writer_prompt", "writer_system"], template.Prompts);
        Assert.Equal(new LayoutPoint(0, 0), template.Layout!.Positions["prepare"]);
        Assert.Equal(new LayoutPoint(40, 240), template.Layout.Positions["inner"]);
        Assert.Equal(["loop"], template.Layout.Collapsed);

        // Inserting it with no values into another package reproduces the original steps exactly.
        PackageSession target = ws.NewPackage("target");
        InstantiateResult back = await ws.Library.InstantiateAsync("Redactar", target, new InstantiateRequest { X = 500, Y = 100 });
        WorkflowDocument original = ws.Reader.Read(DemoWorkflow).Document;
        Assert.Equal(YamlEmitter.Emit(original), YamlEmitter.Emit(new WorkflowDocument { Name = "demo", Steps = back.Steps.ToList() }));
        Assert.Equal(new LayoutPoint(500, 100), back.Layout.Positions["prepare"]);
        Assert.Equal(new LayoutPoint(540, 340), back.Layout.Positions["inner"]);
        Assert.Equal(["loop"], back.Layout.Collapsed);
        Assert.Equal("Escribe sobre {{ input }}", target.Workspace.ReadPrompt("writer_prompt"));
        Assert.Equal("Eres escritor ${notAParam}.", target.Workspace.ReadPrompt("writer_system"));

        // With values: the role and the key are the ones given.
        InstantiateResult custom = await ws.Library.InstantiateAsync("Redactar", ws.NewPackage("custom"), new InstantiateRequest
        {
            Params = (JsonObject)JsonNode.Parse("""{ "rol": "Escritor", "claveBorrador": "borrador9", "vueltas": 2 }""")!
        });
        Assert.Equal("Escritor", custom.Steps[1].Properties["profileName"]!.GetValue<string>());
        Assert.Contains("context.set(\"borrador9\", input)", custom.Steps[0].Properties["script"]!.GetValue<string>());
        Assert.Contains("context.get('borrador9')", custom.Steps[2].Containers!["steps"].Steps![0].Properties["script"]!.GetValue<string>());
        Assert.Equal(2L, custom.Steps[2].Properties["maxIterations"]!.GetValue<long>());
    }

    [Fact]
    public async Task A_single_step_brings_its_subtree_and_the_selection_rules_are_enforced()
    {
        await using TestWorkspace ws = new();
        PackageSession demo = await DemoPackageAsync(ws);

        TemplateSelectionInfo loop = ws.Library.SuggestTemplateParameters(demo, ["loop"]);
        Assert.Equal(["loop"], loop.StepIds);
        Assert.Contains(loop.Candidates, c => c.Key == "contextKey:draft1");
        Assert.DoesNotContain(loop.Candidates, c => c.Kind == "profile");

        // A nested step on its own is a valid selection (the subtree of a leaf is itself).
        Assert.Equal(["inner"], ws.Library.SuggestTemplateParameters(demo, ["inner"]).StepIds);

        Assert.Throws<InvalidTemplateSelectionException>(() => ws.Library.SuggestTemplateParameters(demo, ["prepare", "finish"]));
        Assert.Throws<InvalidTemplateSelectionException>(() => ws.Library.SuggestTemplateParameters(demo, ["prepare", "inner"]));
        Assert.Throws<InvalidTemplateSelectionException>(() => ws.Library.SuggestTemplateParameters(demo, ["ghost"]));
        Assert.Throws<InvalidTemplateSelectionException>(() => ws.Library.SuggestTemplateParameters(demo, []));

        // A name that is not valid, a key that is not a candidate, a repeated parameter.
        InvalidTemplateException bad = await Assert.ThrowsAsync<InvalidTemplateException>(() => ws.Library.CreateTemplateFromSelectionAsync(demo, new CreateTemplateRequest
        {
            Name = "Mal",
            StepIds = ["ask"],
            Parameters =
            [
                new TemplateParameterChoice { Key = "profileName:ask", Name = "id" },
                new TemplateParameterChoice { Key = "contextKey:nope", Name = "x" },
                new TemplateParameterChoice { Key = "prompt:ask:systemPrompt", Name = "x" }
            ]
        }));
        Assert.Contains(bad.Errors, e => e.Contains("'id'"));
        Assert.Contains(bad.Errors, e => e.Contains("contextKey:nope"));
        Assert.Contains(bad.Errors, e => e.Contains("repetido"));
        Assert.Empty(ws.Library.List(LibraryKind.Template));

        // The unsaved document sent by the editor wins over the working copy.
        WorkflowDocument edited = new() { Name = "demo", Steps = [new StepNode { Id = "fresh", Type = "ScriptStep", Properties = new JsonObject { ["script"] = "return 1;" } }] };
        Assert.Equal(["fresh"], ws.Library.SuggestTemplateParameters(demo, ["fresh"], edited).StepIds);

        // dependsOn is dropped (templates have none), with a warning.
        WorkflowDocument withDependency = ws.Reader.Read("name: d\nsteps:\n  - id: a\n    type: ScriptStep\n    script: x\n  - id: b\n    type: ScriptStep\n    dependsOn: [a]\n    script: y\n").Document;
        TemplateSelectionInfo dependency = ws.Library.SuggestTemplateParameters(demo, ["a", "b"], withDependency);
        Assert.Contains(dependency.Warnings, w => w.Contains("dependsOn"));
        await ws.Library.CreateTemplateFromSelectionAsync(demo, new CreateTemplateRequest { Name = "SinDependencias", StepIds = ["a", "b"], Document = withDependency });
        Assert.All((await ws.Library.GetTemplateAsync("SinDependencias")).Template.Steps, s => Assert.Null(s.DependsOn));

        // A name that exists needs overwrite.
        await Assert.ThrowsAsync<LibraryNameConflictException>(() => ws.Library.CreateTemplateFromSelectionAsync(demo, new CreateTemplateRequest { Name = "SinDependencias", StepIds = ["ask"] }));
        await ws.Library.CreateTemplateFromSelectionAsync(demo, new CreateTemplateRequest { Name = "SinDependencias", StepIds = ["ask"], Overwrite = true });
        Assert.Single((await ws.Library.GetTemplateAsync("SinDependencias")).Template.Steps);
    }

    [Fact]
    public async Task A_schema_the_package_does_not_have_is_a_warning_and_the_template_does_not_carry_it()
    {
        await using TestWorkspace ws = new();
        PackageSession demo = await DemoPackageAsync(ws);
        demo.Workspace.DeleteSchema("Story");

        TemplateSelectionInfo info = ws.Library.SuggestTemplateParameters(demo, ["ask"]);

        Assert.Empty(info.Schemas);
        Assert.Contains(info.Warnings, w => w.Contains("'Story'") && w.Contains("no existe en el paquete"));
        LibraryItemSummary saved = await ws.Library.CreateTemplateFromSelectionAsync(demo, new CreateTemplateRequest { Name = "SinSchema", StepIds = ["ask"] });
        Assert.Equal(["Story"], saved.Requires!.Schemas);
        Assert.Contains(Assert.IsType<TemplateDetail>(await ws.Library.GetTemplateAsync("SinSchema")).Warnings, w => w.Contains("'Story'"));
        Assert.Empty((await ws.Library.GetTemplateAsync("SinSchema")).Schemas);
    }

    // ── Case 29: the template changes after the insertion ────────────────────

    [Fact]
    public async Task Changing_a_template_after_inserting_it_leaves_the_package_alone_and_the_origin_says_it_changed()
    {
        await using TestWorkspace ws = new();
        await CreateConCuentoActualAsync(ws);
        PackageSession target = ws.NewPackage("target");
        InstantiateResult result = await ws.Library.InstantiateAsync("ConCuentoActual", target, new InstantiateRequest { Params = UsualParams });
        target.Workspace.SaveWorkflow(YamlEmitter.Emit(new WorkflowDocument { Name = "target", Steps = result.Steps.ToList() }));
        string workflowBefore = target.Workspace.ReadWorkflow();
        string promptBefore = target.Workspace.ReadPrompt("reviewer_prompt");

        // The manifest of the package records the origin (informative).
        JsonObject origin = Assert.IsType<JsonObject>(Assert.Single(target.Manifest.Templates!));
        Assert.Equal("ConCuentoActual", origin["template"]!.GetValue<string>());
        Assert.Equal(["contexto", "responder", "guardar"], origin["stepIds"]!.AsArray().Select(n => n!.GetValue<string>()));
        Assert.Matches("^[0-9a-f]{64}$", origin["sha256"]!.GetValue<string>());
        Assert.NotNull(origin["insertedAt"]);
        string manifestOnDisk = File.ReadAllText(Path.Combine(target.Workspace.Root, "manifest.json"));
        Assert.Contains("\"templates\"", manifestOnDisk);
        Assert.True(ws.Packages.HasChanges(target));
        ws.Packages.Save(target);
        Assert.Contains("\"sha256\"", PackageArchive.Read(ws.Packages.Export(target.PackageId).Content, ws.Reader).TryGetText(PackageFormat.ManifestEntry)!);

        TemplateOrigin unchanged = Assert.Single(ws.Library.TemplateOrigins(target.Manifest));
        Assert.Equal("unchanged", unchanged.Status);
        Assert.Equal(["contexto", "responder", "guardar"], unchanged.StepIds);

        // Rename and a new description do not count as a change.
        ws.Library.Rename(LibraryKind.Template, "ConCuentoActual", "ConCuento");
        Assert.Equal("unchanged", Assert.Single(ws.Library.TemplateOrigins(target.Manifest)).Status);

        // A real change does; the package is exactly as it was.
        TemplateDetail detail = await ws.Library.GetTemplateAsync("ConCuento");
        TemplateContent content = new()
        {
            Description = detail.Template.Description, Parameters = detail.Parameters, Steps = detail.Template.Steps, Layout = detail.Layout,
            Prompts = new Dictionary<string, string> { ["reviewer_prompt"] = "Otra revisión (${{ params.encabezado }})" }
        };
        await ws.Library.SaveTemplateAsync("ConCuento", content);
        TemplateOrigin changed = Assert.Single(ws.Library.TemplateOrigins(target.Manifest));
        Assert.Equal("changed", changed.Status);
        Assert.Equal(workflowBefore, target.Workspace.ReadWorkflow());
        Assert.Equal(promptBefore, target.Workspace.ReadPrompt("reviewer_prompt"));
        PackageSession fresh = ws.NewPackage("fresh");
        await ws.Library.InstantiateAsync("ConCuento", fresh, new InstantiateRequest { Params = UsualParams });
        Assert.Equal("Otra revisión (Petición)", fresh.Workspace.ReadPrompt("reviewer_prompt"));

        // And once deleted, it is missing; nothing in the package changes.
        ws.Library.Delete(LibraryKind.Template, "ConCuento");
        Assert.Equal("missing", Assert.Single(ws.Library.TemplateOrigins(target.Manifest)).Status);
        Assert.Equal(workflowBefore, target.Workspace.ReadWorkflow());
    }

    // ── Case 30: undoing an insertion ────────────────────────────────────────

    [Fact]
    public async Task The_resources_an_undone_insertion_leaves_in_the_package_show_up_as_orphans_in_the_validation()
    {
        await using TestWorkspace ws = new();
        ws.UseScriptedEnvironment();
        const string yaml = """
            template: ConRecursos
            steps:
              - id: extrae
                type: LlmStep
                useConversationHistory: false
                outputSchema: Person
                userPrompt: intro
            """;
        await ws.Library.CreateTemplateAsync("ConRecursos", ContentFrom(ws, yaml,
            new Dictionary<string, string> { ["intro"] = "Dame los datos" },
            new Dictionary<string, string> { ["Person"] = """{ "type": "object", "properties": { "name": { "type": "string" } } }""" }));
        WorkflowDocument before = new() { Name = "keep", Steps = [new StepNode { Id = "keep", Type = "ScriptStep", Properties = new JsonObject { ["script"] = "return input;" } }] };

        InstantiateResult result = await ws.Library.InstantiateAsync("ConRecursos", ws.Main, new InstantiateRequest());
        Assert.Equal(["Person"], result.Resources.Schemas);
        Assert.Equal(["intro"], result.Resources.Prompts);

        // The user undoes the insertion in the canvas: the document is back to what it was, the resources stay.
        ValidationResult orphaned = await ws.Validator.ValidateAsync(ws.Main, before);
        Assert.True(orphaned.Ok);
        Assert.Contains(orphaned.Warnings, w => w.Message.Contains("'Person'") && w.Message.Contains("huérfano"));
        Assert.Contains(orphaned.Warnings, w => w.Message.Contains("'intro'") && w.Message.Contains("huérfano"));

        // With the steps back in the document they are used.
        ValidationResult used = await ws.Validator.ValidateAsync(ws.Main, new WorkflowDocument { Name = "d", Steps = result.Steps.ToList() });
        Assert.True(used.Ok, string.Join(" | ", used.Errors.Select(e => e.Message)));
        Assert.DoesNotContain(used.Warnings, w => w.Message.Contains("huérfano"));
    }

    // ── Library operations on templates, and editing (RF-24, RF-25) ──────────

    [Fact]
    public async Task Templates_are_imported_exported_renamed_deleted_and_edited_like_any_library_item()
    {
        await using TestWorkspace ws = new();
        await CreateConCuentoActualAsync(ws);
        LibraryItemSummary original = ws.Library.Get(LibraryKind.Template, "ConCuentoActual");

        // Export and import elsewhere.
        ExportedPackage export = ws.Library.Export(LibraryKind.Template, "ConCuentoActual");
        await using (TestWorkspace elsewhere = new())
        {
            LibraryItemSummary imported = elsewhere.Library.Import(LibraryKind.Template, new MemoryStream(export.Content));
            Assert.Equal(original.Id, imported.Id);
            Assert.Equal(original.Sha256, imported.Sha256);
            Assert.Equal(3, imported.Steps);
            Assert.Throws<LibraryNameConflictException>(() => elsewhere.Library.Import(LibraryKind.Template, new MemoryStream(export.Content)));
            // A configuration is not a template.
            Assert.Throws<InvalidPackageException>(() => elsewhere.Library.Import(LibraryKind.Config, new MemoryStream(export.Content)));
        }

        // An imported zip whose template.yaml breaks the rules is refused with nothing written.
        PackageContents broken = new(PackageManifest.Create("Roto", PackageFormat.KindTemplate));
        broken.SetText(PackageFormat.TemplateEntry, "template: Roto\nsteps:\n  - id: a\n    type: ScriptStep\n    script: '${{ params.zzz }}'\n");
        byte[] brokenZip = PackageArchive.Write(broken);
        InvalidPackageException refused = Assert.Throws<InvalidPackageException>(() => ws.Library.Import(LibraryKind.Template, new MemoryStream(brokenZip)));
        Assert.Equal("invalid-template", refused.Code);
        Assert.Contains("zzz", refused.Message);
        PackageContents unreadable = new(PackageManifest.Create("Ilegible", PackageFormat.KindTemplate));
        unreadable.SetText(PackageFormat.TemplateEntry, "template: [unclosed\n");
        Assert.Equal("invalid-template", Assert.Throws<InvalidPackageException>(() => ws.Library.Import(LibraryKind.Template, new MemoryStream(PackageArchive.Write(unreadable)))).Code);
        Assert.Equal(["ConCuentoActual"], ws.Library.List(LibraryKind.Template).Select(i => i.Name));

        // Edit the content (RF-25): same id and creation date, new steps and a resource.
        TemplateDetail detail = await ws.Library.GetTemplateAsync("ConCuentoActual");
        TemplateContent content = new()
        {
            Description = "Descripción nueva", Parameters = detail.Parameters, Steps = detail.Template.Steps.Take(2).ToList(),
            Prompts = new Dictionary<string, string> { ["reviewer_prompt"] = "x", ["extra"] = "y" },
            Schemas = new Dictionary<string, string> { ["S"] = """{ "type": "object" }""" }
        };
        LibraryItemSummary edited = await ws.Library.SaveTemplateAsync("ConCuentoActual", content);
        Assert.Equal(original.Id, edited.Id);
        Assert.Equal(2, edited.Steps);
        Assert.Equal("Descripción nueva", edited.Description);
        Assert.NotEqual(original.Sha256, edited.Sha256);
        Assert.Equal(["extra", "reviewer_prompt"], (await ws.Library.GetTemplateAsync("ConCuentoActual")).Prompts);
        InvalidTemplateException invalid = await Assert.ThrowsAsync<InvalidTemplateException>(() => ws.Library.SaveTemplateAsync("ConCuentoActual", new TemplateContent()));
        Assert.Contains(invalid.Errors, e => e.Contains("ningún step"));
        InvalidTemplateException badSchema = await Assert.ThrowsAsync<InvalidTemplateException>(() => ws.Library.SaveTemplateAsync("ConCuentoActual", new TemplateContent
        {
            Steps = detail.Template.Steps.Take(1).ToList(), Parameters = detail.Parameters, Schemas = new Dictionary<string, string> { ["Bad"] = "[1]" }
        }));
        Assert.Contains(badSchema.Errors, e => e.Contains("'Bad'"));
        await Assert.ThrowsAsync<LibraryItemNotFoundException>(() => ws.Library.SaveTemplateAsync("Nope", content));
        await Assert.ThrowsAsync<LibraryNameConflictException>(() => ws.Library.CreateTemplateAsync("ConCuentoActual", content));

        // Rename: file, manifest and the `template:` key; the content is the same.
        string hash = ws.Library.Get(LibraryKind.Template, "ConCuentoActual").Sha256!;
        LibraryItemSummary renamed = ws.Library.Rename(LibraryKind.Template, "ConCuentoActual", "ConCuento");
        Assert.Equal("ConCuento", renamed.Name);
        Assert.Equal(hash, renamed.Sha256);
        TemplateDetail afterRename = await ws.Library.GetTemplateAsync("ConCuento");
        Assert.Equal("ConCuento", afterRename.Template.Name);
        Assert.Equal("ConCuento", afterRename.Manifest.Name);

        Assert.True(ws.Library.Delete(LibraryKind.Template, "ConCuento"));
        Assert.Empty(ws.Library.List(LibraryKind.Template));
        Assert.False(ws.Library.Delete(LibraryKind.Template, "ConCuento"));
    }

    [Fact]
    public async Task Template_zips_are_deterministic_and_inserting_into_a_read_only_package_is_refused()
    {
        await using TestWorkspace ws = new();
        await CreateConCuentoActualAsync(ws);
        byte[] bytes = ws.Library.Export(LibraryKind.Template, "ConCuentoActual").Content;
        PackageContents read = PackageArchive.Read(bytes, ws.Reader);
        Assert.Equal(bytes, PackageArchive.Write(read, ws.Reader));

        using PackageStore second = ws.NewStore();
        PackageSession readOnly = second.Open(ws.Id).Session!;
        Assert.True(readOnly.ReadOnly);
        await Assert.ThrowsAsync<PackageReadOnlyException>(() => ws.Library.InstantiateAsync("ConCuentoActual", readOnly, new InstantiateRequest { Params = UsualParams }));
        Assert.Empty(readOnly.Workspace.ListPrompts());
    }

    [Fact]
    public async Task The_layout_of_a_template_moves_to_the_requested_corner_with_the_new_ids()
    {
        await using TestWorkspace ws = new();
        WorkflowLayout layout = new()
        {
            Positions = { ["contexto"] = new LayoutPoint(300, 200), ["responder"] = new LayoutPoint(300, 320), ["ghost"] = new LayoutPoint(0, 0) },
            Collapsed = ["responder"]
        };
        await CreateConCuentoActualAsync(ws, layout: layout);

        InstantiateResult result = await ws.Library.InstantiateAsync("ConCuentoActual", ws.Main, new InstantiateRequest
        {
            Params = UsualParams, Prefix = "x", X = 10, Y = 20
        });

        Assert.Equal(new LayoutPoint(10, 20), result.Layout.Positions["x_contexto"]);
        Assert.Equal(new LayoutPoint(10, 140), result.Layout.Positions["x_responder"]);
        Assert.False(result.Layout.Positions.ContainsKey("x_guardar"));
        Assert.Equal(2, result.Layout.Positions.Count);
        Assert.Equal(["x_responder"], result.Layout.Collapsed);

        // A template with no layout gives an empty one (the frontend lays the steps out).
        await ws.Library.CreateTemplateAsync("Plana", ContentFrom(ws, "template: Plana\nsteps:\n  - id: a\n    type: ScriptStep\n    script: x\n"));
        Assert.Empty((await ws.Library.InstantiateAsync("Plana", ws.Main, new InstantiateRequest())).Layout.Positions);
    }
}
