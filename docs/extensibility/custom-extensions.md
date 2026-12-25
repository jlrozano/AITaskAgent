# Custom Extensions

An extension is the unit that adds capability to an AITaskAgent application: DI services, steps declarable in YAML, hooks, response types, tools
and templates. The LLM layer (`LlmExtension`), JavaScript (`ScriptExtension`), C# (`CSharpExtension`), the file tools (`FileToolsExtension`) and
each MCP server (`McpExtension`) are extensions the core does not know about: the core provides the contract and the registry, and the
application references the assemblies it wants and adds them.

The framework never loads assemblies or NuGet packages by itself. An extension is ordinary code compiled against `AITaskAgent.Abstractions` (for the
contract) and, if it needs the engine, against `AITaskAgent.Core`. Loading extensions at run time from NuGet packages or folders is optional and
lives in `AITaskAgent.NugetLoader`; see [Plugins](plugins.md).

## The contract

<!-- snippet: signatures -->
```csharp
// Shape of the contract, abridged (default bodies shown as comments): a reference, not code to compile.
// namespace AITaskAgent.Core.Abstractions (assembly AITaskAgent.Abstractions)
public interface IExtension
{
    string Name { get; }                                   // unique; a second extension with the same name is ignored
    void Register(IExtensionBuilder builder);

    Type? ConfigurationType => null;                       // the class whose properties are its configuration, if any
    JsonSchema? ConfigurationModel();                      // default: the schema of ConfigurationType, or null
    ExtensionInfo Info() => ExtensionInfo.Empty;           // declaration of what Register registers (used by plugin hosts)
    IReadOnlyDictionary<string, string?> ConfigurationDefaults(PluginContext context);   // default: empty
    IReadOnlyList<string> RootSections => [];
}

public interface IExtensionBuilder
{
    IServiceCollection Services { get; }
    IStepRegistry Steps { get; }                           // the same singleton DI hands out later
    IExtensionBuilder AddStep(Type stepType, string? tag = null);
    IExtensionBuilder AddStep<TStep>(string? tag = null) where TStep : IStep;
    IExtensionBuilder AddStepsFromAssembly(Assembly assembly);

    // Members with a default body: Plugin returns null; AddHook, AddResponseType, AddToolType, AddToolInstance,
    // AddToolSourceInstance and AddTemplateSourceInstance throw NotSupportedException; the two *FromAssembly
    // methods call AddHook / AddResponseType; AddScriptObject adds a RegisteredScriptObject to Services.
    PluginContext? Plugin { get; }
    IExtensionBuilder AddHook(string name, HookKind kind, MethodInfo method, string? description = null);
    IExtensionBuilder AddHooksFromAssembly(Assembly assembly);
    IExtensionBuilder AddResponseType(string name, Type type);
    IExtensionBuilder AddResponseTypesFromAssembly(Assembly assembly);
    IExtensionBuilder AddToolType(Type toolType);
    IExtensionBuilder AddToolInstance(object tool);
    IExtensionBuilder AddToolSourceInstance(object toolSource);
    IExtensionBuilder AddTemplateSourceInstance(object templateSource);
    IExtensionBuilder AddScriptObject(string name, Type type, Func<IServiceProvider, object>? factory = null, string? description = null);
}
```

Typed helpers live in the assemblies that own the types: `AddTool<T>()`, `AddTool(ITool)`, `AddToolSource(IToolSource)`, `AddTemplates(ITemplateSource)`,
`AddToolsFromAssembly`, `AddTemplatesFromAssembly` and `AddAllFromAssembly` in `AITaskAgent.Extensions.Llm`; `AddScriptObject<T>(name)` in
`AITaskAgent.Extensions.Script`.

`Register` runs once, when the application calls `services.AddExtension(...)`, and receives the service collection and that collection's step
registry. `ConfigurationType` points to the extension's configuration class (its options, or the shape of its section), and `ConfigurationModel()`
extracts its schema by reflection over the public properties with `set` or `init`, skipping `[JsonIgnore]`: it includes nested classes, lists and
string-keyed dictionaries, and marks as required only `[Required]` or C# `required` members. LLM, FileTools and MCP declare one; Script and C#
have no configuration and return `null`. Nothing in the framework validates configuration against it: it describes the configuration, for example to an
editor or a plugin host.

