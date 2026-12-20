using AITaskAgent.Configuration;
using AITaskAgent.Core.Abstractions;
using AITaskAgent.Core.Execution;
using AITaskAgent.Core.Models;
using AITaskAgent.Core.StepResults;
using AITaskAgent.Core.Steps;
using AITaskAgent.FileTools;
using AITaskAgent.LLM.Abstractions;
using AITaskAgent.LLM.Configuration;
using AITaskAgent.Observability;
using AITaskAgent.Script.Configuration;
using AITaskAgent.Script.Hosting;
using AITaskAgent.Support.Template;
using AITaskAgent.YAML.Configuration;
using AITaskAgent.YAML.Execution;
using AITaskAgent.YAML.Schemas;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Newtonsoft.Json.Linq;
using OpenAILLmService;
using System.Text.Json.Nodes;

namespace OddAgent;

/// <summary>Keys of <c>PipelineContext.Metadata</c> that the ODD package and its runtime agree on.</summary>
public static class OddContextKeys
{
    /// <summary>Root of the repository the agent works on (read by the package's scripts).</summary>
    public const string RepoRoot = "repoRoot";

    /// <summary>Root of the documents repository (<c>&lt;docsRoot&gt;/odd/</c> is the memory, <c>tasks/</c> the task documents).</summary>
    public const string DocsRoot = "docsRoot";

    /// <summary>True to let the workflow commit a verified batch (off by default).</summary>
    public const string AutoCommit = "autoCommit";

    /// <summary>
    /// Id of the conversation the turn belongs to (a plain JSON string the prompts read as <c>{{ context.conversationId }}</c>; <c>memory_session_summary</c> asks for it).
    /// A host sets it with <see cref="OddRuntime.NewContext"/>; a caller that gives none gets the context's correlation id.
    /// </summary>
    public const string ConversationId = "conversationId";

    /// <summary>
    /// Stable, sanitized name of the project for the memory (<c>memory_save</c> paths, <c>memory_session_summary</c>): the name of the repository folder, as a memory
    /// segment. Derived by <see cref="OddRuntime.PrepareContext"/> in every turn; not secret, serializable, never sent by a client.
    /// </summary>
    public const string ProjectName = "projectName";

    /// <summary>Path of the task document to resume.</summary>
    public const string TaskDoc = "taskDoc";

    /// <summary>Cost cap of the run in USD (<see cref="CostGuardMiddleware"/>).</summary>
    public const string MaxCostUsd = "odd.maxCostUsd";

    /// <summary>Cost the run has accumulated so far in USD.</summary>
    public const string CostUsd = "odd.costUsd";

    /// <summary>Cost the per-call meter (<see cref="MeteringLlmService"/>) has accumulated in USD; the guard takes the larger of this and <see cref="CostUsd"/>.</summary>
    public const string MeteredCostUsd = "odd.meteredCostUsd";

    /// <summary>Name of the step at which the cost guard stopped the run (absent when it did not).</summary>
    public const string CostLimitStep = "odd.costLimitStep";

    /// <summary>The shared <see cref="AllowListStore"/> (live object, not serialized; <see cref="OddRuntime.PrepareContext"/> sets it).</summary>
    public const string AllowList = "odd.allowList";

    /// <summary>
    /// Non-secret environment variables for the <c>env:</c> of the workflow's <c>ExecStep</c>s (<see cref="ChildEnvironment.ForSteps"/>), as a flat JSON object read
    /// by the templates (<c>{{ context.childenv.USERPROFILE }}</c>). Built by <see cref="OddRuntime.PrepareContext"/> in every turn; a host never persists it
    /// (<c>OddAgent.Host</c> lists it among its own keys). It deliberately does not start with <c>odd.</c>: a template path cannot carry that dot.
    /// </summary>
    public const string ChildEnv = "childEnv";

    /// <summary>The <see cref="OddToolOptions"/> of the run (live object).</summary>
    public const string ToolOptions = "odd.toolOptions";

    /// <summary>The <see cref="OddTurnState"/> of the turn: permission request, denials, memory write count (live object).</summary>
    public const string TurnState = "odd.turnState";

    /// <summary>
    /// Serializable mirror of the turn's <see cref="PermissionRequest"/> (<c>{ command, args, reason, requestedAt }</c>), written by <c>run_command</c> when it asks.
    /// A <c>ScriptStep</c> of the workflow can read it (it only sees JSON values, not the live <see cref="OddTurnState"/>). Cleared when a turn begins
    /// (<see cref="OddPermissions.BeginTurn"/>, <see cref="OddRuntime.PrepareContext"/>).
    /// </summary>
    public const string PendingPermission = "odd.permission";
}

