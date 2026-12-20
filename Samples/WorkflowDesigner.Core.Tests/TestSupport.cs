using AITaskAgent.LLM.Abstractions;
using AITaskAgent.LLM.Constants;
using AITaskAgent.LLM.Models;
using Microsoft.Extensions.DependencyInjection;
using System.Collections.Concurrent;
using System.Text.Json.Nodes;
using WorkflowDesigner.Core;
using WorkflowDesigner.Core.Catalog;
using WorkflowDesigner.Core.Documents;
using WorkflowDesigner.Core.Execution;
using WorkflowDesigner.Core.Library;
using WorkflowDesigner.Core.Packages;
using WorkflowDesigner.Core.Validation;
using WorkflowDesigner.Core.Workspace;

namespace WorkflowDesigner.Core.Tests;

/// <summary>
/// LLM double (copied from Tests/YamlTestKit.cs): answers every call with <see cref="Respond"/> and records what each
/// call received. Its <see cref="Name"/> is the <c>ServiceType</c> the test environments use.
/// </summary>
internal sealed class ScriptedLlmService(Func<int, string> respond) : ILlmService
{
    private int _calls;

    public Func<int, string> Respond { get; } = respond;

    public ConcurrentQueue<(string? System, string User)> Requests { get; } = new();

    /// <summary>The <c>ApiKey</c> each call received (what a real provider would send).</summary>
    public ConcurrentQueue<string?> ApiKeys { get; } = new();

    /// <summary>The names of the tools each call offered the model.</summary>
    public ConcurrentQueue<string[]> ToolNames { get; } = new();

    /// <summary>How many messages the conversation of each call had (history plus the new user message).</summary>
    public ConcurrentQueue<int> HistorySizes { get; } = new();

    public int Calls => _calls;

    /// <summary>Usage every call reports (prompt tokens, completion tokens, cost); none by default.</summary>
    public (int Prompt, int Completion, decimal Cost)? Usage { get; set; }

    public string Name => "scripted";

    public Task<LlmResult> InvokeAsync(LlmRequest request, CancellationToken cancellationToken = default)
    {
        int call = Interlocked.Increment(ref _calls);
        string user = request.Conversation.History.Messages.LastOrDefault(m => m.Role == "user")?.Content ?? "";
        Requests.Enqueue((request.SystemPrompt, user));
        ApiKeys.Enqueue(request.ApiKey);
        ToolNames.Enqueue([.. (request.Tools ?? []).Select(t => t.Name)]);
        HistorySizes.Enqueue(request.Conversation.History.Messages.Count);
        LlmResponse response = new() { Content = Respond(call), FinishReason = FinishReason.Stop };
        return Task.FromResult(Usage is { } usage
            ? LlmResult.Success([response], usage.Prompt + usage.Completion, usage.Prompt, usage.Completion, usage.Cost)
            : LlmResult.Success([response]));
    }

    public IAsyncEnumerable<LlmStreamChunk> InvokeStreamingAsync(LlmRequest request, CancellationToken cancellationToken = default)
        => throw new NotSupportedException();

    public int EstimateTokenCount(string text) => text.Length / 4;

    public int GetMaxContextTokens(string? model = null) => 8192;
}

/// <summary>
/// A temporary workspace with the Core registered over it and the LLM double as the only LLM service, and one package
/// (<see cref="Main"/>) created and open: its working copy is <see cref="Store"/> / <see cref="Environment"/>, as the
/// editor sees it.
/// </summary>
internal sealed class TestWorkspace : IAsyncDisposable
{
    private readonly ServiceProvider _services;

    public TestWorkspace(
        Func<int, string>? respond = null, Action<WorkflowDesignerOptions>? configure = null, ISecretProtector? protector = null, string packageName = "main",
        MasterKeyProvider? keys = null)
    {
        Root = Path.Combine(Path.GetTempPath(), "wfd-tests", Guid.NewGuid().ToString("N"));
        Llm = new ScriptedLlmService(respond ?? (_ => "ok"));

        WorkflowDesignerOptions options = new()
        {
            Workspace = Root,
            ConfigureEngineServices = services => services.AddSingleton<ILlmService>(Llm)
        };
        configure?.Invoke(options);
        Options = options;

        Protector = protector ?? TestProtectors.Default;
        Keys = keys ?? TestKeys.NewLocked();
        _services = new ServiceCollection().AddSingleton(Protector).AddSingleton(Keys).AddWorkflowDesigner(options).BuildServiceProvider();
        Main = NewPackage(packageName);
    }

    public string Root { get; }

    public ScriptedLlmService Llm { get; }

    public ISecretProtector Protector { get; }

    /// <summary>The master password of the test host: locked, with fast key derivation (<see cref="TestKeys.Iterations"/>), blind to the real environment.</summary>
    public MasterKeyProvider Keys { get; }

    public LibraryStore Library => _services.GetRequiredService<LibraryStore>();

    public SecretsManager Secrets => _services.GetRequiredService<SecretsManager>();

    public WorkflowDesignerOptions Options { get; }

    public StepCatalog Catalog => _services.GetRequiredService<StepCatalog>();

    public YamlReader Reader => _services.GetRequiredService<YamlReader>();

    public PackageStore Packages => _services.GetRequiredService<PackageStore>();

    /// <summary>The package every test starts with: created, open, empty.</summary>
    public PackageSession Main { get; }

    /// <summary>Id of <see cref="Main"/>.</summary>
    public string Id => Main.PackageId;

    /// <summary>The working copy of <see cref="Main"/> (workflow, layout, schemas, prompts).</summary>
    public WorkspaceStore Store => Main.Workspace;

    /// <summary>The configuration of <see cref="Main"/>.</summary>
    public ConfigStore Environment => Main.Config;

