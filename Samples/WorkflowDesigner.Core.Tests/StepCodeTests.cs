using AITaskAgent.CSharp;
using System.Reflection;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using WorkflowDesigner.Core.Catalog;
using WorkflowDesigner.Core.Documents;
using WorkflowDesigner.Core.Engine;
using WorkflowDesigner.Core.Execution;

namespace WorkflowDesigner.Core.Tests;

/// <summary>
/// The code steps (<c>ScriptStep</c>, <c>CSharpStep</c>) as the designer shows them (2026-11-17): what their code logs and reports becomes
/// run events of the step, their code is checked without saving it, and their help topics say only what the engine does.
/// </summary>
public sealed partial class StepCodeTests
{
    private static StepNode CSharp(string id, string code, int? maxRetries = null) => new()
    {
        Id = id,
        Type = "CSharpStep",
        Properties = maxRetries == null ? new JsonObject { ["code"] = code } : new JsonObject { ["code"] = code, ["maxRetries"] = maxRetries },
    };

    private static StepNode Script(string id, string script) => new()
    {
        Id = id,
        Type = "ScriptStep",
        Properties = new JsonObject { ["script"] = script, ["timeoutMs"] = 20000 },
    };

    private static WorkflowDocument Document(params StepNode[] steps) => new() { Name = "code", Steps = [.. steps] };

    private static async Task<(RunInfo Info, List<RunEventDto> Events)> RunAsync(TestWorkspace ws, WorkflowDocument document, JsonNode? input = null)
    {
        ws.Store.SaveWorkflow(YamlEmitter.Emit(document));
        string runId = await ws.Runs.StartAsync(new RunRequest { PackageId = ws.Id, Input = input, ExecTrusted = true });
        RunInfo info = await ws.Runs.WaitAsync(runId).WaitAsync(TimeSpan.FromSeconds(90));
        (IReadOnlyList<RunEventDto> replay, RunEventReader reader) = ws.Runs.GetEvents(runId)!.Subscribe(0);
        reader.Dispose();
        return (info, [.. replay]);
    }

    private static List<(string? Level, string? Message, string? Source)> Logs(IEnumerable<RunEventDto> events, string stepId)
        => [.. events.Where(e => e.Type == RunEventTypes.Log && e.StepId == stepId).Select(e => (e.Level, e.Message, e.Data?["source"]?.GetValue<string>()))];

    private static List<(string? Message, int? Current, int? Total, string? EventType)> Progress(IEnumerable<RunEventDto> events, string stepId)
        => [.. events.Where(e => e.Type == RunEventTypes.StepProgress && e.StepId == stepId)
            .Select(e => (e.Message, e.Data!["current"]?.GetValue<int>(), e.Data["total"]?.GetValue<int>(), e.Data["eventType"]?.GetValue<string>()))];

    // ── Run events ───────────────────────────────────────────────────────────

    [Fact]
    public async Task What_a_csharp_step_logs_and_reports_are_run_events_of_the_step()
    {
        await using TestWorkspace ws = new();
        (RunInfo info, List<RunEventDto> events) = await RunAsync(ws, Document(CSharp("carga", """
            call.Log("empiezo");
            call.Log("cuidado", Microsoft.Extensions.Logging.LogLevel.Warning);
            call.Log("mal", Microsoft.Extensions.Logging.LogLevel.Error);
            call.Log("oculto", Microsoft.Extensions.Logging.LogLevel.Debug);
            call.Progress("mitad", 1, 2);
            await call.ProgressAsync("fin", 2, 2, "import.fila");
            await call.Context.SendEventAsync(new AITaskAgent.Observability.Events.StepProgressEvent
            {
                StepName = call.StepName, EventType = "import.resumen", Message = "resumen",
                Metadata = new Dictionary<string, object?> { ["origen"] = "csv" },
            });
            return call.Ok("ok");
            """)));

        Assert.True(info.Status == RunStatuses.Completed, info.Error);
        Assert.Equal(
            [(RunEventLevels.Info, "empiezo", "csharp"), (RunEventLevels.Warning, "cuidado", "csharp"), (RunEventLevels.Error, "mal", "csharp")],
            Logs(events, "carga"));
        Assert.Equal(
            [("mitad", 1, 2, "progress"), ("fin", 2, 2, "import.fila"), ("resumen", null, null, "import.resumen")],
            Progress(events, "carga"));
        Assert.All(events.Where(e => e.Type == RunEventTypes.StepProgress), e => Assert.Equal(RunEventLevels.Info, e.Level));
        Assert.DoesNotContain(events, e => e.Message?.Contains("oculto", StringComparison.Ordinal) == true);

        // In the order the code wrote them, between the step's own started and completed.
        List<string> order = [.. events.Where(e => e.StepId == "carga").Select(e => e.Type)];
        Assert.Equal(
            [
                RunEventTypes.StepStarted, RunEventTypes.Log, RunEventTypes.Log, RunEventTypes.Log,
                RunEventTypes.StepProgress, RunEventTypes.StepProgress, RunEventTypes.StepProgress, RunEventTypes.StepCompleted,
            ],
            order);
    }

