using Microsoft.Extensions.DependencyInjection;
using System.Text.Json.Nodes;
using WorkflowDesigner.Core.Documents;
using WorkflowDesigner.Core.Execution;
using WorkflowDesigner.Core.Packages;
using WorkflowDesigner.Core.Validation;

namespace WorkflowDesigner.Core.Tests;

/// <summary>
/// The example workspace shipped in <c>Samples/WorkflowDesignerWeb/workspace</c> (the AdvancedLlmPipeline sample as
/// YAML): it validates with its real environment, survives a read/emit/read round-trip, and runs every route against
/// the LLM double. No real LLM.
/// </summary>
public sealed class AdvancedStoryWorkspaceTests
{
    private const string Workflow = "advanced-story";

    private static readonly string[] Roles =
        ["IntentionAnalyzer", "Outliner", "Writers", "Critic", "Rewriter", "Publisher", "StoryReviewer", "QuestionsAssistant"];

    /// <summary>
    /// Copies the flat sample workspace into the test one and migrates it (case 19): <c>advanced-story</c> and
    /// <c>ask-and-continue</c> become packages. The sample's environment only when asked (keys stay as ${VAR}); with
    /// <paramref name="scripted"/> the package's saved configuration is the LLM double's. Returns the package id.
    /// </summary>
    private static string Migrate(TestWorkspace ws, string name, bool withEnvironment, bool scripted = false)
    {
        // The repository example is now packages (workspace-src/ + zips); the flat layout is rebuilt from the sources.
        ExampleSources.CopyFlat(ws.Root, withEnvironment);

        MigrationReport report = ws.Migration.Run();
        Assert.Empty(report.Errors);
        string id = report.Packages.Single(p => p.Name == name).Id!;
        if (scripted)
        {
            PackageSession package = ws.Packages.Open(id).Session!;
            TestWorkspace.UseScriptedEnvironment(package, Roles);
            ws.Packages.Save(package);
            ws.Packages.Close(package);
        }

        return id;
    }

    private static string Intention(string option) => $$"""
        { "selectedOption": "{{option}}", "selectionReason": "because", "detailedPrompt": "PROMPT-{{option}}" }
        """;

    [Fact]
    public async Task The_ask_and_continue_sample_suspends_and_resumes_with_the_sample_environment_after_a_restart()
    {
        await using TestWorkspace ws = new();
        string id = Migrate(ws, "ask-and-continue", withEnvironment: true);

        PackageSession package = ws.Packages.Open(id).Session!;
        ValidationResult validation = await ws.Validator.ValidatePackageAsync(package);
        Assert.True(validation.Ok, string.Join(" | ", validation.Errors.Select(e => e.Message)));
        ws.Packages.Close(package);

        string first = await ws.Runs.StartAsync(new RunRequest { PackageId = id, Source = PackageSource.Saved, Input = JsonNode.Parse("""{ "order": "B-2", "qty": 2 }""") });
        RunInfo suspended = await ws.Runs.WaitAsync(first).WaitAsync(TimeSpan.FromSeconds(60));
        Assert.Equal(RunStatuses.Suspended, suspended.Status);
        Assert.Equal("¿Apruebas el pedido B-2 por 25 €?", suspended.Suspension!.Message);
        // Storage.Context of the sample is a file storage, now relative to the package's data folder.
        Assert.Single(Directory.GetFiles(ws.PackageData("contexts", id)));

        await using var restarted = new Microsoft.Extensions.DependencyInjection.ServiceCollection()
            .AddSingleton(ws.Protector)
            .AddWorkflowDesigner(new WorkflowDesignerOptions { Workspace = ws.Root, ConfigureEngineServices = ws.Options.ConfigureEngineServices })
            .BuildServiceProvider();
        RunManager runs = Microsoft.Extensions.DependencyInjection.ServiceProviderServiceExtensions.GetRequiredService<RunManager>(restarted);
        string second = await runs.ResumeAsync(first, JsonNode.Parse("""{ "approved": true, "comment": "ok" }"""));
        RunInfo done = await runs.WaitAsync(second).WaitAsync(TimeSpan.FromSeconds(60));

        Assert.Equal(RunStatuses.Completed, done.Status);
        Assert.Equal("applied", done.Result!["status"]!.GetValue<string>());
    }

    [Fact]
    public async Task The_sample_validates_with_its_environment_and_round_trips()
    {
        await using TestWorkspace ws = new();
        string id = Migrate(ws, Workflow, withEnvironment: true);
        PackageSession package = ws.Packages.Open(id).Session!;

        string yaml = package.Workspace.ReadWorkflow();
        ValidationResult original = await ws.Validator.ValidateYamlAsync(package, yaml);
        Assert.True(original.Ok, string.Join("\n", original.Errors.Select(e => e.Message)));
        Assert.Empty(original.Warnings);

        WorkflowDocument read = ws.Reader.Read(yaml).Document;
        string emitted = YamlEmitter.Emit(read);
        DocumentAssert.Same(read, ws.Reader.Read(emitted).Document);
        Assert.Equal(emitted, YamlEmitter.Emit(ws.Reader.Read(emitted).Document));

        ValidationResult reemitted = await ws.Validator.ValidateYamlAsync(package, emitted);
        Assert.True(reemitted.Ok, string.Join("\n", reemitted.Errors.Select(e => e.Message)));
    }