## An extension with a step and a service

The example registers a step declarable in YAML (`type: Uppercase`) and the service it depends on. The step is the one from
[Custom steps](custom-steps.md#declaring-a-step-in-yaml).

```csharp
using AITaskAgent.Configuration;
using AITaskAgent.Core.Abstractions;
using AITaskAgent.Core.Attributes;
using AITaskAgent.Core.Models;
using AITaskAgent.Core.StepResults;
using AITaskAgent.Core.Steps;
using Microsoft.Extensions.DependencyInjection;

public interface IGreetingSource { string Default { get; } }
public sealed class DefaultGreetingSource : IGreetingSource { public string Default => "hello"; }

[StepTag("Uppercase")]
public sealed class UppercaseStep(IGreetingSource? source = null)
    : StepBase("Uppercase", typeof(IStepResult), typeof(StepResult<string>))
{
    public string? Suffix { get; set; }            // YAML configuration: "suffix"

    protected override Task<IStepResult> ExecuteAsync(
        IStepResult input, PipelineContext context, int attempt,
        IStepResult? lastStepResult, CancellationToken cancellationToken)
    {
        string text = (input.Value?.ToString() ?? source?.Default ?? "").ToUpperInvariant();
        return Task.FromResult(CreateResult(text + Suffix));
    }
}

public sealed class TextExtension : IExtension
{
    public string Name => "MyCompany.Text";

    public void Register(IExtensionBuilder builder)
    {
        builder.Services.AddSingleton<IGreetingSource, DefaultGreetingSource>();
        builder.AddStep<UppercaseStep>();
    }
}

public static class TextServiceCollectionExtensions
{
    // The usual sugar: callers write AddTextExtension() and never see the class.
    public static IServiceCollection AddTextExtension(this IServiceCollection services)
        => services.AddExtension(new TextExtension());
}
```

The registry creates the step through DI, so constructor parameters are resolved from the `IServiceProvider` (parameters with a default value may stay
unresolved), and then populates its public settable properties from the YAML mapping. If the step takes dependencies, register them in `Register`.
Once the extension is added, the step is declared like this:

```yaml
name: demo
steps:
  - id: shout
    type: Uppercase
    suffix: "!"
```

## Hooks, validators and response types from an extension

```csharp
using AITaskAgent.Core.Abstractions;
using AITaskAgent.Core.Hooks;

public static class OrderHooks
{
    // The "after" form of the PostProcess slot: it must return Task (a void method does not bind to the slot).
    [Hook(Description = "Stamps the result.")]                 // registered as "OrderHooks.Stamp"
    public static Task Stamp(PostProcessArgs args) { /* change args.Result */ return Task.CompletedTask; }

    [Validator(Description = "Rejects empty results.")]        // registered as "OrderHooks.NotEmpty"
    public static Task<(bool IsValid, string? Error)> NotEmpty(ValidateArgs args)
        => Task.FromResult(args.Result.Value is null ? (false, "empty") : (true, (string?)null));
}

[ResponseType("Order")]
public sealed class Order { public decimal Total { get; set; } }

public sealed class OrdersExtension : IExtension
{
    public string Name => "MyCompany.Orders";

    public void Register(IExtensionBuilder builder)
    {
        builder.AddHooksFromAssembly(typeof(OrdersExtension).Assembly);         // HookRegistry, source "di"
        builder.AddResponseTypesFromAssembly(typeof(OrdersExtension).Assembly); // see the note below
    }
}
```

With `services.AddExtension(...)`, `AddHook`/`AddHooksFromAssembly` put the methods in the collection's `HookRegistry` (created by
`services.GetOrAddHookRegistry()`), where YAML `hooks:`, `validators:` and `resultValidators:` find them by name. The signatures each slot accepts are
in [Hooks and validators](../guides/hooks-and-validators.md); the YAML side is in
[YAML pipelines](../guides/yaml-pipelines.md#hooks-and-validators-on-any-step).

> **Note: `[ResponseType]` is not wired in a plain host.** `AddResponseType` only adds a `RegisteredResponseType(Name, Type)` service; no framework code
> reads it, so `outputSchema: Order` does not resolve until the host registers the schema itself:
>
> ```csharp
> // using AITaskAgent.Core.Abstractions; using AITaskAgent.Core.Execution; using AITaskAgent.YAML.Schemas;
> SchemaRegistry schemas = app.Services.GetRequiredService<SchemaRegistry>();
> foreach (RegisteredResponseType r in app.Services.GetServices<RegisteredResponseType>())
>     if (ResponseSchemaBuilder.Build(r.Type) is { } schema)
>         schemas.Add(r.Name, schema);
> ```

## Adding it to the application

`AddExtension` is in `AITaskAgent.Configuration` and comes in two forms: with an instance (`services.AddExtension(new TextExtension())`) and generic
(`services.AddExtension<TextExtension>()`, for extensions with a parameterless constructor). It is idempotent by `Name`: adding the same extension
twice, or calling `AddFileTools()` or `AddAITaskAgentLlm()` twice, registers its services and steps once. Parameterized extensions must put the
parameter in the name, as `McpExtension` does with `AITaskAgent.Mcp:{server}`; that one registers each server as a keyed `IMcpToolProvider`
under its name and the unkeyed `IMcpToolProvider` with `TryAdd`, so an unkeyed resolution gets the first MCP server of the collection.

Order matters in one case: `AddExtension` needs the step registry, which `AddAITaskAgentCore()` creates (or `GetOrAddStepRegistry()`, which
`AddExtension` calls itself). If the application registered `IStepRegistry` by type or with a factory, `GetOrAddStepRegistry` throws, because the
registry must be an instance to be filled before the service provider exists.

## Rules for a registrable step

`IStepRegistry.Add` rejects with `ArgumentException` types that do not implement `IStep`, abstract types, interfaces and open generics, and with
`InvalidOperationException` (naming both types) a tag already taken by another type; registering the same type with the same tag twice does nothing.
The tag is the explicit one, else the class's `[StepTag]`, else the **class name**: a step without `[StepTag]` can be registered with
`AddStep<T>()` (in a plugin host, whose builder is an `ExtensionCapture`, the fallback is the full class name instead; see [Plugins](plugins.md)). Only `AddStepsFromAssembly` (and `IStepRegistry.AddFromAssembly`) skips classes without `[StepTag]`. An unknown tag in `Create`
throws `KeyNotFoundException` listing the registered tags in order.

A design consequence: `TemplateLlmStep<,>` and `IntentionAnalyzerStep<>` are open generics (not registrable) and `RouterStep` requires its routes in
the constructor (the registry could not create it), and `LlmExtension` only registers `YamlLlmStep` (tag `LlmStep`). If a step needs typed variants, write a concrete
non-generic step configured through properties.

A step that needs a specific context (for example a derived `PipelineContext` of your own) declares it with `RequiredContext`, and the pipeline fails
before running anything if it does not get one. The default context factory is replaced by deriving from `PipelineContextFactory` and registering
the derived class, as `LlmExtension` does with `LlmPipelineContextFactory` (it only replaces the core's factory, not one the application registered
itself). See [Custom steps](custom-steps.md#steps-that-need-a-specific-context) and [ARCHITECTURE-v2](../ARCHITECTURE-v2.md).

## What an extension does not do

It has no `Unregister` and is not discovered by itself: the project reference and the `AddExtension` call are explicit (run-time discovery is what
[Plugins](plugins.md) add). It does not read `IConfiguration` through the contract (`IExtensionBuilder` does not expose it); an extension that needs
configuration reads it from `builder.Services` with options, like any other service (`FileToolsExtension` gets its roots through its constructor).
And it is not notified when another extension is added: if it depends on another extension's services, it must document that or check at the point
of use.

## See also

- [Custom steps](custom-steps.md): writing the step and declaring it in YAML.
- [Plugins](plugins.md): loading extensions from NuGet packages or folders at run time, trust and the describable-step contract.
- [Hooks and validators](../guides/hooks-and-validators.md): slots, signatures and registration by name.
- [YAML pipelines](../guides/yaml-pipelines.md): grammar and step configuration.
- [Extensions](../api-reference/extensions.md): the registration calls one by one.