    [Fact]
    public async Task What_a_script_step_logs_and_reports_are_run_events_of_the_step()
    {
        await using TestWorkspace ws = new();
        (RunInfo info, List<RunEventDto> events) = await RunAsync(ws, Document(Script("lote", """
            log('empiezo', { n: 2 });
            console.warn('cuidado');
            console.error('mal');
            console.debug('oculto');
            progress('mitad', 1, 2);
            progress('fin');
            return 'ok';
            """)));

        Assert.True(info.Status == RunStatuses.Completed, info.Error);
        Assert.Equal(
            [
                (RunEventLevels.Info, "[ScriptStep lote] empiezo {\"n\":2}", "script"),
                (RunEventLevels.Warning, "[ScriptStep lote] cuidado", "script"),
                (RunEventLevels.Error, "[ScriptStep lote] mal", "script"),
            ],
            Logs(events, "lote"));
        Assert.Equal([("mitad", 1, 2, "progress"), ("fin", null, null, "progress")], Progress(events, "lote"));
        Assert.DoesNotContain(events, e => e.Message?.Contains("oculto", StringComparison.Ordinal) == true);
        Assert.Equal(
            [
                RunEventTypes.StepStarted, RunEventTypes.Log, RunEventTypes.Log, RunEventTypes.Log,
                RunEventTypes.StepProgress, RunEventTypes.StepProgress, RunEventTypes.StepCompleted,
            ],
            events.Where(e => e.StepId == "lote").Select(e => e.Type));
    }

    [Fact]
    public async Task A_failing_script_leaves_an_error_log_line_and_a_failed_step_completed()
    {
        await using TestWorkspace ws = new();
        (RunInfo info, List<RunEventDto> events) = await RunAsync(ws, Document(Script("boom", "progress('antes'); throw new Error('kaput');")));

        Assert.Equal(RunStatuses.Failed, info.Status);
        Assert.Equal([("antes", null, null, "progress")], Progress(events, "boom"));
        Assert.Contains(events, e => e.Type == RunEventTypes.Log && e.Level == RunEventLevels.Error
            && e.Message!.Contains("ScriptStep 'boom' failed: script error: Error: kaput", StringComparison.Ordinal));
        RunEventDto completed = Assert.Single(events, e => e.Type == RunEventTypes.StepCompleted && e.StepId == "boom");
        Assert.False(completed.Data!["success"]!.GetValue<bool>());
    }