    public WorkflowValidator Validator => _services.GetRequiredService<WorkflowValidator>();

    public WorkflowDesigner.Core.Engine.HookCatalog Hooks => _services.GetRequiredService<WorkflowDesigner.Core.Engine.HookCatalog>();

    public RunManager Runs => _services.GetRequiredService<RunManager>();

    public WorkflowDesigner.Core.Sessions.SessionManager Sessions => _services.GetRequiredService<WorkflowDesigner.Core.Sessions.SessionManager>();

    public WorkspaceMigration Migration => _services.GetRequiredService<WorkspaceMigration>();

    /// <summary>A path under the data folder (<c>sessions</c>, <c>runs/suspended</c>...).</summary>
    public string DataPath(params string[] parts) => System.IO.Path.Combine([Options.ResolveDataDirectory(), .. parts]);

    /// <summary>A path under the data folder of a package (where a relative <c>Storage</c> directory goes); <see cref="Main"/> by default.</summary>
    public string PackageData(string relative, string? packageId = null) => System.IO.Path.Combine(Packages.DataDirectoryOf(packageId ?? Id), relative);

    /// <summary>Another store over the same workspace: what a second process (or the backend after a restart) sees. Dispose it when done.</summary>
    public PackageStore NewStore() => new(Options, Reader, Protector, Keys);

    /// <summary>Saves <see cref="Main"/>'s working copy to its zip (the turns of a session and the resumes read the zip).</summary>
    public void Save() => Packages.Save(Main);

    /// <summary>Saves <see cref="Main"/> (sessions run the saved zip) and creates a session of it.</summary>
    public WorkflowDesigner.Core.Sessions.SessionDto CreateSession(string? title = null)
    {
        Save();
        return Sessions.Create(Id, title);
    }

    /// <summary>Creates another package, opens it and, when given, writes <paramref name="yaml"/> as its workflow and saves it.</summary>
    public PackageSession NewPackage(string name, string? yaml = null)
    {
        PackageSummary created = Packages.Create(name);
        PackageSession session = Packages.Open(created.Id!).Session!;
        if (yaml != null)
        {
            session.Workspace.SaveWorkflow(yaml);
            Packages.Save(session);
        }

        return session;
    }

    /// <summary>An environment with one provider served by the LLM double and a <c>default</c> role, in <see cref="Main"/>.</summary>
    public void UseScriptedEnvironment(params string[] extraRoles) => UseScriptedEnvironment(Main, extraRoles);

    /// <summary>The same for another package (its working copy; save it to make it the saved configuration).</summary>
    public static void UseScriptedEnvironment(PackageSession package, params string[] extraRoles)
    {
        JsonObject roles = new() { ["default"] = new JsonObject { ["Provider"] = "Fake", ["Model"] = "fake-model" } };
        foreach (string role in extraRoles)
        {
            roles[role] = new JsonObject { ["Provider"] = "Fake", ["Model"] = "fake-model" };
        }

        package.Config.Save(new JsonObject
        {
            ["DefaultProfile"] = "default",
            ["Providers"] = new JsonObject
            {
                ["Fake"] = new JsonObject { ["ServiceType"] = "scripted", ["BaseUrl"] = "http://localhost:1", ["ApiKey"] = "${FAKE_KEY}" }
            },
            ["Profiles"] = roles
        });
    }

    public async ValueTask DisposeAsync()
    {
        await _services.DisposeAsync();
        try
        {
            Directory.Delete(Root, recursive: true);
        }
        catch (IOException)
        {
            // A worker process may still hold a file for a moment; the folder is under the temp directory.
        }
        catch (UnauthorizedAccessException)
        {
        }
    }
}

/// <summary>Paths of the repository the tests read samples from.</summary>
internal static class Repo
{
    public static string Root { get; } = FindRoot();

    public static string Path(params string[] parts) => System.IO.Path.Combine([Root, .. parts]);

    private static string FindRoot()
    {
        DirectoryInfo? dir = new(AppContext.BaseDirectory);
        while (dir != null && !File.Exists(System.IO.Path.Combine(dir.FullName, "AITaskAgent.slnx")))
        {
            dir = dir.Parent;
        }

        return dir?.FullName ?? throw new InvalidOperationException("Repository root (AITaskAgent.slnx) not found.");
    }
}

internal static class DocumentAssert
{
    /// <summary>Same content, key order included (compared through the DTO's JSON).</summary>
    public static void Same(WorkflowDocument expected, WorkflowDocument actual)
        => Assert.Equal(WorkflowJson.Serialize(expected, indented: true), WorkflowJson.Serialize(actual, indented: true));
}

/// <summary>Master password providers for the tests.</summary>
internal static class TestKeys
{
    /// <summary>PBKDF2 iterations in tests: the smallest a value may declare (the product writes 600 000).</summary>
    public const int Iterations = PasswordSecretProtector.MinIterations;

    /// <summary>A locked provider that does not look at the environment.</summary>
    public static MasterKeyProvider NewLocked() => new(null, _ => null, Iterations);

    /// <summary>A provider already unlocked with <paramref name="password"/>.</summary>
    public static MasterKeyProvider NewUnlocked(string password) => MasterKeyProvider.ForPassword(password, Iterations);
}

/// <summary>Deterministic protectors for the tests: AES-GCM over fixed keys (one per "user").</summary>
internal static class TestProtectors
{
    /// <summary>The protector of the test user.</summary>
    public static ISecretProtector Default { get; } = new AesGcmSecretProtector([.. Enumerable.Range(1, 32).Select(i => (byte)i)]);

    /// <summary>Another user (or machine): a different key.</summary>
    public static ISecretProtector OtherUser { get; } = new AesGcmSecretProtector([.. Enumerable.Range(101, 32).Select(i => (byte)i)]);
}
