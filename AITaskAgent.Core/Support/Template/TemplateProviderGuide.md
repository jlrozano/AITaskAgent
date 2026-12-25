# Template Provider System - Usage Guide

## Overview
The template provider system allows you to externalize LLM prompts into markdown files, making them easier to maintain, version, and test.

## Components

### ITemplateProvider
Interface for loading templates by name: `GetTemplate(name)` returns the raw text (or null) and `Render(name, model)` renders it.

### FileTemplateProvider
File-based implementation with intelligent caching:
- **LRU (Least Recently Used)**: Evicts oldest accessed items
- **TTL (Time To Live)**: Items expire after 5 minutes (default)
- **Size-based**: Cache limited to 1MB (default) with 10% margin
- **File format**: `.md` (markdown). A name is accepted with or without the extension: `critic_prompt` and `critic_prompt.md` both load `critic_prompt.md`. A name that resolves outside the folder (`../x`) is treated as missing
- **Missing template**: `Render` returns null, or throws `FileNotFoundException` when `validateTemplates: true`
- **Engine**: the optional `templateEngine` (`ITemplateRendered`); when null, `TinyTemplateRendered` is used with the template folder as base directory for includes

### Template-based LLM Steps

#### TemplateLlmStep<TIn, TOut> (Stateful)
Uses the conversation of the `LlmPipelineContext` for stateful conversation history.

```csharp
var templateProvider = new FileTemplateProvider(
    folderPath: "templates",
    templateEngine: new TinyTemplateRendered(), // optional
    enableCache: true,
    ttl: TimeSpan.FromMinutes(5),
    maxCacheSizeBytes: 1_048_576 // 1MB
);

// Constructor: (name, agent, templateProvider, tools, promptTemplateString, systemTemplateString)
var criticStep = new TemplateLlmStep<ParallelResult, CriticResult>(
    "Critic",
    criticAgent,                // LlmAgent
    templateProvider,
    null,                       // tool names
    "critic_prompt",
    "critic_system"
);
```

With a provider, the prompt and system strings are looked up as template **names** first. If the prompt name is omitted it defaults to the agent's `PromptTemplate` or `"{name}_prompt.md"`; if the system one is omitted, the step has none of its own when the agent has a `SystemPrompt` (the agent's is used), and `"{name}_system.md"` otherwise; `FileTemplateProvider` loads those defaults as they are (it does not add a second `.md`).

How a string is resolved (`PromptTemplateResolver.Resolve`, shared by `TemplateLlmStep`, `StatelessTemplateLlmStep` and the YAML `LlmStep`):

1. With a provider, `Render(name, model)` is tried first; a template found by that name is the result.
2. Not found, and the string is a single line ending in `.md`: `InvalidOperationException` (a template file name is never sent to the model as the prompt).
3. Not found otherwise: the string is rendered as inline template text (with a warning in the log when it is a single word, which is probably a misspelled name).
4. Without a provider: always rendered as inline text.

#### StatelessTemplateLlmStep<TIn, TOut> (Stateless)
Creates clean conversation context for each execution.

```csharp
var writerStep = new StatelessTemplateLlmStep<UserIntentionResponse, LlmStringStepResult>(
    "Writer",
    writersRole,
    templateProvider,
    null,
    "writer_prompt",
    "writer_system"
);
```

---

## Template Syntax

Templates use the `TinyTemplateRendered` syntax (see [TemplateEngineExamples.md](TemplateEngineExamples.md)). Inside template-based steps the model is `{ Input, Context }`: `Input` is the step input's `Value`, `Context` the pipeline metadata plus step variables. Property names are matched case-insensitively.

### Basic Interpolation
```markdown
Hello {{Input.User.Name}}, your score is {{Input.Score}}. Session: {{Context.sessionid}}
```

### Nested Properties
```markdown
{{Input.User.Address.City}}
```

### Arrays
```markdown
First item: {{Input.Items[0].Name}}
```