/// <summary>What <see cref="OddRuntime.Create"/> needs. Only <see cref="RepoRoot"/> is required.</summary>
public sealed class OddRuntimeOptions
{
    /// <summary>The repository the agent reads and edits: root of the file tools, of the <c>host.file</c> grant and of every command.</summary>
    public required string RepoRoot { get; init; }

    /// <summary>The documents repository; defaults to <c>&lt;RepoRoot&gt;/docs</c>.</summary>
    public string? DocsRoot { get; init; }

    /// <summary>Folder of the package (<c>manifest.json</c>, <c>config.json</c>, <c>workflow.yaml</c>, <c>schemas/</c>, <c>prompts/</c>); defaults to <see cref="OddPackage.DefaultDirectory"/>.</summary>
    public string? PackageDirectory { get; init; }

    /// <summary>Provider, models and cost cap (<see cref="OddSettings.Load"/> reads them from <c>odd.settings.json</c> and the environment). Defaults to an empty one, which only works with <see cref="LlmService"/>.</summary>
    public OddSettings Settings { get; init; } = new();

    /// <summary>
    /// A model service to use instead of the provider of the settings (tests, a gateway, an <c>ILlmService</c> of your own). Every role of the
    /// package resolves to it; <c>Settings.ServiceType</c> and the API key are then not needed. The models of the settings still name the roles' models.
    /// </summary>
    public ILlmService? LlmService { get; init; }

    /// <summary>Policy of <c>ExecStep</c>; defaults to <see cref="AllowListExecPolicy"/> over <see cref="RepoRoot"/> and <see cref="AllowListStore"/>.</summary>
    public IExecStepPolicy? ExecPolicy { get; init; }

    /// <summary>
    /// The allow list of command names shared by the default <see cref="ExecPolicy"/> and by <c>run_command</c> (what the host grants live is valid for both).
    /// Defaults to an in-memory list with <c>dotnet</c> and <c>git</c>; give <c>new AllowListStore(path)</c> to persist it.
    /// </summary>
    public AllowListStore? AllowListStore { get; init; }

    /// <summary>Limits of <c>run_command</c> and of the memory tools (timeout, output, sizes, writes per turn, memory folder).</summary>
    public OddToolOptions Tools { get; init; } = new();

    /// <summary>
    /// Extra pipeline middlewares. <c>PipelineMiddlewareRegistry</c> is process-wide: they are registered there (once per instance) and apply to every
    /// pipeline of the process, in this order, before the framework's own and after <see cref="CostGuardMiddleware"/>.
    /// </summary>
    public IReadOnlyList<IPipelineMiddleware> Middlewares { get; init; } = [];

    /// <summary>Last hook on the service collection (tools of your own, storages, logging providers...), before the provider is built.</summary>
    public Action<IServiceCollection>? ConfigureServices { get; init; }
}

/// <summary>Where the package lives.</summary>
public static class OddPackage
{
    /// <summary>The package copied next to the assembly (<c>workflow/**</c> of OddAgent.csproj).</summary>
    public static string DefaultDirectory { get; } = Path.Combine(AppContext.BaseDirectory, "workflow");
}

/// <summary>
/// The engine of the ODD agent, ready to run: the framework's service collection with the package's configuration, schemas and prompts,
/// the JavaScript worker granted what <c>manifest.json</c> asks for (only over <see cref="RepoRoot"/>), the exec policy, the cost guard and
/// the YAML factory with the package's <c>workflow.yaml</c> compiled. One instance serves many runs; each run gets its own context
/// (<see cref="NewContext"/>). Meant for the in-process tests and for the HTTP host alike.
/// </summary>
/// <example>
/// <code>
/// using OddRuntime odd = OddRuntime.Create(new OddRuntimeOptions { RepoRoot = repo, Settings = OddSettings.Load("odd.settings.json") });
/// PipelineContext ctx = odd.NewContext();
/// IStepResult result = await odd.RunAsync(new JObject { ["message"] = "..." }, ctx);
/// if (result.Error?.OriginalException is CostLimitExceededException cost) { /* map to a 402-style answer */ }
/// </code>
/// </example>
/// <remarks>
/// Not thread-safe to create from many threads at once (it registers process-wide middlewares), but safe to use from many once built, as
/// the framework's pipelines are. The environment variables the framework expands (<c>${VAR}</c>) are read when the engine is created.
/// </remarks>
public sealed class OddRuntime : IDisposable
{
    private readonly ServiceProvider _services;

