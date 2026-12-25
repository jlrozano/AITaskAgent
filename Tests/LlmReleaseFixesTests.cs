using AITaskAgent.Core.Abstractions;
using AITaskAgent.Core.Execution;
using AITaskAgent.Core.Models;
using AITaskAgent.Core.StepResults;
using AITaskAgent.Core.Steps;
using AITaskAgent.LLM.Abstractions;
using AITaskAgent.LLM.Configuration;
using AITaskAgent.LLM.Conversation.Context;
using AITaskAgent.LLM.Models;
using AITaskAgent.LLM.Results;
using AITaskAgent.LLM.Steps;
using AITaskAgent.Support.Template;
using Microsoft.Extensions.DependencyInjection;
using Newtonsoft.Json.Linq;

namespace AITaskAgent.Tests;

/// <summary>Fixes in the LLM extension found in the 0.1.0 release review.</summary>
public sealed class LlmReleaseFixesTests
{
    [Fact]
    public async Task The_default_context_of_the_DI_factory_uses_the_configured_conversation_MaxTokens()
    {
        await using var provider = HostKit.Build(new RecordingLlmService(), new()
        {
            ["AITaskAgent:Conversation:MaxTokens"] = "12345"
        });

        PipelineContext context = provider.GetRequiredService<PipelineContextFactory>().NewContext();

        Assert.Equal(12345, Assert.IsType<LlmPipelineContext>(context).Conversation.History.MaxTokens);
    }

    [Fact]
    public void A_stateless_step_keeps_the_history_limit_of_the_context_not_the_agents_response_limit()
    {
        LlmAgent agent = new()
        {
            Profile = new LlmProfile { Provider = new LlmProvider { Service = new RecordingLlmService() }, Model = "m" },
            InferenceOverrides = new LlmInferenceSettings { MaxTokens = 1024 }
        };
        ProbeStatelessStep step = new(agent);
        LlmPipelineContext context = new() { Conversation = new ConversationContext(9000) };

        ConversationContext conversation = step.Conversation(context);

        Assert.Equal(9000, conversation.History.MaxTokens);
    }

    [Fact]
    public async Task An_intention_analyzer_looks_up_the_agents_system_prompt_by_name_in_its_template_provider()
    {
        LlmAgent agent = new()
        {
            Profile = new LlmProfile { Provider = new LlmProvider { Service = new RecordingLlmService() }, Model = "m" },
            SystemPrompt = "agent_prompt.md"
        };
        ProbeAnalyzer step = new(agent, new DictionaryTemplates(new() { ["agent_prompt.md"] = "Agent from the template." }));

        string? system = await step.System(new StepResult<string>(new EmptyStep(), "hi"), new LlmPipelineContext());

        Assert.NotNull(system);
        Assert.StartsWith("Agent from the template.", system);
    }

    [Theory]
    [InlineData("""{"question": 5}""")]
    [InlineData("""{"question": {"text": "hi"}}""")]
    [InlineData("""{"question": ["hi"]}""")]
    public void A_user_input_request_whose_question_is_not_a_string_is_an_error_for_the_model(string body)
    {
        var (request, error) = AITaskAgent.LLM.Tools.Implementation.UserInputRequest.Parse(body, "step");

        Assert.Null(request);
        Assert.StartsWith("Error: 'question'", error);
    }

    [Fact]
    public async Task A_stored_conversation_without_messages_loads_as_an_empty_conversation()
    {
        string directory = Path.Combine(Path.GetTempPath(), "llm-release-fixes-" + Guid.NewGuid().ToString("N"));
        try
        {
            AITaskAgent.LLM.Conversation.Storage.FileConversationStorage storage = new(directory);
            await storage.SaveConversationAsync(new ConversationContext { ConversationId = "c1" });
            string file = Assert.Single(Directory.GetFiles(directory, "*.json"));
            JObject json = JObject.Parse(await File.ReadAllTextAsync(file));
            Assert.NotNull(json.Property("Messages", StringComparison.OrdinalIgnoreCase));
            json.Property("Messages", StringComparison.OrdinalIgnoreCase)!.Remove();
            await File.WriteAllTextAsync(file, json.ToString());

            ConversationContext? loaded = await storage.GetConversationAsync("c1");

            Assert.NotNull(loaded);
            Assert.Empty(loaded.History.Messages);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    private sealed class ProbeStatelessStep(LlmAgent agent)
        : StatelessTemplateLlmStep<IStepResult, LlmStringStepResult>("Probe", agent, promptTemplateString: "go")
    {
        public ConversationContext Conversation(PipelineContext context) => GetConversationContext(context);
    }

    private sealed class ProbeAnalyzer(LlmAgent agent, ITemplateProvider templates)
        : IntentionAnalyzerStep<IStepResult>(
            "Route",
            agent,
            [new IntentionOption { Id = "a", Description = "Option a" }, new IntentionOption { Id = "b", Description = "Option b" }],
            templateProvider: templates)
    {
        public Task<string?> System(IStepResult input, PipelineContext context) => BuildSystemMessageAsync(input, context);
    }

    private sealed class DictionaryTemplates(Dictionary<string, string> templates) : ITemplateProvider
    {
        public string? GetTemplate(string name) => templates.GetValueOrDefault(name);

        public string? Render(string name, object model) => templates.GetValueOrDefault(name);
    }
}