    [Fact]
    public async Task NewStory_runs_outline_two_writers_critic_rewriter_and_publisher()
    {
        await using TestWorkspace ws = new(respond: call => call switch
        {
            1 => Intention("NewStory"),
            2 => "OUTLINE",
            3 or 4 => $"DRAFT-{call}",
            5 => """{ "recommendations": "RECS", "detailedCritique": "CRITIQUE" }""",
            6 => "REWRITTEN",
            _ => "PUBLISHED"
        });
        string id = Migrate(ws, Workflow, withEnvironment: false, scripted: true);

        string runId = await ws.Runs.StartAsync(new RunRequest { PackageId = id, Source = PackageSource.Saved, Input = JsonNode.Parse("""{ "message": "Un cuento de dragones" }""") });
        RunInfo info = await ws.Runs.WaitAsync(runId).WaitAsync(TimeSpan.FromSeconds(120));

        Assert.True(info.Status == RunStatuses.Completed, info.Error);
        Assert.Equal("PUBLISHED", info.Result!.GetValue<string>());
        Assert.Equal(7, ws.Llm.Calls);

        List<(string? System, string User)> requests = [.. ws.Llm.Requests];
        Assert.Equal("Un cuento de dragones", requests[0].User.Trim());
        Assert.Contains("- **NewStory**:", requests[0].System);
        Assert.Equal("PROMPT-NewStory", requests[1].User.Trim());
        Assert.All(requests.GetRange(2, 2), r => Assert.Contains("OUTLINE", r.User));

        (string? _, string critic) = requests[4];
        Assert.Contains("DRAFT-3", critic);
        Assert.Contains("DRAFT-4", critic);

        (string? _, string rewriter) = requests[5];
        Assert.Contains("DRAFT-3", rewriter);
        Assert.Contains("DRAFT-4", rewriter);
        Assert.Contains("RECS", rewriter);
        Assert.Contains("CRITIQUE", rewriter);

        Assert.Contains("REWRITTEN", requests[6].User);
    }

    [Theory]
    [InlineData("ReviewStory", 2, "STORY")]
    [InlineData("Questions", 2, "STORY")]
    [InlineData("Other", 1, "Lo siento, solo puedo ayudarte con la creación y revisión de cuentos. ¿Puedo ayudarte con algo relacionado?")]
    public async Task The_other_routes_end_where_the_sample_does(string option, int llmCalls, string result)
    {
        await using TestWorkspace ws = new(respond: call => call == 1 ? Intention(option) : "STORY");
        string id = Migrate(ws, Workflow, withEnvironment: false, scripted: true);

        string runId = await ws.Runs.StartAsync(new RunRequest { PackageId = id, Source = PackageSource.Saved, Input = JsonNode.Parse("""{ "message": "hola" }""") });
        RunInfo info = await ws.Runs.WaitAsync(runId).WaitAsync(TimeSpan.FromSeconds(60));

        Assert.True(info.Status == RunStatuses.Completed, info.Error);
        Assert.Equal(result, info.Result!.GetValue<string>());
        Assert.Equal(llmCalls, ws.Llm.Calls);
        if (llmCalls > 1)
        {
            Assert.Equal($"PROMPT-{option}", ws.Llm.Requests.Last().User.Trim());
        }
    }

    [Fact]
    public async Task A_session_reviews_the_story_of_the_previous_turn_without_pasting_it_again()
    {
        const string Story = "Érase un dragón que temía al fuego.";
        await using TestWorkspace ws = new(respond: call => call switch
        {
            1 => Intention("NewStory"),
            2 => "OUTLINE",
            3 or 4 => $"DRAFT-{call}",
            5 => """{ "recommendations": "RECS", "detailedCritique": "CRITIQUE" }""",
            6 => "REWRITTEN",
            7 => Story,
            8 => Intention("ReviewStory"),
            _ => "REVISED"
        });
        string id = Migrate(ws, Workflow, withEnvironment: false, scripted: true);
        WorkflowDesigner.Core.Sessions.SessionDto session = ws.Sessions.Create(id);

        var first = await ws.Sessions.StartTurnAsync(session.Id, JsonNode.Parse("""{ "message": "Un cuento de dragones" }"""));
        var afterFirst = await ws.Sessions.WaitTurnAsync(session.Id, first.N).WaitAsync(TimeSpan.FromSeconds(120));
        Assert.Equal(RunStatuses.Completed, afterFirst.Items[0].Status);
        Assert.Equal(Story, afterFirst.Items[0].Output!.GetValue<string>());
        Assert.Equal(Story, afterFirst.Memory["lastStory"]!.GetValue<string>());
        Assert.False(afterFirst.Memory.ContainsKey("draft1")); // cleared by saveStory with context.set(..., null)

        var second = await ws.Sessions.StartTurnAsync(session.Id, JsonNode.Parse("""{ "message": "Hazlo más corto" }"""));
        var afterSecond = await ws.Sessions.WaitTurnAsync(session.Id, second.N).WaitAsync(TimeSpan.FromSeconds(60));

        Assert.Equal(RunStatuses.Completed, afterSecond.Items[1].Status);
        Assert.Equal("REVISED", afterSecond.Items[1].Output!.GetValue<string>());
        Assert.Equal("REVISED", afterSecond.Memory["lastStory"]!.GetValue<string>());
        Assert.Equal(9, ws.Llm.Calls);

        List<(string? System, string User)> requests = [.. ws.Llm.Requests];
        // The classifier of the second turn knows there is a story; the first one did not.
        Assert.Contains("(none)", requests[0].System);
        Assert.Contains(Story, requests[7].System);
        // The reviewer gets the story of the first turn and the request.
        Assert.Contains(Story, requests[8].User);
        Assert.Contains("PROMPT-ReviewStory", requests[8].User);
        Assert.Equal("Hazlo más corto", requests[7].User.Trim());
    }
}