### Default Values
```markdown
{{Input.MissingProp ?? N/A}}
```

### Pipe Filters

#### CSV (Token-Efficient)
```markdown
Here's the data:
{{ Input.DatabaseResults | csv }}
```

#### JSON
```markdown
Config: {{ Input.Settings | json }}
```

#### JSON Indented
````markdown
```json
{{ Input.Settings | json "indent" }}
```
````

#### Date Formatting
```markdown
Date: {{ Input.Timestamp | date "yyyy-MM-dd" }}
```

There is no number-formatting filter.

---

## File Organization

```
templates/
├── critic_prompt.md
├── critic_system.md
├── writer_prompt.md
├── writer_system.md
├── outliner_prompt.md
└── rewriter_prompt.md
```

---

## Cache Behavior

### Production (Cache Enabled)
```csharp
var provider = new FileTemplateProvider(
    "templates",
    enableCache: true,
    ttl: TimeSpan.FromMinutes(5),
    maxCacheSizeBytes: 1_048_576
);
```

- Templates loaded once, cached for 5 minutes
- Cache evicts LRU items when size exceeds 1.1MB (until it is back under 1MB)
- Minimal file I/O

### Development (Cache Disabled)
```csharp
var provider = new FileTemplateProvider(
    "templates",
    enableCache: false
);
```

- Templates reloaded on every call
- Changes reflected immediately
- Useful for testing/development

---

## Migration Example

### Before (Manual String Concatenation)
```csharp
var results = parallelResult.Value; // IReadOnlyDictionary<string, IStepResult>
var draft1 = (results.GetValueOrDefault("Writer1") as LlmStringStepResult)?.Value ?? "No draft 1";
var draft2 = (results.GetValueOrDefault("Writer2") as LlmStringStepResult)?.Value ?? "No draft 2";

var prompt = $@"Analyze the following two drafts:

Draft 1:
{draft1}

Draft 2:
{draft2}";
var systemPrompt = "You are a harsh literary critic...";
```

### After (Template-Based)
```csharp
var criticStep = new StatelessTemplateLlmStep<ParallelResult, CriticResult>(
    "Critic",
    criticRole,
    templateProvider,
    null,
    "critic_prompt",
    "critic_system"
);
```

**critic_prompt.md**:
```markdown
Analyze the following two drafts of the same story.

## Draft 1
{{Input.Writer1.Value ?? No draft 1}}

## Draft 2
{{Input.Writer2.Value ?? No draft 2}}
```

**critic_system.md**:
```markdown
You are a harsh literary critic. Be constructive but demanding.
```

---

## Templates contributed by plugins: `ITemplateSource`

`ITemplateSource` (`AITaskAgent.Support.Template`) is how an extension or plugin brings its own templates:

```csharp
public sealed class MyTemplates : ITemplateSource
{
    public ITemplateProvider? Create(PluginContext context) =>
        new FileTemplateProvider(Path.Combine(context.Folder, "templates"));
}
```

It is registered from an `IExtension` with `builder.AddTemplates(new MyTemplates())` or
`builder.AddTemplatesFromAssembly(assembly)` (`AITaskAgent.LLM.Configuration.ExtensionBuilderToolExtensions`), which add
it as an `ITemplateSource` service.

> [!NOTE]
> The framework only registers the sources. Nothing in the framework chains their providers after the host's own
> templates: the host has to read `GetServices<ITemplateSource>()`, call `Create` and combine the providers itself.
> The workflow designer sample (`Samples/WorkflowDesigner.Core/Plugins/PluginWiring.cs`) is the host that does this
> in this repository. See [Plugins](../../../docs/extensibility/plugins.md).

## Benefits

1. **Separation of Concerns**: Prompts separate from code
2. **Version Control**: Track prompt changes in git
3. **A/B Testing**: Easy to swap templates
4. **Collaboration**: Non-developers can edit prompts
5. **Token Optimization**: Use the `| csv` filter for tabular data
6. **Maintainability**: Centralized prompt management