    [Fact]
    public async Task The_loop_examples_of_the_help_run_and_the_retry_example_ends_on_the_third_attempt()
    {
        await using TestWorkspace ws = new();
        JsonNode input = JsonNode.Parse("""{ "ficheros": ["a.txt", "b.md", "c"] }""")!;
        (RunInfo info, List<RunEventDto> events) = await RunAsync(ws, Document(
            Script("js", """
                var hechos = [];
                for (var i = 0; i < input.ficheros.length; i++) {
                  var fichero = input.ficheros[i];
                  progress('Procesando ' + fichero, i + 1, input.ficheros.length);
                  hechos.push({ fichero: fichero, extension: path.extname(fichero), id: hash.sha1(fichero) });
                }
                context.set('procesados', hechos.length);
                log('Terminado', { total: hechos.length });
                return hechos.map(function (h) { return h.fichero; });
                """),
            CSharp("cs", """
                var ficheros = call.InputAs<List<string>>() ?? new List<string>();
                var hechos = new List<object>();
                for (int i = 0; i < ficheros.Count; i++)
                {
                    call.CancellationToken.ThrowIfCancellationRequested();
                    call.Progress($"Procesando {ficheros[i]}", i + 1, ficheros.Count);
                    await Task.Delay(10, call.CancellationToken);
                    hechos.Add(new { fichero = ficheros[i], extension = System.IO.Path.GetExtension(ficheros[i]) });
                }

                call.Set("procesados", hechos.Count + call.Get<int>("procesados"));
                call.Log($"Terminado: {hechos.Count} ficheros");
                return call.Ok(hechos);
                """),
            CSharp("reintento", """
                if (call.Attempt > 1)
                {
                    call.Log($"Intento {call.Attempt}; el anterior falló con: {call.LastResult?.Error?.Message}");
                }

                int n = call.Get<int>("visitas") + 1;
                call.Set("visitas", n);
                return n < 3 ? call.Fail("Aún no") : call.Ok(new { visitas = n, procesados = call.Get<int>("procesados") });
                """, maxRetries: 3)), input);

        Assert.True(info.Status == RunStatuses.Completed, info.Error);
        Assert.Equal(3, info.Result!["visitas"]!.GetValue<int>());
        Assert.Equal(6, info.Result["procesados"]!.GetValue<int>());
        Assert.Equal(
            [("Procesando a.txt", 1, 3, "progress"), ("Procesando b.md", 2, 3, "progress"), ("Procesando c", 3, 3, "progress")],
            Progress(events, "js"));
        Assert.Equal(Progress(events, "js"), Progress(events, "cs"));
        Assert.Equal([(RunEventLevels.Info, "[ScriptStep js] Terminado {\"total\":3}", "script")], Logs(events, "js"));
        Assert.Equal([(RunEventLevels.Info, "Terminado: 3 ficheros", "csharp")], Logs(events, "cs"));
        Assert.Equal(
            ["Intento 2; el anterior falló con: Aún no", "Intento 3; el anterior falló con: Aún no"],
            Logs(events, "reintento").Select(l => l.Message));
    }

    // ── Checking the code of one step ────────────────────────────────────────

    [Fact]
    public async Task The_code_of_a_csharp_step_is_checked_over_the_unit_with_lines_and_columns_of_its_own_text()
    {
        await using TestWorkspace ws = new();
        ws.Store.SaveSharedCSharp("public static class Textos\n{\n    public static string Titulo(string t) => t.ToUpperInvariant();\n}\n");
        CodeCompletion code = new(ws.Options);

        CodeCheckResult good = await code.CheckCSharpStepAsync(ws.Main, "s", "return call.Ok(Textos.Titulo(call.InputAs<string>() ?? \"\"));");
        CodeCheckResult bad = await code.CheckCSharpStepAsync(ws.Main, "s", "var a = 1;\nint b = \"s\";\nreturn call.Ok(a + b);");
        CodeCheckResult noReturn = await code.CheckCSharpStepAsync(ws.Main, "s", "var a = 1;");
        CodeCheckResult console = await code.CheckCSharpStepAsync(ws.Main, "s", "System.Console.WriteLine(\"x\");\nreturn call.Ok();");
        CodeCheckResult escapes = await code.CheckCSharpStepAsync(ws.Main, "s", "return call.Ok();\n}\npublic class Other { }\npublic static void M()\n{");

        Assert.True(good.Ok, string.Join("\n", good.Diagnostics.Select(d => d.Message)));
        Assert.Empty(good.Diagnostics);
        Assert.False(bad.Ok);
        CodeCheckDiagnostic error = Assert.Single(bad.Diagnostics, d => d.Severity == "error");
        Assert.Equal(("CS0029", 2, 9, null), (error.Code, error.Line, error.Column, error.File));
        Assert.False(noReturn.Ok);
        Assert.Contains(noReturn.Diagnostics, d => d.Severity == "error" && d.Line == null && d.Message.Contains("does every path of the code return an IStepResult?", StringComparison.Ordinal));
        Assert.False(console.Ok);
        Assert.Contains(console.Diagnostics, d => d.Severity == "error" && d.Line == 1);
        Assert.False(escapes.Ok);
        Assert.Contains(escapes.Diagnostics, d => d.Code == "WFCS008");
        Assert.False(Directory.Exists(ws.DataPath("csharp-cache")) && Directory.GetFiles(ws.DataPath("csharp-cache")).Length > 0, "a check caches nothing");
    }