    private OddRuntime(ServiceProvider services, OddRuntimeOptions options, string package, IReadOnlyList<string> granted, YamlPipeline pipeline, AllowListStore allowList)
    {
        _services = services;
        AllowList = allowList;
        Options = options;
        PackageDirectory = package;
        GrantedHostFunctions = granted;
        Pipeline = pipeline;
    }

    /// <summary>The allow list of command names shared by the <c>ExecStep</c> policy and <c>run_command</c>.</summary>
    public AllowListStore AllowList { get; }

    /// <summary>The permission API for the host: <c>Grant(name)</c> adds to <see cref="AllowList"/>; <see cref="OddPermissions.Deny"/> and <see cref="OddPermissions.GetRequest"/> work on the run's context.</summary>
    public OddPermissions Permissions => new(AllowList);

    /// <summary>The options it was created with.</summary>
    public OddRuntimeOptions Options { get; }

    /// <summary>Folder of the package in use.</summary>
    public string PackageDirectory { get; }

    /// <summary>The repository the agent works on.</summary>
    public string RepoRoot => Options.RepoRoot;

    /// <summary>The documents repository.</summary>
    public string DocsRoot => Options.DocsRoot ?? Path.Combine(Options.RepoRoot, "docs");

    /// <summary>The host functions the package asked for (<c>requires.hostFunctions</c>) and the JavaScript worker was granted.</summary>
    public IReadOnlyList<string> GrantedHostFunctions { get; }

    /// <summary>The package's workflow, compiled with this engine.</summary>
    public YamlPipeline Pipeline { get; }

    /// <summary>The engine's service provider (for hosts that need a service of the framework).</summary>
    public IServiceProvider Services => _services;

    /// <summary>
    /// Builds the engine. Fails with <see cref="OddConfigurationException"/> when the settings are not usable (no model for a role, Verifier
    /// equal to Coder, API key variable missing...) before anything is created.
    /// </summary>
    public static OddRuntime Create(OddRuntimeOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        string package = options.PackageDirectory ?? OddPackage.DefaultDirectory;
        string repoRoot = Path.GetFullPath(options.RepoRoot);
        if (!Directory.Exists(package))
        {
            throw new OddConfigurationException($"The package folder '{package}' does not exist.");
        }

        // 1. The package's configuration with the settings applied (markers replaced, provider chosen, key as ${VAR}).
        JsonObject packageConfig = JsonNode.Parse(File.ReadAllText(Path.Combine(package, "config.json")))!.AsObject();
        JsonObject config = options.Settings.ApplyTo(packageConfig, options.LlmService?.Name);
        JsonObject section = new();
        foreach (string key in new[] { LlmEnvironmentMigrator.DefaultProfileKey, "Providers", LlmEnvironmentMigrator.ProfilesKey })
        {
            if (config[key] is { } value)
            {
                section[key] = value.DeepClone();
            }
        }

        Dictionary<string, string?> flat = [];
        Flatten("AITaskAgent:LlmProviders", section, flat);

        // The framework's own defaults (1 min per step, 10 min per run) are far too short for a model that loops over tools and a real test run:
        // the settings decide (30 and 60 minutes unless changed). Zero is "no limit": Timeout.InfiniteTimeSpan, whose text is a negative millisecond.
        flat["AITaskAgent:Timeouts:DefaultStepTimeout"] = TimeoutText(options.Settings.StepTimeout);
        flat["AITaskAgent:Timeouts:DefaultPipelineTimeout"] = TimeoutText(options.Settings.PipelineTimeout);
        ConfigurationBuilder configuration = new();
        configuration.AddInMemoryCollection(flat);

        // 2. The engine collection: the framework's own registrations plus what the package needs.
        ServiceCollection services = new();
        services.AddSingleton<IConfiguration>(configuration.Build());
        services.AddLogging();
        // Every model service is wrapped by the per-call cost meter (cost of calls of failed or cancelled steps, cap between tool iterations).
        // The variable that holds the API key is never passed to a command's environment.
        ChildEnvironment.Block(options.Settings.ApiKeyEnvVar);
        IReadOnlyDictionary<string, OddModelPrice> prices = options.Settings.Prices;
        if (options.LlmService != null)
        {
            services.AddSingleton<ILlmService>(new MeteringLlmService(options.LlmService, prices));
        }
        else
        {
            RegisterProviderServices(services, section, prices);
        }

        services.AddSingleton<ITemplateProvider>(new FileTemplateProvider(Path.Combine(package, "prompts"), enableCache: false));
        services.AddAITaskAgent();
        services.AddScriptExtension();
        services.AddAITaskAgentYaml();

        // The documents repository is written by the agent (memory, task documents): when it lives outside the repository it is granted to the file tools
        // and to host.file explicitly, as a second root. Nothing else is.
        string docsRoot = Path.GetFullPath(options.DocsRoot ?? Path.Combine(repoRoot, "docs"));
        string[] fileRoots = IsUnder(docsRoot, repoRoot) ? [repoRoot] : [repoRoot, docsRoot];
        services.AddFileTools(repoRoot, [.. fileRoots.Skip(1)]);

        // The file tools that write cannot touch git metadata (.git, .gitmodules, .gitattributes): git would run what that says.
        GitMetadataGuard.Guard(services, repoRoot);

        // The read-only ones refuse an argument they do not know (they would silently answer for the default and the model could not tell).
        UnknownArgumentGuard.Guard(services);

        // What a trusted run of the package is granted: the host functions its manifest asks for, over those roots only.
        IReadOnlyList<string> granted = ReadRequestedHostFunctions(package);
        services.AddSingleton(new ScriptHostOptions { GrantedFunctions = [.. granted], FileRoots = [.. fileRoots] });
        AllowListStore allowList = options.AllowListStore ?? new AllowListStore();
        services.AddSingleton<IExecStepPolicy>(options.ExecPolicy ?? new AllowListExecPolicy(repoRoot, allowList));
        services.AddOddTools();
        options.ConfigureServices?.Invoke(services);

        ServiceProvider provider = services.BuildServiceProvider();
        try
        {
            provider.UseAITaskAgent();
            PipelineMiddlewareRegistry.Register(CostGuardMiddleware.Instance);
            PipelineMiddlewareRegistry.RegisterRange(options.Middlewares);

            provider.GetRequiredService<SchemaRegistry>().LoadFromFolderAsync(Path.Combine(package, "schemas")).GetAwaiter().GetResult();
            YamlPipeline pipeline = provider.GetRequiredService<YamlPipelineFactory>()
                .CreateFromYaml(File.ReadAllText(Path.Combine(package, "workflow.yaml")));
            return new OddRuntime(provider, options, package, granted, pipeline, allowList);
        }
        catch
        {
            provider.Dispose();
            throw;
        }
    }

