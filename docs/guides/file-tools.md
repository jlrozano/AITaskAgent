# File Tools

`FileTools` (package `AITaskAgent.Extensions.Llm.FileTools`, project `FileTools/FileTools.csproj`, namespace
`AITaskAgent.FileTools`) gives an LLM step a set of
tools to list, search, read and edit files inside a sandbox of allowed directories. The tools are ordinary
`ITool` implementations (they derive from `LlmTool` through `BaseFileTool`), so they emit the usual tool events, spans
and metrics, and the model calls them like any other tool.

Use them when an agent has to work on a folder of text files: a code assistant, a document editor, a step that
reads input files the user named. Do not use them as a general file API for your own code: they are shaped for a
model (JSON arguments, text results, error messages written as guidance for the model).

## Available tools

| Tool name (as the model sees it) | Class | Read-only | What it does |
|---|---|---|---|
| `view_file` | `ViewFileTool` | yes | Shows a file with 1-based line numbers. By default at most 800 lines per call (the first 800 when `StartLine`/`EndLine` are omitted) and lines over 2000 characters are cut, with the cut marked; both limits are [settings](#other-settings). Arguments: `AbsolutePath`, `AbsolutePaths`, `StartLine`, `EndLine`. `AbsolutePaths` reads several files in one call (one of the two arguments is required): each file comes under its own header, the range and the limits apply to each, and a file that is missing, outside the sandbox or unreadable reports its error in its place while the others are shown. A refused path given only as `AbsolutePath` fails the call. |
| `write_to_file` | `WriteToFileTool` | no | Creates the file `TargetFile`, or replaces a whole file when `Overwrite` is `true`. Content in `CodeContent` (one string) or `CodeLines` (array of lines). Missing directories are created. |
| `replace_file_content` | `ReplaceFileContentTool` | no | Replaces one contiguous block of `TargetFile` with `ReplacementContent`: `TargetContent` must match text exactly inside the line window `StartLine`..`EndLine`; more than one match in the window is an error unless `AllowMultiple` is `true`. |
| `multi_replace_file_content` | `MultiReplaceFileContentTool` | no | Same as above for several non-contiguous blocks of one file (`ReplacementChunks`). |
| `list_dir` | `ListDirTool` | yes | Lists the children of a directory (`DirectoryPath`; empty = the root). |
| `find_by_name` | `FindByNameTool` | yes | Recursive glob search (`Pattern`, default `**/*`; `Extensions`, `Excludes`, `Directory`). Paginated with `Skip`/`Take` (50 results by default, at most 100). `.git`, `bin` and `obj` are always excluded. |
| `grep_search` | `GrepSearchTool` | yes | Text or regex search (`Query`, `IsRegex`, `CaseInsensitive`, `SearchPath`, `Includes`). Returns JSON with `Filename`, `LineNumber`, `LineContent`; 50 matches per call (`Take`, at most 100), `Skip` pages through the rest, and `ContextLines` (none by default, at most 20) adds the numbered lines around each match as `Before` and `After`. Each line is cut to 300 characters by default ([setting](#other-settings)). |
| `view_file_outline` | `ViewFileOutlineTool` | yes | Outline of classes and functions: Roslyn for `.cs` files, a regular-expression outline for `.py`, `.js`, `.ts`, `.jsx` and `.tsx`; other extensions answer that the outline is not supported. |
| `view_code_item` | `ViewCodeItemTool` | yes | Shows named declarations (`File`, `NodePaths` such as `Order.Total` or `Order.total(int,String)` for an overload). C# is built in; other languages need an `ICodeItemLocator` (see below). |

Tool arguments are matched case-insensitively and a few aliases are accepted (`path` for `DirectoryPath` or
`AbsolutePath`, for instance), because models are not consistent about argument names. A call whose JSON does not
parse gets a `TOOL_CALL_ERROR` text back that tells the model to retry.

`grep_search` and `find_by_name` skip `.git`, `bin` and `obj` (and `grep_search` also `node_modules`). `grep_search`
also skips binary files and, in a directory search, files over 1 MB. Results are sorted by path, so a capped result is the same on every run.
A file is binary by its content, whatever its extension: it starts with a PDF header, or its first 64 KB hold a NUL byte
(images, Office documents, archives, executables); text with a UTF-16 or UTF-32 BOM, and Latin-1 text, are text. `view_file`
answers `Binary file content not displayed.` for one; `view_file_outline`, `view_code_item`, `replace_file_content` and
`multi_replace_file_content` return an error and leave the file as it is.

## Registration

Every overload of `AddFileTools` registers the nine tools as transient `ITool` services through
`FileToolsExtension`. They reach `AvailableTools.Instance` (and so a step's `tools` list) when you call
`UseAITaskAgent()` on the built provider.

```csharp
using AITaskAgent.Configuration;
using AITaskAgent.FileTools;
using Microsoft.Extensions.DependencyInjection;

var services = new ServiceCollection();
services.AddLogging();
services.AddAITaskAgent();

// The root is explicit: relative paths resolve against it and it is always allowed.
services.AddFileTools(rootDirectory: "/srv/agent/workspace", "/srv/agent/reference-docs");

var provider = services.BuildServiceProvider();
provider.UseAITaskAgent();   // copies the ITool services into AvailableTools.Instance
```

| Overload | Configuration it applies |
|---|---|
| `AddFileTools()` | None: `FileToolsConfiguration` is left as it is. |
| `AddFileTools(string rootDirectory, params string[] additionalAllowedDirectories)` | Sets the root and adds the extra directories. |
| `AddFileTools(Action<FileToolsOptions> configure)` | Same, from `FileToolsOptions.RootDirectory` and `AdditionalAllowedDirectories`. |
| `AddFileTools(IConfiguration configuration)` | Binds the `AITaskAgent:FileTools` section to `FileToolsOptions` and applies it. |
| `services.AddExtension(new FileToolsExtension(options))` | What `AddFileTools()` calls (the other overloads apply their options first and then call it); `options`, applied when the extension registers, may be null. |

Only the `IConfiguration` overload reads `appsettings.json`; `AddFileTools()` does not read the section:

```json
{
  "AITaskAgent": {
    "FileTools": {
      "RootDirectory": "/srv/agent/workspace",
      "AdditionalAllowedDirectories": [ "/srv/agent/reference-docs" ]
    }
  }
}
```

<!-- snippet: context
IServiceCollection services = null!;
IConfiguration configuration = null!;
-->
```csharp
services.AddFileTools(configuration);
```

An empty `RootDirectory` leaves the current root untouched; it does not reset it.

## The sandbox and how paths resolve

All the configuration lives in the static class `FileToolsConfiguration`, which every tool reads on every call.

- **`RootDirectory`**: relative paths resolve against it, and it is always allowed. **When nothing sets it, it is
  `<current working directory>/workspace`**, never the executable's folder.
- **`AllowedDirectories`**: the root first, then the directories added with `AddAllowedDirectory`. Each tool calls
  `IsAllowed` on the resolved path and throws `UnauthorizedAccessException` when it is outside all of them.
- **`AddAllowedDirectory(path)`** widens the sandbox at run time (returns `false` when the directory was already
  allowed); `ClearAdditionalAllowedDirectories()` drops every added directory.
- **`SetRootDirectory(path)`** moves the root; the previous root stays allowed (it is returned) unless the new root
  already contains it.

How a tool argument becomes a path (`BaseFileTool.ResolvePath`):

| Argument | Resolves to |
|---|---|
| empty or missing | the root |
| relative (`src/Program.cs`) | `<root>/src/Program.cs` |
| starts with `/` or `\` but has no drive (`/src/Program.cs`) | also relative to the root: `<root>/src/Program.cs` (on Linux and macOS, see the note) |
| starts with `/workspace/` and the root has no `workspace` folder | the prefix is dropped, then as above |
| absolute with a drive (`C:/data/x.txt`), or any other rooted path | used as is, then checked against the allowed directories |

Relative paths never resolve against the additional directories: to reach one, the model has to give an absolute
path. Tell it which directories it has, for example through template variables in the system prompt, as
`Samples/FileToolsTestApp` does.

> [!NOTE]
> On Linux and macOS every absolute path starts with `/`, so `ResolvePath` decides which one is meant. The path is
> taken as absolute when it lies in the root or an allowed directory (`/home/user/project/src/x.cs` with that root),
> or when nothing of that name exists under the root and its first folder exists at the filesystem root (`/etc/passwd`,
> `/tmp/x.txt`); an absolute path outside the allowed directories is then refused, as on Windows. Otherwise it is
> relative to the root: `/src/Program.cs` means `<root>/src/Program.cs` unless the machine has a `/src` folder and the
> root has no `src/Program.cs`.

The containment check follows symbolic links and junctions at every level of the path before comparing (a part of
the path that does not exist yet is kept as written), compares with a trailing separator (a root `data` does not allow
`data2`), ignores case on Windows and macOS but not on Linux, and fails closed: a malformed path is reported as not
allowed. `find_by_name` and `grep_search` check every hit, so a glob with `..` cannot leave the sandbox.

### Other settings

| Member | Default | Effect |
|---|---|---|
| `MaxViewLines` | 800 | Most lines one `view_file` call returns. 0: no limit, so a call without `StartLine`/`EndLine` returns the whole file. A negative value is refused. |
| `MaxViewLineChars` | 2000 | Characters `view_file` shows of each line before cutting it. 0: no limit. It does not change what `grep_search` shows. A negative value is refused. |
| `MaxSearchLineChars` | 300 | Characters `grep_search` shows of each line, matching or of context, before cutting it. 0: no limit. A negative value is refused. |
| `DefaultEncoding` | ISO-8859-1 (Latin-1) | Encoding for files that have no BOM and are not valid UTF-8. Every read decodes by BOM, then UTF-8, then this encoding; an edited file is written back with the encoding it was read with (a new file is UTF-8 without BOM). |
| `SearchExcludedDirectories` | empty | Full paths that `grep_search` does not enter in a directory search; a file there can still be read by path. |
| `HiddenFromDiscovery` | null | `Func<string, bool>` over full paths: `grep_search` (directory search), `find_by_name` and `list_dir` skip what it returns `true` for. It does not block a path given explicitly. A predicate that throws is treated as "not hidden". |

The description and usage guidelines of `view_file` state the limits in effect; with no line limit they tell the model to
read the whole file in one call, without `view_file_outline` first. Like the rest of `FileToolsConfiguration` they are
process-wide, and they are set in code (they are not part of `FileToolsOptions`):

```csharp
using AITaskAgent.FileTools;

FileToolsConfiguration.MaxViewLines = 0;      // whole files
FileToolsConfiguration.MaxViewLineChars = 0;  // whole lines
FileToolsConfiguration.MaxSearchLineChars = 0; // and in grep_search
```

Removing the limits of the tool does not remove those on the way to the model:

- **Sliding window.** `AITaskAgent:Conversation:SlidingWindowMaxTokens` is 8192 by default, and earlier results that do
  not fit are left out of the next request of the same turn (see [Configuration](configuration.md)). Size it to the model.
- **Claude Code, `ToolMode: InProcess`.** The tools are served over MCP and Claude Code saves a large result to a file
  instead of showing it to the model ([MCP output limits](https://code.claude.com/docs/en/mcp#mcp-output-limits-and-warnings):
  50,000 characters and 25,000 tokens by default). The provider option `InProcessMaxResultSizeChars` raises it, up to
  500,000 characters per result ([Claude Code provider](../../ClaudeCodeLlmService/README.md#76-options-in-inprocess-and-limits)).
  The files of one `view_file` call make one result.

## Writing behaviour

- Writes go through a temporary file next to the target and a single move, so a failure never leaves a half-written
  file.
- A write whose text the file's encoding cannot represent (an emoji in a Latin-1 file, for instance) is refused with
  an error naming the characters; nothing is written.
- The replace tools keep the file's line endings: only the matched text changes, and the replacement takes the line
  break style of the matched text.
- `write_to_file` with neither `CodeContent` nor `CodeLines` is an error (it does not create an empty file; pass
  `""` for that), and an existing file is not touched unless `Overwrite` is `true`.

## Writing files from the response: `WriteFileTagHandler`

`FileTools.Streaming.WriteFileTagHandler` lets the model write a file by typing a tag in its answer instead of
calling a tool:

```text
<write_file path="notes/summary.md" summary="Meeting summary">
...file content...
</write_file>
```

It is a tag handler, not a tool: `AddFileTools` does **not** register it. Add it to the step's `TagHandlers`:

<!-- snippet: context
LlmAgent agent = null!;
IServiceProvider provider = null!;
-->
```csharp
var step = new TemplateLlmStep<StepResult<string>, LlmStringStepResult>(
    name: "FileAgent",
    agent: agent,
    tools: ["view_file", "list_dir", "grep_search"])
{
    TagHandlers = [new WriteFileTagHandler(provider.GetRequiredService<ILogger<WriteFileTagHandler>>())]
};
```

The `path` attribute is combined with the current `RootDirectory` and checked with the same `IsAllowed` as the tools,
read at the moment the tag completes, so a run-time `SetRootDirectory` or `AddAllowedDirectory` applies to it too.
See [Tag handlers](tag-handlers.md) for how tags are parsed and reported.

## Other languages in `view_code_item`

`ICodeItemLocator` (`AITaskAgent.FileTools.CodeItems`) finds declarations by name in a file. `view_code_item` asks
the locators in order and uses the first non-null answer; the built-in Roslyn locator for C# always answers last.
Register yours in the service collection (`services.AddSingleton<ICodeItemLocator, MyJavaLocator>()`): the tool is
resolved with every registered `ICodeItemLocator`.

## Example

A step that may read and search the project folder and write through the tag. Besides `FileTools` it needs an LLM
provider (here `AITaskAgent.Extensions.Llm.OpenAI`) and `Microsoft.Extensions.Hosting`, and an `AITaskAgent:LlmProviders`
section in `appsettings.json` with the profile the step uses; without it `env.GetAgent()` throws
`InvalidOperationException` (`LLM profile or agent 'default' is not configured. ...`):

```json
{
  "AITaskAgent": {
    "LlmProviders": {
      "Providers": {
        "OpenAI": { "ServiceType": "openai", "BaseUrl": "https://api.openai.com/v1", "ApiKey": "${OPENAI_API_KEY}" }
      },
      "Profiles": {
        "default": { "Provider": "OpenAI", "Model": "gpt-4o-mini" }
      },
      "DefaultProfile": "default"
    }
  }
}
```

`Host.CreateApplicationBuilder` reads `appsettings.json` from the content root, which is the current directory; see
[Quick start](../getting-started/quick-start.md) for the rest of the LLM configuration.

```csharp
using AITaskAgent.Configuration;
using AITaskAgent.Core.StepResults;
using AITaskAgent.FileTools;
using AITaskAgent.FileTools.Streaming;
using AITaskAgent.LLM.Abstractions;
using AITaskAgent.LLM.Configuration;
using AITaskAgent.LLM.Results;
using AITaskAgent.LLM.Steps;
using AITaskAgent.Core.Execution;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

var builder = Host.CreateApplicationBuilder(args);
builder.Services.AddSingleton<ILlmService, OpenAILLmService.OpenAILlmService>();
builder.Services.AddAITaskAgent();
builder.Services.AddFileTools(Directory.GetCurrentDirectory());

var host = builder.Build();
host.Services.UseAITaskAgent();   // the tools must be in AvailableTools before the step is built

var env = host.Services.GetRequiredService<IOptions<LlmEnvironment>>().Value;
var step = new TemplateLlmStep<StepResult<string>, LlmStringStepResult>(
    name: "FileAgent",
    agent: env.GetAgent(),   // the default profile, as an agent
    tools: ["list_dir", "find_by_name", "grep_search", "view_file"],
    promptTemplateString: "{{input}}",
    systemTemplateString: "You work on the files under {{context.root}}. Use the tools to read; write files with the write_file tag.")
{
    TagHandlers = [new WriteFileTagHandler(host.Services.GetRequiredService<ILogger<WriteFileTagHandler>>())]
};
step.SetVariable("root", FileToolsConfiguration.RootDirectory);

var pipeline = host.Services.GetRequiredService<IPipeline>();
var result = await pipeline.ExecuteAsync("Files", [step], "List the C# files and summarise Program.cs into notes.md");
Console.WriteLine(result.HasError ? result.Error?.Message : result.Value);
```

`TemplateLlmStep` looks its tool names up in `AvailableTools.Instance` **when it is constructed**: build the step after
`UseAITaskAgent()`. A name that is not registered is dropped with a warning on the first run.

## Pitfalls

- **The configuration is process-wide.** `FileToolsConfiguration` is static: two hosts or two pipelines in one process
  share the root and the allowed directories, and the last `AddFileTools(...)` or `SetRootDirectory` wins. A host that
  needs separate sandboxes needs separate processes.
- **Registration applies the configuration immediately.** The overloads with a root call `FileToolsConfiguration`
  while you are still registering services, before the provider is built.
- **A stale sample comment.** The comment in `Samples/FileToolsTestApp/Program.cs` says that without a root the tools
  fall back to the executable's directory. The code does not: the fallback is `<current working directory>/workspace`
  (`FileToolsConfiguration.RootDirectory`).
- **Rooted paths on Unix** resolve under the root (see the note above), so additional allowed directories outside the
  root cannot be reached on Linux or macOS by an absolute path.
- **Denials are exceptions.** A path outside the sandbox throws `UnauthorizedAccessException` inside the tool; the LLM
  step's tool loop catches it and returns `Error executing tool: Access denied: ...` to the model, and the step goes on.
- **It is not an OS sandbox.** The tools run with the process's permissions; the allowed directories only restrict
  what these tools accept.

## See also

- [Tools](tools.md) — `ITool`, `LlmTool` and how a step uses tools
- [Tag handlers](tag-handlers.md) — the `write_file` tag and other in-text actions
- [MCP integration](mcp.md) — tools served by external MCP servers
- [`Samples/FileToolsTestApp`](../../Samples/FileToolsTestApp/README.md) — interactive console agent with `/addFolder` and `/setMainPath`
