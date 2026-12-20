using WorkflowDesigner.Core.Documents;
using WorkflowDesigner.Core.Packages;

namespace WorkflowDesignerWeb.Hosting;

/// <summary>
/// Seeds a workspace that does not exist (or has no files) with an example, as packages: <c>workflows/hello-script.zip</c>
/// (ScriptSteps only, runs without any LLM), <c>greet-llm.zip</c> (an LlmStep with a schema and a prompt),
/// <c>ask-and-continue.zip</c> (a SuspendStep, no LLM) and <c>library/configs/default.zip</c> (the configuration they share:
/// a provider and profile that read the key from <c>${OPENAI_API_KEY}</c>, file storage under <c>contexts</c> and
/// <c>conversations</c> of the package's data folder, and the file tools on the working directory). Workflows are linear:
/// no <c>dependsOn</c>, steps in the order they run.
/// </summary>
public static class SampleWorkspace
{
    /// <summary>Name of the workflow of the example that needs no LLM.</summary>
    public const string ScriptWorkflow = "hello-script";

    /// <summary>Name of the workflow of the example that suspends and needs no LLM.</summary>
    public const string SuspendWorkflow = "ask-and-continue";

    /// <summary>
    /// Creates the example when <paramref name="root"/> is missing or has no files. Returns true when it did. With a
    /// <paramref name="reader"/> every zip is also checked to read as a package (<c>workflow.yaml</c> readable).
    /// </summary>
    public static bool EnsureCreated(string root, YamlReader? reader = null)
    {
        if (Directory.Exists(root) && Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories).Any())
        {
            return false;
        }

        Directory.CreateDirectory(Path.Combine(root, "workflows"));
        Directory.CreateDirectory(Path.Combine(root, "library", "configs"));

        PackageArchive.WriteFile(
            Path.Combine(root, "workflows", ScriptWorkflow + ".zip"),
            Workflow(ScriptWorkflow, "Two ScriptSteps: runs without any LLM.", HelloScriptYaml), reader);
        PackageArchive.WriteFile(
            Path.Combine(root, "workflows", "greet-llm.zip"),
            Workflow("greet-llm", "An LlmStep with an output schema and a prompt (needs OPENAI_API_KEY).", GreetLlmYaml,
                schemas: new() { ["greeting"] = GreetingSchema },
                prompts: new() { ["greeter"] = GreeterPrompt }), reader);
        PackageArchive.WriteFile(
            Path.Combine(root, "workflows", SuspendWorkflow + ".zip"),
            Workflow(SuspendWorkflow, "Suspends for an approval and continues with the answer (no LLM).", AskAndContinueYaml,
                schemas: new() { ["Approval"] = ApprovalSchema }), reader);

        var library = new PackageContents(PackageManifest.Create("default", PackageFormat.KindConfig, "Provider, profile and storage of the examples."));
        library.SetText(PackageFormat.ConfigEntry, Config);
        PackageArchive.WriteFile(Path.Combine(root, "library", "configs", "default.zip"), library, reader);
        return true;
    }

    private static PackageContents Workflow(
        string name, string description, string yaml, Dictionary<string, string>? schemas = null, Dictionary<string, string>? prompts = null)
    {
        var contents = new PackageContents(PackageManifest.Create(name, PackageFormat.KindWorkflow, description));
        contents.SetText(PackageFormat.WorkflowEntry, yaml);
        contents.SetText(PackageFormat.ConfigEntry, Config);
        foreach (var (schema, json) in schemas ?? [])
        {
            contents.SetText($"{PackageFormat.SchemasFolder}/{schema}.json", json);
        }

        foreach (var (prompt, text) in prompts ?? [])
        {
            contents.SetText($"{PackageFormat.PromptsFolder}/{prompt}.md", text);
        }

        return contents;
    }

    // Storage directories are relative: they resolve against <data>/packages/<id>/ (specification §4.1).
    private const string Config = """
        {
          "Providers": {
            "openai": {
              "ServiceType": "openai",
              "BaseUrl": "https://api.openai.com/v1",
              "ApiKey": "${OPENAI_API_KEY}",
              "Models": [ { "Name": "gpt-4o-mini" } ]
            }
          },
          "Profiles": {
            "default": {
              "Provider": "openai",
              "Model": "gpt-4o-mini"
            }
          },
          "DefaultProfile": "default",
          "Storage": {
            "Context": { "Type": "file", "Directory": "contexts" },
            "Conversation": { "Type": "file", "Directory": "conversations" }
          },
          "FileTools": {
            "Enabled": true,
            "RootDirectory": "",
            "AdditionalAllowedDirectories": []
          },
          "Mcp": []
        }
        """;

    private const string GreetingSchema = """
        {
          "type": "object",
          "properties": {
            "greeting": { "type": "string" },
            "language": { "type": "string" }
          },
          "required": [ "greeting" ],
          "additionalProperties": false
        }
        """;

    private const string ApprovalSchema = """
        {
          "type": "object",
          "properties": {
            "approved": { "type": "boolean" },
            "comment": { "type": "string" }
          },
          "required": [ "approved" ]
        }
        """;

    private const string GreeterPrompt = "You are a friendly assistant. Greet the person by name in a single short sentence.\n";

    private const string HelloScriptYaml = """
        name: hello-script
        steps:
          - id: greet
            type: ScriptStep
            script: |
              // The designer's default run input is { "text": "hola" }: both fields work.
              const who = input.name || input.text || "world";
              log("greeting " + who);
              return { message: "Hello, " + who + "!" };
          - id: shout
            type: ScriptStep
            script: |
              return { message: input.message.toUpperCase(), length: input.message.length };
        """;

    private const string GreetLlmYaml = """
        name: greet-llm
        steps:
          - id: greet
            type: LlmStep
            systemPrompt: greeter
            userPrompt: Greet {{input.name}}.
            outputSchema: greeting
        """;

    private const string AskAndContinueYaml = """
        name: ask-and-continue
        steps:
          - id: prepare
            type: ScriptStep
            script: |
              const qty = input && input.qty ? input.qty : 1;
              return { order: input && input.order ? input.order : "A-1", qty: qty, total: qty * 12.5 };
          - id: approve
            type: SuspendStep
            message: "Approve order {{input.order}} for {{input.total}} EUR?"
            dataToReview: input
            marker: awaiting-approval
            outputSchema: Approval
          - id: apply
            type: ScriptStep
            script: |
              log("approved: " + input.approved);
              return { status: input.approved ? "applied" : "rejected", comment: input.comment || "" };
        """;
}