    /// <summary>
    /// The context of a new run, with what the package reads from it (<c>repoRoot</c>, <c>docsRoot</c>, <c>autoCommit</c>, <c>taskDoc</c>) and the cost
    /// cap of the settings. A host that resumes a stored context keeps that one instead and only sets the cap again with <see cref="CostGuardMiddleware.SetLimit"/>.
    /// </summary>
    /// <param name="autoCommit">Lets the workflow commit a verified batch. Off unless the user asked for it for this run.</param>
    /// <param name="taskDoc">Path of the task document to resume (the <c>resume</c> branch of the workflow).</param>
    /// <param name="subscribers">Event handlers of this run (the SSE feed); null uses the engine's channel.</param>
    /// <param name="conversationId">Id of the conversation (<see cref="OddContextKeys.ConversationId"/>); null uses the context's correlation id.</param>
    public PipelineContext NewContext(bool autoCommit = false, string? taskDoc = null, IEnumerable<Func<IProgressEvent, CancellationToken, Task>>? subscribers = null, string? conversationId = null)
    {
        PipelineContext context = _services.GetRequiredService<PipelineContextFactory>().NewContext(subscribers);
        context.Metadata[OddContextKeys.RepoRoot] = new JValue(RepoRoot);
        context.Metadata[OddContextKeys.DocsRoot] = new JValue(DocsRoot);
        context.Metadata[OddContextKeys.AutoCommit] = new JValue(autoCommit);
        context.Metadata[OddContextKeys.ConversationId] = new JValue(string.IsNullOrWhiteSpace(conversationId) ? context.CorrelationId : conversationId.Trim());
        if (taskDoc != null)
        {
            context.Metadata[OddContextKeys.TaskDoc] = new JValue(taskDoc);
        }

        CostGuardMiddleware.SetLimit(context, Options.Settings.MaxCostUsd);
        PrepareContext(context);
        return context;
    }

    /// <summary>
    /// Attaches to a context what the tools read from it: the allow list, the tool limits and a fresh turn state (no pending permission request,
    /// no denials, write count at zero). <see cref="NewContext"/> does it; a host that resumes a stored context must call it again, because
    /// live objects are not serialized.
    /// </summary>
    public void PrepareContext(PipelineContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        context.Metadata[OddContextKeys.AllowList] = AllowList;
        context.Metadata[OddContextKeys.ToolOptions] = Options.Tools;
        context.Metadata[OddContextKeys.TurnState] = new OddTurnState();
        context.Metadata[OddContextKeys.ChildEnv] = ChildEnvironment.ForSteps();
        context.Metadata[OddContextKeys.ProjectName] = new JValue(ProjectName);
        context.Metadata.TryRemove(OddContextKeys.PendingPermission, out _);
    }

