# Extensions

`AITaskAgent.Configuration.*`

## Service registration

From v2 registration is split by assembly. The two-step shape is unchanged: `Add...` on the collection, then
`UseAITaskAgent()` on the **built** provider.

<!-- snippet: signatures -->
```csharp
// AITaskAgent.Core (namespace AITaskAgent.Configuration)
public static class ServiceCollectionExtensions
{
    public static IServiceCollection AddAITaskAgentCore(this IServiceCollection services);
    public static IServiceProvider   UseAITaskAgentCore(this IServiceProvider serviceProvider);
    public static IServiceCollection AddAITaskAgentEventTelemetry(this IServiceCollection services,
        Action<EventTelemetryOptions>? configure = null);                                  // turns on Observability:EventTelemetry
}

// AITaskAgent.Extensions.Llm (namespace AITaskAgent.Configuration)
public static class LlmServiceCollectionExtensions
{
    public static IServiceCollection AddAITaskAgent(this IServiceCollection services);      // Core + LLM
    public static IServiceCollection AddAITaskAgentLlm(this IServiceCollection services);   // only the LLM extension
    public static IServiceCollection AddLlmEnvironmentValidator(this IServiceCollection services); // ILlmEnvironmentValidator (TryAdd)
    public static IServiceProvider   UseAITaskAgent(this IServiceProvider serviceProvider); // UseCore + conversation storage + register ITools
}

// AITaskAgent.Yaml (namespace AITaskAgent.YAML.Configuration)
public static class YamlServiceCollectionExtensions
{
    public static IServiceCollection AddAITaskAgentYaml(this IServiceCollection services);
}

// AITaskAgent.Extensions.Script (namespace AITaskAgent.Script.Configuration)
public static class ScriptServiceCollectionExtensions
{
    public static IServiceCollection AddScriptExtension(this IServiceCollection services);
    public static IServiceCollection AddScriptLibrary(this IServiceCollection services, IScriptLibrary library);
    public static IServiceCollection AddScriptHostFunction(this IServiceCollection services, IScriptHostFunction function);
    public static IServiceCollection ConfigureScriptHost(this IServiceCollection services, ScriptHostOptions options);
    public static IServiceCollection ConfigureJsValidators(this IServiceCollection services, JsValidatorOptions options);
    public static IServiceCollection AddScriptObject<T>(this IServiceCollection services, string name,
        Func<IServiceProvider, T>? factory = null, string? description = null) where T : class;
}

// AITaskAgent.Extensions.CSharp (namespace AITaskAgent.CSharp)
public static class CSharpServiceCollectionExtensions
{
    public static IServiceCollection AddCSharpExtension(this IServiceCollection services);                          // registers the CSharpStep tag
    public static IServiceCollection AddCSharpUnit(this IServiceCollection services, CSharpUnit unit, string packageName); // registers the compiled unit
}

// AITaskAgent.Core: extensions and the step registry (namespace AITaskAgent.Configuration)
public static class ExtensionServiceCollectionExtensions
{
    public static IServiceCollection AddExtension(this IServiceCollection services, IExtension extension);
    public static IServiceCollection AddExtension<TExtension>(this IServiceCollection services) where TExtension : IExtension, new();
    public static IStepRegistry      GetOrAddStepRegistry(this IServiceCollection services);
    public static HookRegistry       GetOrAddHookRegistry(this IServiceCollection services);
}
```

`AddAITaskAgent()` is `AddAITaskAgentCore()` plus `AddAITaskAgentLlm()`; an application without LLM steps (for instance one
that only runs YAML pipelines with `ScriptStep`) uses `AddAITaskAgentCore()` and `UseAITaskAgentCore()`. Both
`AddAITaskAgent*` forms take no `IConfiguration` argument: they bind `AITaskAgentOptions` from the `IConfiguration`
already present in DI, under the `AITaskAgent` root section.

`UseAITaskAgentCore()` applies the process-wide observability switches (`EnableTracing`, `EnableMetrics`, `IncludeContent`,
`MaxContentChars`), forces creation of the `IPipeline` and `PipelineContextFactory` singletons
(the factory publishes itself to a static field used by `PipelineContextFactory.Create`) and builds the `EventTelemetryBridge`
when `Observability:EventTelemetry:Enabled` is on. `UseAITaskAgent()` does all of that, builds the `IConversationStorage` (so a
wrong `Storage:Conversation` fails at startup) and registers every `ITool` resolvable from DI into `AvailableTools.Instance`.
Skipping it leaves `PipelineContextFactory.Create` throwing `InvalidOperationException` until something resolves the factory.

