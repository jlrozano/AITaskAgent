# AITaskAgent.Extensions.Llm.FileTools

File tools for AITaskAgent LLM steps: the model can list, search, read and edit files inside a sandbox of allowed
directories. The tools are `ITool` implementations (they derive from `LlmTool`), so they emit the usual tool events, spans
and metrics. C# files also get a Roslyn outline and declaration lookup.

| Tool | What it does |
|---|---|
| `view_file`, `view_file_outline`, `view_code_item` | Read a file, its outline, or named declarations |
| `list_dir`, `find_by_name`, `grep_search` | List a directory, glob search, text or regex search |
| `write_to_file`, `replace_file_content`, `multi_replace_file_content` | Create or edit files |

## Install

```shell
dotnet add package AITaskAgent.Extensions.Llm.FileTools --prerelease
```

It depends on `AITaskAgent.Extensions.Llm`.

## Minimal example

<!-- snippet: context
IServiceCollection services = null!;
-->
```csharp
using AITaskAgent.Configuration;
using AITaskAgent.FileTools;

services.AddAITaskAgent();

// The root is always allowed and relative paths resolve against it; the other directories are also allowed.
services.AddFileTools(rootDirectory: "/srv/agent/workspace", "/srv/agent/reference-docs");

// After building the provider, UseAITaskAgent() makes the tools available to the steps by name.
```

The roots can also come from the `AITaskAgent:FileTools` configuration section (`RootDirectory`,
`AdditionalAllowedDirectories`) with `services.AddFileTools(configuration)`.

`view_file` returns at most 800 lines per call and cuts lines at 2000 characters. `FileToolsConfiguration.MaxViewLines`
and `MaxViewLineChars` change both (0: no limit), and the tool's description states the ones in effect. It reads one file
(`AbsolutePath`) or several (`AbsolutePaths`), each under its own header and with its own error.

`grep_search` returns 50 matches per call (`Take`, `Skip`), with `ContextLines` lines around each one on request, and
cuts lines at 300 characters (`FileToolsConfiguration.MaxSearchLineChars`; 0: no limit).

## Documentation

- [File tools](https://github.com/jlrozano/AITaskAgent/blob/master/docs/guides/file-tools.md)
- [Tools](https://github.com/jlrozano/AITaskAgent/blob/master/docs/guides/tools.md), [Tag handlers](https://github.com/jlrozano/AITaskAgent/blob/master/docs/guides/tag-handlers.md)

License: MIT.