    [Fact]
    public async Task A_broken_shared_file_is_an_error_of_the_step_check_that_names_the_file()
    {
        await using TestWorkspace ws = new();
        ws.Store.SaveSharedCSharp("public static class A\n{\n    public static int X() => nope;\n}\n");

        CodeCheckResult result = await new CodeCompletion(ws.Options).CheckCSharpStepAsync(ws.Main, "s", "return call.Ok();");

        Assert.False(result.Ok);
        CodeCheckDiagnostic error = Assert.Single(result.Diagnostics, d => d.Severity == "error");
        Assert.Equal(("CS0103", "csharp/shared.cs", null), (error.Code, error.File, error.Line));
        Assert.EndsWith("(línea 3)", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_code_of_a_script_step_is_checked_in_the_run_bundle_with_lines_and_columns_of_its_own_text()
    {
        await using TestWorkspace ws = new();
        ws.Store.SaveScript("textos", "exports.titulo = function (t) { return t.toUpperCase(); };");
        ws.Store.SaveScript("rota", "exports.x = function ( {");
        CodeCompletion code = new(ws.Options);

        CodeCheckResult good = await code.CheckJavaScriptStepAsync(ws.Main, "s", "progress('x', 1, 2);\nreturn require('textos').titulo(input);");
        CodeCheckResult second = await code.CheckJavaScriptStepAsync(ws.Main, "s", "var a = 1;\nreturn (a;\n");
        CodeCheckResult first = await code.CheckJavaScriptStepAsync(ws.Main, "s", "return (1;");
        CodeCheckResult empty = await code.CheckJavaScriptStepAsync(ws.Main, "s", "  \n");
        CodeCheckResult escapes = await code.CheckJavaScriptStepAsync(ws.Main, "s", "return 1; }; globalThis.x = function () {");

        // The package's other library does not compile: a warning with its file, never an error of the step.
        Assert.True(good.Ok, string.Join("\n", good.Diagnostics.Select(d => d.Message)));
        CodeCheckDiagnostic other = Assert.Single(good.Diagnostics);
        Assert.Equal(("warning", "scripts/rota.js", "script_syntax"), (other.Severity, other.File, other.Code));
        Assert.Null(good.Exports);

        CodeCheckDiagnostic onSecond = Assert.Single(second.Diagnostics, d => d.Severity == "error");
        Assert.Equal(("script_syntax", 2, 10, null), (onSecond.Code, onSecond.Line, onSecond.Column, onSecond.File));
        CodeCheckDiagnostic onFirst = Assert.Single(first.Diagnostics, d => d.Severity == "error");
        Assert.Equal(("script_syntax", 1, 10), (onFirst.Code, onFirst.Line, onFirst.Column));
        Assert.Equal("script_empty", Assert.Single(empty.Diagnostics).Code);
        Assert.False(empty.Ok);
        Assert.False(escapes.Ok);
    }

    [Fact]
    public async Task With_the_uses_of_the_step_the_check_adds_the_hints_of_the_validation()
    {
        await using TestWorkspace ws = new();
        ws.Store.SaveScript("textos", "exports.titulo = function (t) { return t; };");
        CodeCompletion code = new(ws.Options);
        const string script = "var t = require('textos');\nreturn host.file.readText('a.txt');";

        CodeCheckResult none = await code.CheckJavaScriptStepAsync(ws.Main, "s", script);
        CodeCheckResult undeclared = await code.CheckJavaScriptStepAsync(ws.Main, "s", script, uses: []);
        CodeCheckResult declared = await code.CheckJavaScriptStepAsync(ws.Main, "s", script, uses: ["textos"], allow: ["file.readText"]);
        CodeCheckResult unknown = await code.CheckJavaScriptStepAsync(ws.Main, "s", script, uses: ["ghost"]);
        CodeCheckResult escapes = await code.CheckJavaScriptStepAsync(ws.Main, "s", "return 1; }; globalThis.x = function () {");

        Assert.Empty(none.Diagnostics);
        Assert.True(undeclared.Ok);
        Assert.Equal(
            [("script_host_call_not_allowed", 2), ("script_require_not_declared", 1)],
            undeclared.Diagnostics.Select(d => (d.Code!, d.Line!.Value)).Order());
        // Declared, but the package does not ask for the host function: the validation's «not granted» warning.
        Assert.Equal(["script_host_function_not_granted"], declared.Diagnostics.Select(d => d.Code));
        Assert.False(unknown.Ok);
        Assert.Contains(unknown.Diagnostics, d => d.Severity == "error" && d.Code == "script_library_unknown");
        // The bundle compiles, but the script left its function: the load's shape check refuses it, as a run would.
        Assert.False(escapes.Ok);
        Assert.Contains("A script must be a function body.", Assert.Single(escapes.Diagnostics).Message, StringComparison.Ordinal);
    }

    // ── Help ─────────────────────────────────────────────────────────────────

    private static readonly StepCatalog Catalog = StepCatalog.Create(new WorkflowDesignerOptions { Workspace = Path.GetTempPath() });

    [Fact]
    public void The_code_steps_have_a_help_topic_and_the_catalog_names_it()
    {
        Assert.Equal("step.ScriptStep", HelpTopics.ScriptStep);
        Assert.Equal("step.CSharpStep", HelpTopics.CSharpStep);
        Assert.Contains(HelpTopics.ScriptStep, HelpTopics.All());
        Assert.Contains(HelpTopics.CSharpStep, HelpTopics.All());
        Assert.Equal(HelpTopics.ScriptStep, HelpTopics.ForStep("ScriptStep"));
        Assert.Equal(HelpTopics.CSharpStep, HelpTopics.ForStep("CSharpStep"));
        Assert.Null(HelpTopics.ForStep("LlmStep"));
        Assert.Null(HelpTopics.ForStep("../x"));
        Assert.StartsWith("# ScriptStep", HelpTopics.Read(HelpTopics.ScriptStep), StringComparison.Ordinal);
        Assert.StartsWith("# CSharpStep", HelpTopics.Read(HelpTopics.CSharpStep), StringComparison.Ordinal);

        Assert.Equal(
            [("CSharpStep", HelpTopics.CSharpStep), ("ScriptStep", HelpTopics.ScriptStep)],
            Catalog.Catalog.Steps.Where(s => s.Help != null).Select(s => (s.Tag, s.Help!)).Order());
    }

    [Theory]
    [InlineData("ScriptStep")]
    [InlineData("CSharpStep")]
    public void The_help_of_a_code_step_names_every_property_of_the_step_and_has_the_sections_the_dialog_needs(string tag)
    {
        string help = HelpTopics.Read(HelpTopics.ForStep(tag))!;
        StepTypeDto step = Assert.Single(Catalog.Catalog.Steps, s => s.Tag == tag);

        // The properties table: one row per configurable property of the step, and no row for a property it does not have.
        string table = Section(help, "## Propiedades del step que afectan al código");
        HashSet<string> documented = [.. PropertyRow().Matches(table).Select(m => m.Groups[1].Value)];
        HashSet<string> real = [.. ((JsonObject)step.Parameters["properties"]!).Select(p => p.Key)];
        Assert.Empty(documented.Except(real));
        Assert.Empty(real.Except(documented).Except(["displayStart", "displayEnd", "enrichable"]));

        foreach (string heading in new[]
                 {
                     "## Qué es el código", "## La entrada y las variables del pipeline", "## Log y eventos: lo que verás mientras se ejecuta",
                     "### Escribir en el log", "### Informar del progreso", "### Fuera del diseñador", "## Reintentos, tiempo y cancelación",
                     "## Ejemplos", "## Errores frecuentes",
                 })
        {
            Assert.Contains("\n" + heading + "\n", help, StringComparison.Ordinal);
        }

        // The run events the section promises are the ones the mapper emits.
        Assert.Contains($"`{RunEventTypes.StepProgress}`", help, StringComparison.Ordinal);
        Assert.Contains("`data.current", help, StringComparison.Ordinal);
        Assert.Contains("`data.total", help, StringComparison.Ordinal);
        Assert.Contains($"data.source: \"{(tag == "ScriptStep" ? RunLogForwarder.ScriptSource : RunLogForwarder.CSharpSource)}\"", help, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Every_csharp_example_of_the_help_compiles_as_the_code_of_a_step()
    {
        await using TestWorkspace ws = new();
        List<string> blocks = [.. Fence("csharp").Matches(HelpTopics.Read(HelpTopics.CSharpStep)!).Select(m => m.Groups[1].Value)];
        List<string> shared = [.. blocks.Where(b => b.StartsWith("// csharp/shared.cs", StringComparison.Ordinal))];
        List<string> bodies = [.. blocks.Except(shared)];
        ws.Store.SaveSharedCSharp(string.Join("\n", shared));
        CodeCompletion code = new(ws.Options);

        Assert.NotEmpty(shared);
        Assert.True(bodies.Count >= 10, $"{bodies.Count} examples");
        foreach (string body in bodies)
        {
            CodeCheckResult result = await code.CheckCSharpStepAsync(ws.Main, "ejemplo", body);
            Assert.True(result.Ok, body + "\n→ " + string.Join("\n", result.Diagnostics.Select(d => $"{d.Line}: {d.Message}")));
        }
    }

    [Fact]
    public async Task Every_javascript_example_of_the_help_compiles_as_the_code_of_a_step_or_a_library()
    {
        await using TestWorkspace ws = new();
        List<string> blocks = [.. Fence("javascript").Matches(HelpTopics.Read(HelpTopics.ScriptStep)!).Select(m => m.Groups[1].Value)];
        CodeCompletion code = new(ws.Options);

        Assert.True(blocks.Count >= 10, $"{blocks.Count} examples");
        Assert.Contains(blocks, b => b.StartsWith("// scripts/", StringComparison.Ordinal));
        foreach (string block in blocks)
        {
            CodeCheckResult result = block.StartsWith("// scripts/", StringComparison.Ordinal)
                ? await code.CheckJavaScriptAsync(ws.Main, "textos", block, function: null)
                : await code.CheckJavaScriptStepAsync(ws.Main, "ejemplo", block);
            Assert.True(result.Ok, block + "\n→ " + string.Join("\n", result.Diagnostics.Select(d => $"{d.Line}: {d.Message}")));
        }
    }

    [Fact]
    public void Every_member_of_the_call_of_a_csharp_step_has_a_meaning_and_the_table_names_only_members_that_exist()
    {
        HashSet<string> members = [.. typeof(StepCall)
            .GetMembers(BindingFlags.Public | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly)
            .Where(m => m is PropertyInfo or FieldInfo || m is MethodInfo { IsSpecialName: false })
            .Select(m => m.Name)];

        Assert.Empty(members.Except(StepCodeDocs.CSharpMeanings.Keys));
        Assert.Empty(StepCodeDocs.CSharpMeanings.Keys.Except(members));
        Assert.All(StepCodeDocs.CSharpMeanings.Values, m => Assert.False(string.IsNullOrWhiteSpace(m)));
        Assert.Equal("AITaskAgent.CSharp.StepCall", StepCodeDocs.StepCallType);
    }

    [Fact]
    public async Task The_completion_of_call_offers_the_progress_methods_with_their_spanish_meaning()
    {
        const string text = "call.";
        CSharpCompletionList list = await new CodeCompletion(new WorkflowDesignerOptions { Workspace = Path.GetTempPath() })
            .CompleteCSharpAsync(null, new CSharpCompletionRequest(text, text.Length, "s"));

        Dictionary<string, string?> items = list.Items.ToDictionary(i => i.Label, i => i.Documentation, StringComparer.Ordinal);
        Assert.Equal(StepCodeDocs.CSharpMeaning("Progress"), items["Progress"]);
        Assert.Equal(StepCodeDocs.CSharpMeaning("ProgressAsync"), items["ProgressAsync"]);
        Assert.Equal(StepCodeDocs.CSharpMeaning("Log"), items["Log"]);
    }

    /// <summary>The text of a <c>##</c> section, up to the next heading of the same level.</summary>
    private static string Section(string markdown, string heading)
    {
        int start = markdown.IndexOf("\n" + heading + "\n", StringComparison.Ordinal);
        Assert.True(start >= 0, $"no section «{heading}»");
        int end = markdown.IndexOf("\n## ", start + heading.Length, StringComparison.Ordinal);
        return end < 0 ? markdown[start..] : markdown[start..end];
    }

    private static Regex Fence(string language) => new("```" + language + @"\r?\n(.*?)\r?\n```", RegexOptions.Singleline);

    [GeneratedRegex(@"^\| `([A-Za-z]+)` \|", RegexOptions.Multiline)]
    private static partial Regex PropertyRow();
}