`AddExtension` runs `IExtension.Register` against the collection and its step registry and is idempotent by
`IExtension.Name`: a second extension with the same name is ignored, so calling `AddFileTools()` twice no longer
registers its tools twice. `GetOrAddStepRegistry` creates the `IStepRegistry` singleton as an *instance* (with the
core steps) the first time, so registration code can fill it before the provider exists; it throws if someone
registered `IStepRegistry` by type or factory. `GetOrAddHookRegistry` does the same for hooks: it returns the collection's `HookRegistry`
instance, registering it as `HookRegistry` and `IHookRegistry` the first time, so a host can call `.Add(name, kind, delegate)` before the
provider is built; `AddHook` / `AddHooksFromAssembly` of an extension go there with source `di`.

The extensions shipped in this repository are `LlmExtension` (`AddAITaskAgentLlm`), `ScriptExtension`
(`AddScriptExtension`), `CSharpExtension` (`AddCSharpExtension`), `FileToolsExtension` (`AddFileTools`) and
`McpExtension` (`AddMcpToolProvider`). Writing your own is covered in
[Custom extensions](../extensibility/custom-extensions.md); loading them at run time from NuGet packages or folders is covered in
[Plugins](../extensibility/plugins.md).

### IExtension and IExtensionBuilder

`AITaskAgent.Core.Abstractions` (assembly `AITaskAgent.Abstractions`). Members with a body are default interface members.

<!-- snippet: signatures -->
```csharp
public interface IExtension
{
    string Name { get; }                                   // unique; a second extension with the same name is ignored
    void Register(IExtensionBuilder builder);
    Type? ConfigurationType => null;                       // class whose public properties are its configuration
    JsonSchema? ConfigurationModel();                      // default: TypeSchemaBuilder.Build(ConfigurationType, configuration: true)
    ExtensionInfo Info() => ExtensionInfo.Empty;           // what it declares it will register (information only)
    IReadOnlyDictionary<string, string?> ConfigurationDefaults(PluginContext context);   // default: none
    IReadOnlyList<string> RootSections => [];              // top-level sections a plugin host lifts to the configuration root
}

public interface IExtensionBuilder
{
    IServiceCollection Services { get; }
    IStepRegistry Steps { get; }
    PluginContext? Plugin => null;                         // identity and folder when a host loads it as a plugin; null otherwise

    IExtensionBuilder AddStep(Type stepType, string? tag = null);
    IExtensionBuilder AddStep<TStep>(string? tag = null) where TStep : IStep;
    IExtensionBuilder AddStepsFromAssembly(Assembly assembly);

    IExtensionBuilder AddHook(string name, HookKind kind, MethodInfo method, string? description = null);
    IExtensionBuilder AddHooksFromAssembly(Assembly assembly);          // [Hook], [Validator], [ResultValidator] methods
    IExtensionBuilder AddResponseType(string name, Type type);
    IExtensionBuilder AddResponseTypesFromAssembly(Assembly assembly);  // [ResponseType] classes

    IExtensionBuilder AddToolType(Type toolType);                       // ITool class with a parameterless constructor
    IExtensionBuilder AddToolInstance(object tool);
    IExtensionBuilder AddToolSourceInstance(object toolSource);         // IToolSource
    IExtensionBuilder AddTemplateSourceInstance(object templateSource); // ITemplateSource
    IExtensionBuilder AddScriptObject(string name, Type type, Func<IServiceProvider, object>? factory = null, string? description = null);
}
```