    /// <summary>
    /// The memory's project name: the repository folder's name as a memory segment (lowercase letters, digits, <c>-</c>, <c>_</c>); <c>project</c> when the folder
    /// has no usable characters. Stable for a repository, so every turn and every conversation writes under the same project.
    /// </summary>
    public string ProjectName
    {
        get
        {
            string folder = Path.GetFileName(Path.TrimEndingDirectorySeparator(Path.GetFullPath(RepoRoot)));
            try
            {
                return MemoryPath.SanitizeSegment(folder);
            }
            catch (MemoryInputException)
            {
                return "project";
            }
        }
    }

    /// <summary>Runs one turn of the package's workflow. A run that went over the cap ends with an error whose <c>OriginalException</c> is <see cref="CostLimitExceededException"/>.</summary>
    public async Task<IStepResult> RunAsync(JToken input, PipelineContext context, CancellationToken cancellationToken = default)
    {
        // The ambient context lets the per-call meter find this run's counters from inside the model service.
        using IDisposable scope = OddCostScope.Enter(context);
        IStepResult result = await Pipeline.ExecuteAsync(input, context, cancellationToken: cancellationToken);

        // ParallelStep and other composites rebuild their error from messages and drop the exception: put the typed one back.
        return result.HasError && result.Error?.OriginalException is null && CostGuardMiddleware.Exceeded(context) is { } cut
            ? ErrorStepResult.FromException(new EmptyStep(), cut)
            : result;
    }

    /// <summary>A pipeline from YAML text compiled with this engine (single scripts, experiments).</summary>
    public YamlPipeline CreatePipeline(string yaml) => _services.GetRequiredService<YamlPipelineFactory>().CreateFromYaml(yaml);

    /// <inheritdoc/>
    public void Dispose() => _services.DisposeAsync().AsTask().GetAwaiter().GetResult();

    private static string TimeoutText(TimeSpan timeout)
        => timeout.ToString("c", System.Globalization.CultureInfo.InvariantCulture);

    internal static bool IsUnder(string path, string root)
    {
        string full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        string top = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
        return full.Equals(top, StringComparison.OrdinalIgnoreCase)
            || full.StartsWith(top + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
    }

    private static IReadOnlyList<string> ReadRequestedHostFunctions(string package)
    {
        string path = Path.Combine(package, "manifest.json");
        if (!File.Exists(path))
        {
            return [];
        }

        JsonNode? names = JsonNode.Parse(File.ReadAllText(path))?["requires"]?["hostFunctions"];
        return names is JsonArray array ? [.. array.Select(n => n!.GetValue<string>())] : [];
    }

    /// <summary>The real services of the <c>ServiceType</c>s the providers name (the ones OpenAILLmService offers).</summary>
    private static void RegisterProviderServices(ServiceCollection services, JsonObject section, IReadOnlyDictionary<string, OddModelPrice> prices)
    {
        Dictionary<string, Type> known = new(StringComparer.OrdinalIgnoreCase)
        {
            ["openai"] = typeof(OpenAILlmService),
            ["openrouter"] = typeof(OpenRouterLlmService),
            ["azure-openai"] = typeof(AzureOpenAILlmService)
        };

        foreach ((string name, JsonNode? node) in section["Providers"]!.AsObject())
        {
            string type = node?["ServiceType"]?.GetValue<string>() ?? name;
            if (!known.TryGetValue(type, out Type? implementation))
            {
                throw new OddConfigurationException($"Provider service type '{type}' is not supported. Supported: {string.Join(", ", known.Keys)}.");
            }

            if (!services.Any(d => d.ServiceType == implementation))
            {
                services.AddSingleton(implementation);
                services.AddSingleton<ILlmService>(sp => new MeteringLlmService((ILlmService)sp.GetRequiredService(implementation), prices));
            }
        }
    }

    private static void Flatten(string prefix, JsonNode? node, Dictionary<string, string?> into)
    {
        switch (node)
        {
            case JsonObject o:
                foreach ((string key, JsonNode? value) in o)
                {
                    Flatten(prefix + ":" + key, value, into);
                }

                break;
            case JsonArray a:
                for (int i = 0; i < a.Count; i++)
                {
                    Flatten(prefix + ":" + i, a[i], into);
                }

                break;
            case JsonValue v:
                into[prefix] = v.ToString();
                break;
        }
    }
}
