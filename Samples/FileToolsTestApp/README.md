# FileToolsTestApp

This project is a C# console application (.NET 10, `net10.0`) designed to work with file and directory manipulation tools, and to integrate with artificial intelligence (AI) services to provide automated assistance.

## Main Purpose

The project acts as an **"interactive AI agent"** that lets users perform advanced operations on files and directories inside the authorized directories (at startup, the project directory; more can be added at run time). It uses a language model (LLM) to interpret the user's commands and execute specific actions through built-in tools.

## Key Components

### 1. Initial Configuration (`Main`)
- **Project Directory**: Starts from `AppContext.BaseDirectory` and, if the path contains `bin`, goes up three levels to the project folder.
- **Log Recording**: Configures Serilog (level `Verbose`) to save one file per run, `logs/trace_<yyyyMMdd_HHmmss>.log`; the files from earlier runs are kept.
- **Application Configuration**: Loads `appsettings.json`, `appsettings.{DOTNET_ENVIRONMENT}.json` (by default `Development`, optional) and environment variables. The `${VAR}` placeholders in API keys are expanded from environment variables.

### 2. Services and Tools
- **Dependency Injection (DI)**:
  - Registers the framework services (`AddAITaskAgent`), the file tools (`AddFileTools(projectDir)`, which makes the project folder the root of the sandbox) and four LLM services: `OpenAILlmService`, `AzureOpenAILlmService`, `OpenRouterLlmService` and `GeminiLlmService`.
- **Available Tools**:
  - `FileTools`: For file and directory operations (all of them except `write_to_file`).
  - File writing through the `<write_file>` tag in the model's response (`WriteFileTagHandler`), not as a tool.

### 3. AI Agent
- **Agent Prompt**:
  - The system prompt (in Spanish) gives the model the main directory and the other allowed directories, refreshed after every `/setMainPath` or `/addFolder`; relative paths resolve against the main directory only.
  - It answers in Spanish and uses the available tools to help the user. `MaxToolIterations` is 500.
- **User Interaction**:
  - The user types commands in the console, and the agent answers with the LLM profile chosen at startup: the one passed as an argument, or the one picked from a menu if there are several profiles (Enter = `DefaultProfile`).
  - Examples of requests: listing or searching files, reading them, editing them, writing new files.
  - Console commands: `/setMainPath <path>` (`FileToolsConfiguration.SetRootDirectory`; the previous root stays allowed), `/addFolder <path>` (`FileToolsConfiguration.AddAllowedDirectory`), `/folders` (lists the allowed directories), `salir` / `exit`.
  - The step is called directly (`IStep.ExecuteAsync` followed by `FinalizeAsync`), not through `IPipeline`, so `RetryMiddleware` does not run.

### 4. Events and Logs
- **Event Recording**: The events from `IEventChannel` (tags, streaming of the response, tools and progress) are shown in the console; they are not saved to a separate file.
- **Error Handling**: Critical errors are recorded in the logs and shown to the user.

## Execution Flow

1. **Initialization**:
   - Configures logs, loads settings and registers services.
   - Chooses the LLM profile.
2. **Interaction Loop**:
   - The user types commands in the console.
   - The agent processes the command using the AI model and the available tools.
   - Shows results or errors in the console.
3. **Shutdown**:
   - Closes the logs (`Log.CloseAndFlush`).

## Configuration Files

- **`appsettings.json`**:
  - Defines three providers (`OpenRouterBase`, `Gemini`, `AzureOpenAI`) and three profiles (`default` → OpenRouter `nvidia/nemotron-3-super-120b-a12b:free`, `gemini` → `gemini-2.5-flash`, `azure` → `gpt-5.4`), with `DefaultProfile: azure` and parameters such as `Temperature` and `MaxTokens`.
- **`appsettings.Development.json`** (local, excluded from git):
  - Overrides the API keys (and the Azure endpoint) for the development environment.

## Usage Example

1. **Start**:
   ```bash
   dotnet run --project Samples/FileToolsTestApp            # from the repository root
   dotnet run --project Samples/FileToolsTestApp -- gemini  # a profile name skips the profile menu
   ```
2. **Interaction**:
   ```text
   [Usuario]: List the files in the current directory.
   [Agente]: Program.cs, appsettings.json, ...
   ```
   (`[Usuario]`/`[Agente]` are the console's own labels; the agent answers in Spanish.)
3. **Output**:
   - Logs are saved to `logs/trace_<yyyyMMdd_HHmmss>.log`.

## Notes

- The comment in `Program.cs` that says the tools would otherwise "fall back to the executable's directory" is out of date: without a root, `FileToolsConfiguration.RootDirectory` is `<current working directory>/workspace`.
- When neither the requested profile nor `DefaultProfile` exists, the sample falls back to the first provider with a hard-coded `gpt-4o` model. Do not copy that fallback.

## See also

- [File tools](../../docs/guides/file-tools.md) — the tools, the sandbox and the path rules
- [Tag handlers](../../docs/guides/tag-handlers.md) — the `write_file` tag