The builder that `services.AddExtension(...)` hands to `Register` implements every method above except `Plugin` (always `null` there),
`AddHooksFromAssembly`, `AddResponseTypesFromAssembly` and `AddScriptObject`, which keep their default bodies. Its `AddHook` puts the
method in the collection's `HookRegistry` (source `di`), and `AddToolType` / `AddToolInstance` / `AddToolSourceInstance` register
singletons under `ITool` / `IToolSource`, so a tool type added there is built by DI. Note that its `AddResponseType` only
registers a `RegisteredResponseType(Name, Type)` service that no framework code reads: the host has to add the schema to `SchemaRegistry`
itself (see [Custom extensions](../extensibility/custom-extensions.md#hooks-validators-and-response-types-from-an-extension)). The default bodies that throw
`NotSupportedException` (`AddHook`, `AddResponseType`, `AddToolType`, `AddToolInstance`, `AddToolSourceInstance`,
`AddTemplateSourceInstance`) only apply to a builder of your own that does not override them. `AddHooksFromAssembly` and
`AddResponseTypesFromAssembly` have default bodies that discover the attributed members (`ExtensionDiscovery`) and call
`AddHook` / `AddResponseType`; `AddScriptObject` by default adds a `RegisteredScriptObject` to `Services`. `ITool` and the typed tool
forms live in `AITaskAgent.Extensions.Llm`.

`ExtensionInfo` is the declaration returned by `Info()`: `Entries` (a list of `ExtensionEntry(string Kind, string Name, string? Type = null, string? Description = null)`, where `Type` is a
class's full name), `Of(kind)`,
`With(...)`, `Merge(...)` and the static `Difference(declared, actual)`; `ExtensionInfo.Empty` is the default. The kinds are the constants of
`ExtensionKinds` (`step`, `tool`, `toolSource`, `hook`, `validator`, `resultValidator`, `responseType`, `templateSource`, `configuration`,
`rootSection`, `scriptObject`, `scriptLibrary`). `ExtensionCapture` is an `IExtensionBuilder` that registers nothing and only keeps what
`Register` asked for; `ExtensionCapture.ActualInfo(extension?)` returns that as an `ExtensionInfo`, so a host that loads the extension as a
plugin can compare it with `Info()` through `ExtensionInfo.Difference`.

**Source:** [IExtension.cs](../../AITaskAgent.Abstractions/Abstractions/IExtension.cs), [ExtensionInfo.cs](../../AITaskAgent.Abstractions/Abstractions/ExtensionInfo.cs),
[ExtensionCapture.cs](../../AITaskAgent.Abstractions/Abstractions/ExtensionCapture.cs)

### Registered Services

Core (`AddAITaskAgentCore`) registers the options, `IPipeline`, `ITemplateRendered`, `IEventChannel`, `EventTelemetryBridge`, `IPipelineContextStorage`, `PipelineContextFactory`, `ICacheService` and the `IStepRegistry`; the LLM extension adds `ILlmEnvironmentValidator`, the `LlmEnvironment` binding, `ILlmAgentResolver`, `IConversationStorage`, `ITools`, `LlmCircuitBreakerRegistry`, the transient `ConversationContext`, the LLM steps of its assembly, and replaces the factory with `LlmPipelineContextFactory` (only if the registered one is the core's).

| Service | Implementation | Lifetime |
|---------|----------------|----------|
| `IOptions<AITaskAgentOptions>` | Bound from `AITaskAgent` section | Singleton |
| `IOptions<PipelineOptions>` | Derived from `AITaskAgentOptions.Timeouts` | Singleton |
| `IConfigureOptions<LlmEnvironment>` | Binds `AITaskAgent:LlmProviders` | Singleton |
| `ILlmEnvironmentValidator` | `LlmEnvironmentValidator` (`AddLlmEnvironmentValidator`) | Singleton (`TryAdd`) |
| `ILlmAgentResolver` | The current `IOptionsMonitor<LlmEnvironment>` value | Transient (`TryAdd`) |
| `IPipeline` | `Pipeline` | Singleton (`TryAdd`) |
| `ITemplateRendered` | `TinyTemplateRendered` | Singleton (`TryAdd`) |
| `IEventChannel` | `EventChannel` | Singleton (`TryAdd`) |
| `EventTelemetryBridge` | - (built by `UseAITaskAgentCore` only when `Observability:EventTelemetry:Enabled`) | Singleton (`TryAdd`) |
| `IStepRegistry` | `StepRegistry` instance with the core's `[StepTag]` steps (`GetOrAddStepRegistry`) | Singleton |
| `IPipelineContextStorage` | Chosen by `AITaskAgent:Storage:Context`: `memory` (default, `InMemoryPipelineContextStorage`) or `file` (`FilePipelineContextStorage`, needs `Directory`) | Singleton (`TryAdd`) |
| `PipelineContextFactory` | - | Singleton (`TryAdd`) |
| `ICacheService` | `MemoryCacheService` (registered, but no framework code consumes it) | Singleton (`TryAdd`) |
| `IConversationStorage` | Chosen by `AITaskAgent:Storage:Conversation`: `memory` (default, `InMemoryConversationStorage`), `file` (JSON) or `yaml` (needs `Directory`) | Singleton (`TryAdd`) |
| `ITools` | `AvailableTools.Instance` | Singleton |
| `LlmCircuitBreakerRegistry` | - | Singleton (`TryAdd`) |
| `ConversationContext` | - | Transient |

> `AddAITaskAgent()` registers `LlmCircuitBreakerRegistry` (singleton, `TryAdd`): one
> `CircuitBreaker` per configured LLM provider, built from `CircuitBreakerOptions` and the
> provider's own `CircuitBreaker` section, used by every LLM step. `RateLimiter` is **not**
> registered: it is an options-driven helper (`RateLimitOptions`) constructed by whoever needs it —
> see [Resilience](../guides/resilience.md). `ITemplateProvider` is likewise not registered;
> `FileTemplateProvider` is constructed explicitly with the folder that holds the templates.

### Usage

```csharp
using AITaskAgent.Configuration;
using AITaskAgent.LLM.Abstractions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

IConfiguration configuration = new ConfigurationBuilder().AddJsonFile("appsettings.json").Build();

var services = new ServiceCollection();
services.AddSingleton<IConfiguration>(configuration);
services.AddLogging();

// One or more LLM services; the config binder matches them by ILlmService.Name
services.AddSingleton<ILlmService, GeminiLlmService.GeminiLlmService>();
services.AddSingleton<ILlmService, OpenAILLmService.OpenAILlmService>();

services.AddAITaskAgent();

var provider = services.BuildServiceProvider();
provider.UseAITaskAgent();
```

The same shape works on a host builder:

```csharp
using AITaskAgent.Configuration;
using Microsoft.Extensions.Hosting;

var builder = Host.CreateApplicationBuilder(args);
builder.Services.AddAITaskAgent();
var app = builder.Build();
app.Services.UseAITaskAgent();
```

---

## PipelineContextFactory

<!-- snippet: signatures -->
```csharp
// AITaskAgent.Core
public class PipelineContextFactory
{
    public PipelineContextFactory(IEventChannel? eventChannel, IServiceProvider serviceProvider, IPipelineContextStorage storage);

    protected IServiceProvider ServiceProvider { get; }

    public static PipelineContext Create(
        IEnumerable<Func<IProgressEvent, CancellationToken, Task>>? subscribers = null);

    // Same as Create, through this factory instance
    public PipelineContext NewContext(
        IEnumerable<Func<IProgressEvent, CancellationToken, Task>>? subscribers = null);

    protected virtual PipelineContext CreateContext(IEventChannel? eventChannel);

    public static Task<PipelineContext> CreateFromId(string id);
}

// AITaskAgent.Extensions.Llm (namespace AITaskAgent.LLM.Conversation.Context)
public class LlmPipelineContextFactory(
    IEventChannel? eventChannel, IServiceProvider serviceProvider, IPipelineContextStorage storage)
    : PipelineContextFactory(eventChannel, serviceProvider, storage)
{
    public static LlmPipelineContext Create(
        ConversationContext? conversation = null,
        IEnumerable<Func<IProgressEvent, CancellationToken, Task>>? subscribers = null);

    // A new context whose conversation is the stored one with that id (a new, empty one with that id when none is stored)
    public static Task<LlmPipelineContext> CreateForConversationAsync(
        IServiceProvider services,
        string conversationId,
        IEnumerable<Func<IProgressEvent, CancellationToken, Task>>? subscribers = null,
        CancellationToken cancellationToken = default);
}
```

`PipelineContextFactory.Create(conversation)` no longer exists: a context with an already loaded conversation is
created with `LlmPipelineContextFactory.Create(conversation)`. `Create` is static and reads the singleton captured during `UseAITaskAgent()`. When `subscribers`
are supplied, the context gets its own `EventChannel` instead of the shared singleton, so events
from that run stay isolated.

```csharp
using AITaskAgent.LLM.Conversation.Context;

var conversation = new ConversationContext();   // or one loaded from IConversationStorage
var context = LlmPipelineContextFactory.Create(conversation);
context.Metadata["userId"] = "user-123";
```

`CreateFromId` rehydrates a suspended context from `IPipelineContextStorage` (`KeyNotFoundException` when nothing is stored under the id).

---

## Pipeline Middleware Registration

`AITaskAgent.Core.Execution.ServiceProviderPipelineMiddlewareExtensions`

<!-- snippet: signatures -->
```csharp
public static class ServiceProviderPipelineMiddlewareExtensions
{
    public static IServiceProvider RegisterPipelineMiddleware<TMiddleware>(this IServiceProvider serviceProvider)
        where TMiddleware : class, IPipelineMiddleware;

    public static IServiceProvider RegisterPipelineMiddlewares(
        this IServiceProvider serviceProvider,
        params Type[] middlewareTypes);
}
```

The middleware is resolved from DI, or created with `ActivatorUtilities` when it is not registered,
and then stored in the static `PipelineMiddlewareRegistry` (the same instance registered twice is kept once). Middlewares are
global — they apply to every pipeline execution in the process, in registration order.

<!-- snippet: context
IHost app = null!;

class ContextBroadcastMiddleware : IPipelineMiddleware
{
    public Task<IStepResult> InvokeAsync(IStep step, IStepResult input, PipelineContext context,
        Func<CancellationToken, Task<IStepResult>> next, CancellationToken cancellationToken) => next(cancellationToken);
}
-->
```csharp
// ContextBroadcastMiddleware is a sample class (Samples/PipelineVisualizer); app is the built host.
app.Services.UseAITaskAgent();
app.Services.RegisterPipelineMiddleware<ContextBroadcastMiddleware>();
```

---

## LLM Configuration Access

There is no `ILlmProviderResolver`. The bound configuration is a single `LlmEnvironment` object
read through `IOptions<T>`:

<!-- snippet: context
IServiceProvider serviceProvider = null!;
-->
```csharp
using AITaskAgent.LLM.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

var env = serviceProvider.GetRequiredService<IOptions<LlmEnvironment>>().Value;

LlmProfile profile = env.GetProfile("default"); // model + inference + fallbacks
LlmAgent agent = env.GetAgent("default");       // what a step runs as: a profile + instructions, tools, skills
LlmProvider provider = env.Providers["Gemini"];  // connection + model catalogue with prices
```

Binding is an `IConfigureOptions<LlmEnvironment>`, so it runs the first time the environment is resolved
(`IOptions<LlmEnvironment>`, `ILlmAgentResolver`, usually the first LLM step), not at startup: neither `UseAITaskAgent()` nor
`UseAITaskAgentCore()` resolves it and there is no `ValidateOnStart`. A host that wants the error at startup resolves
`IOptions<LlmEnvironment>.Value` right after `UseAITaskAgent()`. Binding then fails loudly for a profile without a `Provider` or pointing at an unknown provider,
a provider whose `ServiceType` matches no registered `ILlmService.Name`, a property the provider's service requires and does not default (`BaseUrl` for most; `ApiVersion` for `azure-openai`) or a missing
`Model`, a fallback pointing at an unknown provider or without a `Model`, or a `DefaultProfile` that is
not among the configured profiles. See [LLM Namespace](llm-namespace.md).

---

## Configuration Keys

<!-- snippet: signatures -->
```csharp
public static class AITaskAgentConfigurationKeys
{
    public const string RootSection    = "AITaskAgent";
    public const string LlmProviders   = "AITaskAgent:LlmProviders";
    public const string Observability  = "AITaskAgent:Observability";
    public const string Timeouts       = "AITaskAgent:Timeouts";
    public const string Conversation   = "AITaskAgent:Conversation";
    public const string Storage        = "AITaskAgent:Storage";
    public const string ContextStorage = "AITaskAgent:Storage:Context";
    public const string ConversationStorage = "AITaskAgent:Storage:Conversation";
}
```

The circuit breaker and the rate limiter are bound from `AITaskAgent:CircuitBreaker` and `AITaskAgent:RateLimit`
(`AITaskAgentOptions`), which have no key constant. `AITaskAgent:Storage` (`StorageOptions`) has two entries, `Context` and `Conversation`, each
`{ "Type": ..., "Directory": ... }`. `Context` accepts `memory` (default) or `file`; `Conversation` accepts `memory` (default), `file` (JSON) or `yaml`.
A file type without `Directory`, or a type not valid for the entry, is an `InvalidOperationException` naming the key. A storage the
application registers itself takes precedence over this section.

**Source:** [ServiceCollectionExtensions.cs](../../AITaskAgent.Core/Configuration/ServiceCollectionExtensions.cs),
[ExtensionServiceCollectionExtensions.cs](../../AITaskAgent.Core/Configuration/ExtensionServiceCollectionExtensions.cs),
[LlmServiceCollectionExtensions.cs](../../AITaskAgent.Extensions.Llm/Configuration/LlmServiceCollectionExtensions.cs)
