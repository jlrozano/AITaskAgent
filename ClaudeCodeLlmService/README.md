# ClaudeCodeLlmService

An `ILlmService` provider (`ServiceType: "claude-code"`) that replaces the HTTP call to a model with running **Claude Code as a program**: each call starts `claude -p`, writes the prompt to its stdin and reads the result from its JSON output. It exists for people who have Claude Code with a subscription and no API key.

The provider never handles keys and is not a proxy: `claude` uses its own login. The provider refuses to pass `ANTHROPIC_API_KEY` and similar variables to the process, because with them `claude` would bill an API account instead of the subscription (`ClaudeCodeCommand.ForbiddenEnvironment`).

Everything below describes the code in `ClaudeCodeLlmService/`. Where a behaviour depends on how Claude Code itself reacts, the text says so and names the Claude Code version it was observed with (2.1.319 or 2.1.325); other versions may differ.

## Contents

1. [When to use it](#1-when-to-use-it)
2. [Quick start](#2-quick-start)
3. [How it maps onto the framework](#3-how-it-maps-onto-the-framework)
4. [The life of a call](#4-the-life-of-a-call)
5. [Prompt, system prompt and attachments](#5-prompt-system-prompt-and-attachments)
6. [Tool modes: Native, Tags and InProcess](#6-tool-modes-native-tags-and-inprocess)
7. [In-process mode (InProcess)](#7-in-process-mode-inprocess)
8. [Claude Code hooks as C# callbacks](#8-claude-code-hooks-as-c-callbacks)
9. [Live activity](#9-live-activity)
10. [Session per conversation](#10-session-per-conversation)
11. [Resuming at the turn cap](#11-resuming-at-the-turn-cap)
12. [Isolation, permissions, writing and allowed commands](#12-isolation-permissions-writing-and-allowed-commands)
13. [Process environment and security](#13-process-environment-and-security)
14. [Prompt cache](#14-prompt-cache)
15. [Concurrency, quota and retries](#15-concurrency-quota-and-retries)
16. [Errors](#16-errors)
17. [Usage and cost](#17-usage-and-cost)
18. [Streaming and reasoning](#18-streaming-and-reasoning)
19. [MCP server for framework tools (ToolMcpServer)](#19-mcp-server-for-framework-tools-toolmcpserver)
20. [Options reference](#20-options-reference)
21. [What stays on disk](#21-what-stays-on-disk)
22. [Pitfalls and known limitations](#22-pitfalls-and-known-limitations)
23. [Not implemented](#23-not-implemented)
24. [See also](#24-see-also)

## 1. When to use it

Use this provider when a profile should run on a Claude Code subscription instead of an API key: text generation, analysis of local files with Claude Code's own tools, or a tool loop driven by the framework. Do not use it when you need per-token billing control, sampling parameters (`Temperature`, `TopP`, `Stop`) or low latency: every call starts a process, and the provider adds a few seconds of start-up per call.

Requirements:

- Claude Code installed and logged in on the machine that runs the host (`claude` must work from a terminal).
- A `ProjectReference` to `ClaudeCodeLlmService`, or a reference to the package `AITaskAgent.Extensions.Llm.ClaudeCode`, from the host (the assembly and the namespace keep the names `ClaudeCodeLlmService` and `AITaskAgent.ClaudeCode`). The provider depends only on `AITaskAgent.Extensions.Llm`; `ToolMcpServer` (section 19) also uses `AITaskAgent.Core` types, which that package brings.

## 2. Quick start

Register the service:

<!-- snippet: context
IServiceCollection services = null!;
-->
```csharp
using AITaskAgent.ClaudeCode;

services.AddClaudeCodeLlmService();
```

`AddClaudeCodeLlmService()` (`ClaudeCodeServiceCollectionExtensions.cs`) registers `ClaudeCodeLlmService` as a singleton and inserts its `ILlmService` registration **at the head** of the collection. The last `ILlmService` registered is the one `GetService<ILlmService>()` returns, and a subscription provider must not become the default by registration order. The call is idempotent.

Declare a provider and a profile in `appsettings.json`:

```json
{
  "AITaskAgent": {
    "LlmProviders": {
      "Providers": {
        "ClaudeCode": {
          "ServiceType": "claude-code",
          "Inference": {
            "RequestTimeoutSeconds": 900,
            "Options": { "Tools": "", "MaxConcurrentRequests": 2 }
          }
        }
      },
      "DefaultProfile": "Writer",
      "Profiles": {
        "Writer": { "Provider": "ClaudeCode", "Model": "sonnet" }
      }
    }
  }
}
```

`BaseUrl` is omitted here: the provider then looks `claude` up in `PATH`. `Tools: ""` leaves Claude Code without built-in tools: text in, text out. `DefaultProfile` is needed because the binder rejects a configuration whose default profile (`default` unless named) does not exist. `RequestTimeoutSeconds` limits each attempt of the provider, but the pipeline also cuts the whole step at its step timeout, 10 minutes by default (`AITaskAgent:Timeouts:DefaultStepTimeout`, or the step's own `Timeout`): raise it when a call may run longer. See [docs/guides/configuration.md](../docs/guides/configuration.md) for the general shape of providers and profiles, and [docs/guides/llm-steps.md](../docs/guides/llm-steps.md) for the steps that use a profile.

## 3. How it maps onto the framework

The provider receives an `LlmRequest` like any other and reinterprets some of its fields, because there is no endpoint and no key:

| Framework field | Meaning in this provider |
|---|---|
| `ServiceType` | `claude-code` (`ClaudeCodeLlmService.ServiceName`). |
| `BaseUrl` of the provider | Optional **path of the `claude` executable**. `Describe()` declares `BaseUrl` as not required, with default `claude` (`ClaudeCodeProviderSchema.cs`). A bare name is looked up in `PATH` (with `.exe` on Windows). Scripts (`.cmd`, `.bat`, `.ps1`, `.sh`, `.vbs`, `.js`) are rejected because their arguments would go through a shell. The `CliPath` option wins over `BaseUrl`. |
| `ApiKey`, `ApiVersion` | Not used; the schema does not declare them. |
| `Model` of the profile | An alias (`sonnet`, `opus`, `haiku`) or a full model id, passed as `--model` when not empty. `ListModelsAsync` returns the three aliases as a fixed list; a full id can be typed by hand (`AllowsCustomModel: true`). |
| `Inference.Options` | All the settings of section 20. `BaseLlmStep` merges provider and profile options (scalars: the profile wins; **arrays are united**, so a profile cannot shorten a provider list). |
| `RequestTimeoutSeconds` | Limit per attempt. Absent: 600 s. `0` or negative: no limit. Above 86,400: no limit. The pipeline's step timeout (10 minutes by default, across all attempts) still applies. |
| `MaxTokens` | Only with `PassMaxTokens: true`, as `CLAUDE_CODE_MAX_OUTPUT_TOKENS`. |
| JSON `ResponseFormat` | An instruction at the end of the system prompt, with the JSON Schema when there is one. |
| `Message.Attachments` | Temporary files that Claude Code reads with its `Read` tool (section 5.1). |
| `UseStreaming` of the profile | The framework calls `InvokeStreamingAsync`, which yields text as it arrives (section 18). |
| `Tools` | Depends on `ToolMode` (section 6): ignored or rejected in `Native`, a text catalog in `Tags`, native tools served from the host process in `InProcess`. In the last two the provider returns `ToolCalls` and the framework loop runs them. |
| `Conversation.Metadata` | Session state (`claude-code.session`), the key of a live `InProcess` turn (`claude-code.live-turn`), the activity observer (`claude-code.activity-observer`) and the hooks (`claude-code.hooks`). |
| `LlmProfile.Fallbacks` | Failures are typed `LlmProviderException`s, so the step moves to its fallback provider as with any other provider. |

`Temperature`, `TopP` and `Stop` have no equivalent in `claude -p` and are not read. Reasoning is set with the `Effort` option (`--effort`), which `Describe()` marks as the schema's reasoning option (`x-reasoning`: `low`, `medium`, `high`, `xhigh`, `max`). The schema published by `Describe()` does not declare the sampling properties and has `additionalProperties: false`: a key in `Inference.Options` that is not in the schema is ignored.

**Cost.** The cost of a call is the `total_cost_usd` that the CLI reports (`LlmResult.CostUsd`), not the one the framework would compute from the provider's `Models` list: `BaseLlmStep` only fills the cost from that list when the provider left it empty. Declaring prices in `Models` mainly avoids the host's "model without price" warning. The exception is streaming, where the step uses the list price (section 18).

## 4. The life of a call

This is the sequence for `Native` and `Tags`; in-process mode spreads one turn over several invocations of the same process (section 7).

```mermaid
sequenceDiagram
  participant P as BaseLlmStep
  participant S as ClaudeCodeLlmService
  participant G as Concurrency gate
  participant K as claude process
  participant O as Activity observer
  P->>S: InvokeAsync or InvokeStreamingAsync
  S->>S: read settings, build prompt and attachments, decide session
  S->>G: check quota cool-down, wait for a slot
  S->>K: start with argument list, write prompt to stdin
  loop every stream-json line
    K-->>S: line
    S-->>O: tool use, tool result, assistant text
    S-->>P: text chunks, streaming only
  end
  K-->>S: result line, process exits
  S->>S: interpret result, record usage
  S-->>P: LlmResult
```

1. **Settings and prompt.** `ClaudeCodeSettings.From` collects every configuration problem into one `ArgumentException` that surfaces as `InvalidSettings`. An attachment that cannot be given to Claude Code surfaces as `NotSupported`. Neither starts a process nor is retried.
2. **Configuration warnings.** Logged once per service instance: options ignored in `Tags`, `OutputMode: Json` forced to `Stream`, tool hooks in `Tags`, an `OnMaxTurns` that does not apply, and `Isolation: Safe` or `None` on a call with file tools. In `Native`, framework tools in the request are handled by `FrameworkTools` (section 6).
3. **Live turn.** If the conversation carries the key of a live `InProcess` turn, the provider tries to continue it first (section 7).
4. **Session.** Only with `SessionMode: Conversation` (section 10).
5. **Retries and gate.** The quota cool-down is checked before each attempt and again after getting a concurrency slot; the attempt runs inside the slot.
6. **Command.** Resolves the executable, creates the temp folder and working directory, composes the system prompt, writes attachment files, builds arguments and environment.
7. **Process.** Empty environment filled only with what the command allows, prompt to stdin as UTF-8 without BOM, stdout read line by line. If the stream monitor asks to stop (turn cap, quota, MCP server not connected), the whole process tree is killed. With hooks, the transport is the interactive one (section 8).
8. **After the process.** A resumed session that no longer exists is repeated as a new session; a stop for `MaxTurns` with `OnMaxTurns: ResumeForAnswer` resumes once to ask for the answer (section 11).
9. **Interpretation.** Failures are typed (section 16). On success: tokens from `result.usage`, cost, the main model from `modelUsage`, the context window, and `FinishReason.Length` when `stop_reason` is `max_tokens`.
10. **Session state and Tags.** Session state is written only after a successful call; in `Tags` with tools, the answer is parsed for tags (section 6.2).

Each call logs an Information line `Invoking claude-code ...` before starting (prompt and system sizes, built-in tools, MCP servers, hooks, commands, effective isolation, `MaxTurns`, prompt cache mode, session) and `claude-code <model> answered in ...` after it (turns, tokens with cache read and write, output, list cost, denied permissions, tool summary). The prompt itself is never logged unless `TracePrompt: true` and the log level is Trace.

## 5. Prompt, system prompt and attachments

`claude -p` takes a single prompt, so the whole conversation travels in each call unless a session per conversation is used (section 10). In `Native` and `Tags` the prompt goes to stdin as text; in `InProcess` and in any call with hooks, as a JSON user message of the interactive transport. `ClaudeCodePrompt.Build` takes the history with `GetMessagesForRequest` (respecting the step's sliding window) and splits it in two:

- **System prompt**: the request's `SystemPrompt`, plus the content of every `system` message of the history not already included, plus the JSON instruction when the request asks for `JsonObject`, plus the tool catalog in `Tags`. With none of these, `"You are a careful assistant. Follow the user's instructions exactly."`.
- **Prompt**: a single user message goes as it is, which is the usual case of a stateless step. Any other history goes as a transcript with a fixed header and `[user]`, `[assistant]` and `[tool result: <name>]` blocks. In `Native`, assistant tool calls are written as `[assistant tool call: name(args)]`; in `Tags`, as `<tool name="...">{...}</tool>` tags. A user message with attachments is followed by one line per attachment (section 5.1).

**Where the system prompt goes** (`SystemPromptMode`): `Replace` (default) writes it to a temporary file passed with `--system-prompt-file`, which replaces Claude Code's own system prompt (no coding-agent persona, fewer tokens); `Append` uses `--append-system-prompt-file`; `InPrompt` puts it before the prompt, separated by `---`. The temporary file is deleted when the call ends.

**Hints paragraph** (`ClaudeCodeHints`). When configured, a paragraph is prepended to the system prompt, separated by `---`:

- The `ToolNameHints` table (name used by the step's instructions → name in the Claude Code session), whenever it has pairs. In `InProcess` without `ToolNameHints`, a general rule about the tool-name prefix goes instead (section 7.4).
- Only when the call has built-in, MCP or in-process tools: where the files are (`AddDirs`, only together with `ToolNameHints` or `DenyReadPaths`), a warning about blocked folders (`DenyReadPaths`), `VerifyHint` (request fragments are hints; open the code before asserting and cite the full path and range) and `TurnBudgetHint` (how many round trips are left, only when `MaxTurns` is greater than 0).

The provider does not guess name pairs: `ToolNameHints` comes from the configuration.

### 5.1 Attachments

The prompt travels as text, so an image or PDF cannot go inside it. With `Attachments: Files` (default) each attachment is saved as a temporary file and the prompt tells the model to open it with Claude Code's `Read` tool, which reads images and PDFs (`ClaudeCodeAttachments.cs`). This costs one extra round trip per attachment. `Attachments: Reject` makes any call with attachments fail with `NotSupported` (not retriable). See [docs/guides/attachments.md](../docs/guides/attachments.md) for how attachments are added to a conversation.

**Supported types**, by `MediaType` (case ignored, parameters such as `; charset=utf-8` ignored): `image/png`, `image/jpeg`, `image/webp`, `image/gif`, `application/pdf`, `text/markdown`, `text/csv`, `text/html`, `application/json`, and any other `text/*` (saved as `.txt`). The attachment's `Kind` is not used. Another type, an attachment larger than `MaxAttachmentBytes` (20 MiB by default, computed from the base64 length) or an attachment on an assistant or tool message fails with `NotSupported` before anything starts. The attachments of a `system` message are dropped: only its text joins the system prompt. Invalid base64, and a configuration that denies `Read` entirely in `DisallowedTools`, fail with `InvalidSettings`.

**Files and prompt.** The folder is `<TempDirectory>/attachments/<guid>/` and each file is `att-<n>.<ext>`; the attachment's `Name` is never used as a path. After the message text, one line per attachment is added:

```text
[Attached file: <TempDirectory>/attachments/3f2a.../att-1.png (image/png, original name "chart.png"). Read it with the Read tool before answering.]
```

The original name appears only as sanitized text (last segment; letters, digits, space and `. - _ ( )`; everything else becomes `_`; at most 80 characters), so it cannot forge another `[Attached file: ...]` line.

**Permissions.** The folder goes in `--add-dir`. If the profile has no `Read`, only `Read` is added to `--tools` and `--allowedTools` (with an Information line); this also applies in `Tags` and `InProcess`. `DenyReadPaths` and `DisallowedTools` are not relaxed. A call with attachments counts as a call with file tools, so `Isolation: Auto` picks `--restricted`. When `Read` was added only for the attachments, the provider also denies `Read` on the working directory and on every `AddDirs` folder that does not contain the attachment folder, so that `Read` opens the attachments and nothing else.

**Session and clean-up.** With `SessionMode: Conversation` only the attachments of the part of the history that is sent are written; if the resume falls back to a new session, all are written. The folder is deleted when the call ends, also on failure; in `InProcess` it lives as long as the live turn.

## 6. Tool modes: Native, Tags and InProcess

The `ToolMode` option decides who runs tools and who drives the loop, and therefore which framework controls still apply.

| | `Native` (default) | `Tags` | `InProcess` |
|---|---|---|---|
| Who runs the tools | Claude Code (built-in tools, external MCP servers, allowed commands) | the framework loop | framework tools: the framework loop; built-in and external MCP tools you configure: Claude Code |
| How the model calls | native tools | `<tool name="...">` tags in the text | native tools `mcp__<server>__<tool>` |
| What the provider returns | final text | `ToolCalls` or final text | `ToolCalls` or final text |
| `claude` processes per step turn | one | one per tool round | one, kept alive across the turn's invocations |
| What is re-sent per round | nothing | the whole transcript, or only the new part with `SessionMode: Conversation` | only the results, to the same process |
| Framework controls | none over what Claude Code runs (observable, section 9; limited by hooks, section 8) | all: `MaxToolIterations`, repetition detector, stop, suspension, events | all for its own tools; for Claude Code's, the same as `Native` |
| Default built-in tools | `Read,Grep,Glob` | none | none |
| Default `MaxTurns` | 10 | 10 (no effect: each round is one round trip) | no cap |

None of the three wins everywhere. `Native` is cheapest when Claude Code's own tools are enough, but its tool calls bypass every framework control. `Tags` keeps all controls at the price of one process per round. `InProcess` keeps the framework controls with one process per turn, at the price of a process that stays alive between invocations and must be retired if the step does not come back (section 7.2).

### 6.1 Native

Claude Code runs its own loop inside one call, with its tools (`Tools`, default `Read,Grep,Glob`), the configured MCP servers and the allowed commands. That loop is **observable but not controllable from the framework loop**: the activity observer sees every call and result live (section 9), but the framework's tool-call limit, repetition detector and tool events do not see those calls and cannot stop them. Only hooks can intervene call by call (section 8). The provider never returns `ToolCalls` in this mode.

Framework tools in the request cannot be called. `FrameworkTools` decides what happens: `Warn` (default) ignores them with one warning per distinct set, `Ignore` ignores them silently, `Reject` fails the call with `NotSupported` (not retriable) so the step moves to its fallback. To offer framework tools as native tools use `InProcess` (section 7); to publish them from another process, an MCP stdio server (section 19).

Tags in the final text (for example a tag handled by a framework tag handler) are processed as with any other provider; see [docs/guides/tag-handlers.md](../docs/guides/tag-handlers.md).

### 6.2 Tags

The loop is the framework's, with all its controls. `ClaudeCodeSettings.From` empties `Tools`, `AllowedTools`, `McpServers`, `McpConfig`, `AddDirs`, `AllowedCommands` and `WritableDirs`, and warns once about those that were set. Claude Code then starts with `--tools ""` and, with `Isolation: Auto`, `--safe-mode`. The only exception is attachments, which turn `Read` on and with it `--restricted` (section 5.1).

The catalog of `LlmRequest.Tools` (name, description and compact JSON Schema) and the format rules go at the end of the system prompt. The model calls a tool by writing one tag per call:

```text
<tool name="TOOL_NAME">{"argument": "value"}</tool>
```

The provider turns each tag into a `ToolCall` with id `cc_<16 hex>`, returns the text outside the tags as `Content` and sets `FinishReason.ToolCalls`. The framework runs the tools and calls again with the extended conversation. Without tools in the request, the mode only takes away what Claude Code could run itself (the options emptied above).

The reader is strict about what it accepts and tolerant about the rest. A name outside the catalog, a body that is not a JSON object, or a tag without `name` or without closing are **problems**, not exceptions: the provider logs a warning and makes **one** more call with the rejected answer as an assistant turn and a `[system note]` saying what was wrong. It keeps the second reading unless it has problems and fewer calls than the first; if the second call fails, it uses what could be read from the first. With no readable call, the text is the answer. Usage of both calls is added together. In streaming, once the text before the first tag has reached the caller there is no second call (it would repeat that text): the provider warns and uses what could be read.

With `SessionMode: Conversation`, each round resumes the same Claude Code session and sends only the tool results instead of the whole transcript. If the first answer of a round with a session could not be read, the session state is dropped and the correction call goes without a session.

## 7. In-process mode (InProcess)

The framework tools of the request are offered to Claude Code as **native** tools, served by an MCP server of type `sdk` that lives in the host process and speaks the Agent SDK control protocol over the process's stdin and stdout (`ClaudeCodeInProcessServer`). The provider runs none of them: when the model calls one, the call goes back to the framework as an `LlmResponse` with `ToolCalls`, the `BaseLlmStep` loop runs it with all its controls and invokes the provider again with the result, which is delivered to the **same** `claude` process, still alive and waiting.

Towards the framework this is the `Tags` contract (the provider returns calls and the framework calls back with results), with native calls and one process per turn instead of one per round. No new framework contract is involved: the provider works with `Tools`, the conversation with its metadata, and `Options`.

<!-- snippet: skip fragment of appsettings.json -->
```json
"Options": { "ToolMode": "InProcess", "InProcessIdleTimeoutSeconds": 900 }
```

### 7.1 When it applies and how a turn flows

`ClaudeCodeSettings.From` downgrades `InProcess` to `Native` when the request has no tools, before applying defaults, so such a call gets the `Native` defaults (`Read,Grep,Glob`, `MaxTurns` 10). The key of a live turn is checked before the mode and on any request, because the invocation that asks for the final answer after the framework stops the loop can arrive with `tool_choice: none` or without tools.

```mermaid
sequenceDiagram
  participant F as BaseLlmStep loop
  participant S as ClaudeCodeLlmService
  participant K as claude process
  F->>S: invocation 1 with Tools
  S->>K: start with the in-process sdk server, write the user message
  K->>S: tools/call of mcp__aitask__lookup, left unanswered
  S-->>F: ToolCalls with the unprefixed name, cost 0
  Note over K: parked and alive
  F->>F: runs the tool with its controls and events
  F->>S: invocation 2 with the tool result
  S->>K: answers the pending tools/call with the result
  alt another framework call
    S-->>F: ToolCalls, the cycle repeats on the same process
  else result
    S->>K: closes stdin, process exits
    S-->>F: final text with the remaining usage and the turn cost
  end
```

1. **First invocation.** Decides the session as in `Native`, goes through `RetryMaxAttempts`, builds the command and starts the interactive process; with hooks, their `initialize` goes first (section 8).
2. **Pause.** When Claude Code sends a `tools/call`, the control request is left open and the invocation returns `ToolCalls`: the name without the `mcp__<server>__` prefix, the `tool_use` id from Claude Code as `Id` (or `cc_inproc_<n>` if missing), `FinishReason.ToolCalls`, and as `Content` the main-loop assistant text since the previous pause. The turn is parked and its key, a GUID string, is stored in `Conversation.Metadata["claude-code.live-turn"]` (`ClaudeCodeLlmService.LiveTurnMetadataKey`). The key is **new at every pause**, so a stale copy of the conversation (for example a branch cloned before an earlier pause) cannot reach the turn and falls back to a new call.
3. **Continuation.** The framework runs the tool, adds the result as a `tool` message with its `ToolCallId` and calls again. The provider takes the turn, checks that the conversation continues it (section 7.3), takes a concurrency slot, answers the pending `tools/call` and reads on until the next pause or the `result`.
4. **End.** On `result` the answer is interpreted as in `Native`, stdin is closed, the process exits, the turn is removed and, with a session per conversation, its state is written.

### 7.2 The live turn and how to retire it

`ClaudeCodeLiveTurns` is a static registry shared by all service instances: the framework serves every profile with the one registered instance, but a host can build others, and a conversation can go through any of them. A turn keeps everything from its **first invocation**: the hooks and the activity observer are installed when the process starts, so changing them in the metadata between invocations has no effect on that turn. From later invocations only `RequestTimeoutSeconds` and `InProcessIdleTimeoutSeconds` are honoured.

A turn ends through one of these paths:

- **`result`**: normal end.
- **Idle timeout**: `InProcessIdleTimeoutSeconds` (600 s by default, decimals allowed) with no invocation coming back; the process tree is killed, the turn removed and a warning logged. It must be longer than the slowest framework tool, because the turn is parked while the framework runs it.
- **`ClaudeCodeLiveTurns.Abandon(conversation)`**: kills the conversation's turn now and removes the key; returns `false` if there was none. Call it from the host when a step ends without going back to the provider (a tool stopped the loop, a suspension that will not resume, cancellation). `AbandonAll()` kills every parked turn and returns how many; `IsParked(conversation)` and `Count` let you query them.
- **Replacement**: an invocation of the same conversation that does not continue the turn (section 7.3).
- **Cancellation, timeout or monitor stop** of the invocation reading it, and any exception in it.
- **Host exit**: an `AppDomain.ProcessExit` handler kills every live process tree.

<!-- snippet: context
LlmPipelineContext context = null!;
-->
```csharp
using AITaskAgent.ClaudeCode;

// When an InProcess step finishes without suspending, do not leave its process waiting for the idle timeout.
ClaudeCodeLiveTurns.Abandon(context.Conversation);
```

A turn that does not end with its `result` counts in the meter as a failed call with the usage seen in the stream. The framework keeps the tokens of the pauses already returned, with no cost.

### 7.3 Continuation and fallback to a new call

An invocation continues the turn when the conversation carries the key of a turn still parked, its process is running, and one of these holds:

- **Complete results:** every returned call has its `tool` message with that `ToolCallId` and after the last one there are only user messages. Those user messages travel with the last result after a `[Message from the user]` marker.
- **Loop stopped before running:** the framework allows no more tools (`tool_choice: none` or no tools in the request), no returned call has a result, and only user messages were added since the pause. Each call receives the error `Not executed: the host ended the tool loop before running this call.` and the last one carries the user messages as instruction.

Otherwise (process dead, turn abandoned or expired, host restarted, missing results, non-user messages after them) the invocation **does not fail**: the process is killed if still alive, a warning gives the reason and a new call starts with the conversation as it is.

Once the framework allows no more tools, the in-process server answers any new framework tool call immediately with `Not executed: no more tool calls are allowed in this turn. Write your final answer now with the information you already have.` If the model keeps calling after 10 refusals (an internal limit), the process is killed and the call fails with `MaxTurns`, not retriable.

How each exit of the framework loop affects the live turn:

| What the framework does | What happens to the live turn |
|---|---|
| Iteration limit without `onToolLimit`: returns `ToolIterationLimitExceededException` without calling the provider | Stays parked until the idle timeout, `Abandon` or the next call of the conversation. |
| Iteration limit with `onToolLimit`: adds the final-answer prompt as a user message, sets `tool_choice: none` and calls again | Continuation with complete results; from then on every framework tool call is refused until `result`. |
| Repetition detector stop: the calls are not added to the conversation; with `onToolLimit` it calls again | Without the hook it stays parked; with the hook, "loop stopped before running". |
| A tool throws `ToolLoopStopRequestedException`: the result is added; without `onToolLimit` the provider is not called again, with it the final-answer prompt is added as a user message and the provider is called with `tool_choice: none` | Without the hook it stays parked (idle timeout or `Abandon`); with the hook, continuation with complete results. |
| Suspension after tools (`request_user_input`) | Stays parked. If the run resumes in the same host process before the idle timeout, the user's answer arrives after the results and the turn continues; otherwise, a new call. |
| Suspension from a tag in the response, before running the calls | On resume the calls are not in the conversation: new call. |

See [docs/guides/llm-steps.md](../docs/guides/llm-steps.md) for `onToolLimit` and the tool loop.

### 7.4 Prefixed names

The model sees the tools as `mcp__<server>__<tool>` (server name `aitask` by default, `InProcessServerName`), while step templates name them without prefix. A call by the bare name is a call to a tool that does not exist in Claude Code: Claude Code answers with its unknown-tool error and the model retries with the prefix, wasting a round trip.

To avoid this, `InProcessQualifyToolNames` (default `true`) rewrites the **step's system prompt** with the prefix before Claude Code receives it (`read_source` → `mcp__aitask__read_source`). The prompt itself is not touched, because it carries data. The rewrite is case-sensitive and by whole identifier: it does not touch a name inside another identifier, an already prefixed name, or a name inside a path or file name. A name with `_`, `-` or digits is rewritten wherever it appears; a plain word (`include`, `search`) only inside backticks. Names that are keys of `ToolNameHints` are not touched. Known limit: a parameter written in backticks with the same name as a tool is rewritten too.

Calls by the bare name are counted as `MisnamedFramework` (section 9) and appear in the log summary; nothing runs for them.

### 7.5 Concurrency, retries, session and cost

- The `MaxConcurrentRequests` slot is held only while an invocation reads the process. A parked process holds none, so more `claude` processes than the limit can be alive, but never more being read at once.
- `RequestTimeoutSeconds` applies to each invocation separately; a timeout kills the turn and fails as `Timeout`. The quota guard is checked at the start of every invocation, and a quota block during a continuation kills the turn.
- `RetryMaxAttempts` only covers the first invocation, when nothing has been returned to the framework yet; a failure in a continuation is returned as it is.
- With `SessionMode: Conversation`, the session is decided by the first invocation; its state is removed from the metadata while the turn lives and written at the end. If the turn dies parked, the next call opens a new session with the full history.
- Intermediate invocations report the tokens of the assistant messages read in their segment, with cost `0` (not `null`, so the framework does not price them again). The final invocation reports the remaining tokens and the cost of the whole turn. In streaming, the step prices each invocation from its catalog instead (section 18).

### 7.6 Options in InProcess and limits

| Option | In `InProcess` |
|---|---|
| `Tools` | No built-in tools (`--tools ""`) unless the configuration names them explicitly (mixed use). |
| `MaxTurns` | No cap: neither `--max-turns` nor monitor stop. An explicit value greater than 0 applies to the whole process. |
| `OutputMode` | Always `Stream`; `Json` is ignored with a warning. |
| `OnMaxTurns: ResumeForAnswer` | Does not apply; ignored with a warning. |
| `Isolation: Auto` | `Safe` without built-in file tools, attachments, external servers, commands or writable folders; otherwise `Restricted`. The in-process server does not count. |
| `PromptCache: Auto` | `FiveMinutes`. |
| `FrameworkTools` | Does not apply. |
| `InProcessMaxResultSizeChars` | Characters of a framework tool's result that reach the model. 0 (default): Claude Code's own limit. |

**Large tool results.** Claude Code does not show the model a tool result over about 50,000 characters: it saves it to a file and gives the model the first 2 KB and the path, which the model cannot open without a file tool that reaches it. `MAX_MCP_OUTPUT_TOKENS` does not change that. With `InProcessMaxResultSizeChars` over 0, every tool of the in-process server declares `_meta["anthropic/maxResultSizeChars"]` in `tools/list` with that value, and results up to it arrive whole. Claude Code caps the declaration at **500,000** characters (`ClaudeCodeSettings.MaxResultSizeCharsCeiling`): measured with 2.1.355 against a local fake API, 500,000 characters arrived whole and 500,001 were saved to a file, whatever larger value was declared. The count is of characters, not bytes, and each result is measured on its own (three of 450,000 characters in one reply all arrived). A large result also has to fit the model's context window.

<!-- snippet: skip fragment of appsettings.json -->
```json
"Options": { "ToolMode": "InProcess", "InProcessMaxResultSizeChars": 500000 }
```

`AllowedCommands`, `AddDirs`, `WritableDirs`, external `McpServers` and `DenyReadPaths` still apply to Claude Code's own tools. `DenyReadPaths` does not affect framework tools, which apply their own exclusions.

Limits of the mode:

- Framework tool calls arrive **one at a time**: `ToolDefinition` does not say which tools are read-only, so the server does not mark them `readOnlyHint`, and Claude Code only runs calls in parallel for read-only tools.
- The tool list is the one of the first invocation; there is no `notifications/tools/list_changed`.
- Only text content in results; no images or resources.
- `can_use_tool` control requests are answered with an error. The default permission mode does not produce them.
- A user message with attachments that arrives in the middle of a live turn travels as text only; its attachments are not announced.
- If an external `McpConfig` declares a server with the same name as the in-process server, which one wins is undefined.
- An abrupt death of the .NET host (one that does not raise `ProcessExit`) leaves parked processes behind; there is no Windows Job Object protecting them.

## 8. Claude Code hooks as C# callbacks

The provider can register Claude Code **hooks** whose code is a callback in the host process, with no script and no settings file (`ClaudeCodeHooks.cs`). They travel over the same Agent SDK control protocol as in-process mode: the provider declares them in an `initialize` request with one id per callback, and every time one fires the CLI sends a `hook_callback` control request that the provider dispatches to the callback and answers with its output. Hooks do what the activity observer cannot: intervene in the tools Claude Code runs, by denying a call, changing its input or replacing what the model sees.

**Registration.** Put a `ClaudeCodeHooks` instance in `Conversation.Metadata["claude-code.hooks"]` (`ClaudeCodeHooks.Key`) before the call and remove it when the step ends. It is a live, non-serializable object: if the conversation is saved or cloned with the key set, a reference travels, not the hooks. An empty instance means no hooks.

<!-- snippet: context
ConversationContext conversation = null!;
ILogger logger = null!;
-->
```csharp
using System.Text.RegularExpressions;
using AITaskAgent.ClaudeCode;

var hooks = new ClaudeCodeHooks { CallbackTimeout = TimeSpan.FromSeconds(30) }
    .BeforeTool("Read", (call, ct) => Task.FromResult<ClaudeCodeBeforeTool?>(
        call.Input["file_path"]?.ToString().EndsWith(".env") == true
            ? ClaudeCodeBeforeTool.Deny(".env files are not read.")
            : null))                                                   // null = no opinion
    .AfterTool("Read|mcp__aitask__.*", (output, ct) => Task.FromResult<ClaudeCodeAfterTool?>(
        output.MapStrings(s => Regex.Replace(s, @"SECRET=\S+", "SECRET=***")) is { } masked
            ? ClaudeCodeAfterTool.ReplaceOutput(masked)
            : null));

conversation.Metadata[ClaudeCodeHooks.Key] = hooks;
```

The API has two levels. The generic one is `new ClaudeCodeHook(event, callback, matcher)` or `Add(event, matcher, callback)`: the callback (`ClaudeCodeHookCallback`) receives the `input` object of the `hook_callback` as a `JObject` and returns the hook output as Claude Code reads it (`hookSpecificOutput`, `decision`, `reason`, `continue`, ...) or `null` for "no opinion". The provider does not interpret events and registers unknown event names too; the known ones are constants in `ClaudeCodeHookEvent`. On top there are two typed helpers for tools:

| Helper | Receives | Can return |
|---|---|---|
| `BeforeTool(matcher, ...)` (`PreToolUse`) | `ClaudeCodeToolCall`: `ToolName`, `Input` (a copy), `ToolUseId`, `Raw` | `null` (normal permissions apply), `ClaudeCodeBeforeTool.Deny(reason)`, `ClaudeCodeBeforeTool.ChangeInput(input)` |
| `AfterTool(matcher, ...)` (`PostToolUse`) | `ClaudeCodeToolOutput`: `ToolName`, `Input`, `Output` (`tool_response`), `ToolUseId`, `Raw`; `MapStrings(f)` copies the output applying `f` to every string | `null`, `ClaudeCodeAfterTool.ReplaceOutput(output, context?)`, `ClaudeCodeAfterTool.AddContext(text)` |

`BeforeTool` offers no "approve". A generic `ClaudeCodeHook` can return `permissionDecision: "allow"`; according to Claude Code's permission documentation, deny rules are still evaluated regardless of the hook, so `DenyReadPaths` and `DisallowedTools` keep winning, but an `allow` does skip the default denial of `dontAsk` (for example a shell command outside `AllowedCommands`), as long as the tool is loaded. It cannot load a tool that `--tools` does not load or change the isolation.

**Matcher.** Claude Code's rule: `null`, `""` or `"*"` match everything; a text made only of letters, digits, `_`, `-`, spaces, `,` and `|` is a list of exact names (`Read|Grep`); any other character makes it an unanchored JavaScript regular expression (`mcp__aitask__.*`). So `mcp__aitask` is an exact name, not a prefix, and matches no tool. In-process tools are named `mcp__<server>__<tool>` in hooks.

**Transport.** With hooks, the call uses the interactive transport in **any** `ToolMode` (`--input-format stream-json`, stdin kept open) and `OutputMode: Stream` is forced, with a warning if `Json` was asked. The order is `initialize` with the hooks, wait for its answer (60 s at most), user message, and stdin closed after `result`. The `initialize` is sent **only when there are hooks**. In `Tags` Claude Code has no tools, so tool hooks never fire (the provider warns once), while `UserPromptSubmit` and `Stop` do. Every process registers the hooks again, including the `ResumeForAnswer` resume and the `--resume` calls of a session per conversation. In `InProcess`, the hooks of the first invocation stay active for the whole turn.

**The `initialize` answer is never logged.** It contains the subscription's account e-mail and organization. The provider reads only `subtype` and `hooks_applied` and discards it: it reaches no monitor, no `NativeResponse`, no log and no `TracePrompt` trace.

**Timeouts and failures.** A callback that throws, or does not answer within `CallbackTimeout` (60 s by default), is answered with `{}` ("no opinion") and a warning with the event and id, never with the input; the call goes on. Each matcher is declared to the CLI with a `timeout` of `CallbackTimeout` plus 10 s, so the answer arrives before the CLI's own limit. If the CLI cancels anyway (`control_cancel_request`), the callback's token is cancelled. Callbacks can run concurrently and must not block.

**Hooks not applied.** If the CLI rejects the `initialize`, answers `hooks_applied: false` or does not answer in time, the process is killed before the prompt is sent and the call fails with `HooksNotApplied`, not retriable: running without the hooks the host set (for example one that denies a path) would be worse than failing.

**Isolation.** Callback hooks work with both `--restricted` and `--safe-mode` (which disables settings-file hooks but not these), so their presence does not affect `Isolation: Auto`. A hook does not replace isolation: a `BeforeTool` that denies paths only stops those its callback recognizes.

## 9. Live activity

A caller can see, while the call runs, every tool Claude Code executes. Implement `IClaudeCodeActivityObserver` (`OnToolUse`, `OnToolResult` and, optionally, `OnAssistantText` for every non-empty `text` or `thinking` block) and put it in `Conversation.Metadata["claude-code.activity-observer"]` (`ClaudeCodeActivity.ObserverKey`):

<!-- snippet: name logging-observer -->
<!-- snippet: context
ConversationContext conversation = null!;
ILogger logger = null!;
-->
```csharp
using AITaskAgent.ClaudeCode;
using Microsoft.Extensions.Logging;

conversation.Metadata[ClaudeCodeActivity.ObserverKey] = new LoggingObserver(logger);

sealed class LoggingObserver(ILogger logger) : IClaudeCodeActivityObserver
{
    public void OnToolUse(ClaudeCodeToolUse use) =>
        logger.LogInformation("{Origin} tool {Tool} {Input}", use.Origin, use.Name, use.InputJson);

    public void OnToolResult(ClaudeCodeToolResult result) =>
        logger.LogInformation("{Tool} done in {Elapsed} (error: {IsError})", result.Name, result.Elapsed, result.IsError);
}
```

The observer is called **synchronously on the thread that reads stdout**, so it must be fast and must not block. Each `tool_use` is notified once even if the stream repeats the block. `ClaudeCodeToolResult` carries the **full** content (non-text blocks appear as `[type]`), the name and arguments of the matching call, `IsError`, the time between call and result and `ParentToolUseId` when the call comes from a sub-agent. An observer that throws is dropped for the rest of that call with one warning; the call itself is not affected.

**Origin of each tool.** `ClaudeCodeToolUse` and `ClaudeCodeToolResult` carry `Origin` (`ClaudeCodeToolOrigin`), derived from the name:

| Origin | Name in the stream | Who runs it |
|---|---|---|
| `ClaudeCode` | `Read`, `Grep`, `PowerShell`, ... | Claude Code |
| `ExternalMcp` (with `McpServer`) | `mcp__<server>__<tool>` | Claude Code, through that server |
| `Framework` | `mcp__<in-process server>__<tool>` | the framework loop, which publishes its own events |
| `MisnamedFramework` | the bare name of a framework tool | nobody: Claude Code answers "no such tool" |

The `InProcess` and `Misnamed` properties are kept, derived from the origin.

**Framework events.** The provider publishes no framework events. To surface Claude Code's tool calls as `ToolStartedEvent`/`ToolCompletedEvent`, write a small observer adapter in the host. Publish only `ClaudeCode` and `ExternalMcp` calls: `Framework` calls are already published by the step's loop when it runs them, and `MisnamedFramework` calls ran nothing.

The monitor exists only with `OutputMode: Stream`. In `Native` and `InProcess` all three notifications arrive; in `Tags` Claude Code has no tools (except the `Read` of attachments), so in general there is no `OnToolUse`/`OnToolResult`, but `OnAssistantText` is still called. In `InProcess` the observer of the request that starts the turn sees the whole turn.

**Files Claude Code wrote.** `ClaudeCodeWriteRecorder` (`ClaudeCodeWrites.cs`) is an observer that optionally forwards everything to an inner observer and, after the call, lists in `Files` the files written successfully with `Write` or `Edit`, once each and with the path resolved. A denied or failed attempt does not appear. `ClaudeCodeWrites.From(results)` does the same over results already collected.

<!-- snippet: with logging-observer -->
```csharp
var recorder = new ClaudeCodeWriteRecorder(inner: new LoggingObserver(logger));
conversation.Metadata[ClaudeCodeActivity.ObserverKey] = recorder;
// ... run the step ...
foreach (var written in recorder.Files)
    logger.LogInformation("Claude Code wrote {Path} with {Tool}", written.Path, written.Tool);
```

## 10. Session per conversation

With `SessionMode: Conversation` each AITaskAgent conversation gets a Claude Code session, and a call that extends what the session has already seen runs with `--resume <id>` sending only the new part. AITaskAgent still owns the history; the session is a cache and token optimization, compatible with any `ToolMode` and `OutputMode`. By default (`None`) each call runs with `--no-session-persistence` and the full history.

**State.** Stored in `Conversation.Metadata["claude-code.session"]` (`ClaudeCodeLlmService.SessionMetadataKey`) as a string, because metadata is persisted as JSON and cloned shallowly:

```text
v2|<session id GUID>|<hash of last message sent>|<hash of last user message sent>|<hash of system prompt>|<accumulated cost>
```

A message hash is SHA-256 over role, content, name, tool-call id and tool calls (and the attachments, when the message has them). The system prompt hash is taken before the hints paragraph and the name rewrite. A `v1`, unreadable or incomplete state counts as "no state".

**Anchor rule.** The provider searches the history, from the end, for an **anchor**: a message the session already received that is followed by an assistant message. First the last message sent (rounds within a turn, as in `Tags`); if not found, the last user message sent (between turns, when the framework already compacted the previous turn to [user, final answer]). Only what comes **after the assistant message following the anchor** is sent. If no anchor is found, the system prompt changed, or nothing follows, a new session starts with the full prompt.

Details:

- **Missing session.** If a resume exits with a non-zero code and its output contains `No conversation found` or `Failed to resume session`, the provider warns and repeats the call as a new session with the full prompt, in the same concurrency slot and **without counting as a retry**.
- **State is written only after a successful call.** A failed turn, or one answered by a fallback provider, is sent as part of the new part next time.
- **Concurrency.** Two calls on the same session are serialized with an in-process lock per session id. The lock does not cover several host processes, nor the first call of a conversation (which has no id yet).
- **Branches.** A conversation cloned into parallel branches shares the id (`Clone()` copies `Metadata` shallowly), and the branches diverge inside the same Claude Code session. Do not use `Conversation` there.
- **Stable system prompt.** A system prompt that changes between turns (dates, counters, variable catalogs) opens a new session every call; the Information line `the system prompt changed` reveals it.
- **The session grows**: it keeps every tool exchange of every turn; Claude Code compacts it if needed.
- **Suspension.** When a suspended step resumes, only what follows the last message the session saw is sent: the user's answer and, when the step suspended after running tools, their results.

**Lifecycle on disk.** Claude Code stores the session in `<CLAUDE_CONFIG_DIR or ~/.claude>/projects/<cwd folder>/<id>.jsonl`, with the prompts and the full content of tool reads. After each call that returns, also a failed one (a cancelled call propagates before this step), the provider records the session in `<TempDirectory>/sessions.json`, unless `SessionRetentionHours` is `0`. The index is written atomically under a cross-process lock file; if the lock is not obtained in 5 s the operation is skipped.

The sweep runs at the start of a call with a session, at most once per hour per folder and process; it deletes sessions **in the index** unused for `SessionRetentionHours` (168 by default). Other sessions of the user are never touched. To delete the session of a finished conversation now:

<!-- snippet: context
ConversationContext conversation = null!;
ILogger logger = null!;
-->
```csharp
using AITaskAgent.ClaudeCode;

ClaudeCodeSessions.Forget(conversation);            // optional: tempDirectory, logger
```

`Forget` deletes the file (even if not indexed), removes it from the index and removes the metadata key; if the file cannot be deleted the key is removed anyway and the sweep will collect it. An overload takes the state string for hosts that store it elsewhere. Only GUID-shaped ids are deleted, so nothing outside `projects/*/` can be named.

**Cost.** In a resumed run `total_cost_usd` accumulates the earlier runs of the session; the call cost is the difference with the accumulated cost stored in the state (never negative). Tokens come from `result.usage`, which covers only this run.

## 11. Resuming at the turn cap

With `OnMaxTurns: Fail` (default), a call that exceeds `MaxTurns` fails with `MaxTurns` and what was spent is lost. With `ResumeForAnswer`, the call runs with a new `--session-id` instead of `--no-session-persistence` and, if it is stopped for `MaxTurns`, makes **one** resume that asks for the answer using what was already gathered. It only applies with `OutputMode: Stream` and `ToolMode: Native`; with `Tags`, `InProcess` or `Json` the option is ignored with a warning and `Fail` applies.

- **Detecting the stop:** either the monitor stops the process (more round trips than `MaxTurns`) or the CLI emits a `result` with `subtype: error_max_turns`.
- **Resume:** same arguments and environment as the first run (the same `--tools` matter, otherwise the cache is not reused), `--resume <id>`, and `MaxTurnsAnswerPrompt` as the prompt (default: "Stop investigating now. Do not call any tool. Using only what you have already gathered, write the complete final answer now, in the format the instructions ask for."). The resume has its own cap of 3 round trips (`ClaudeCodeSettings.ResumeMaxTurns`); beyond it, the call fails with `MaxTurns`. It runs in the same concurrency slot and checks the quota cool-down first. Hooks are registered again; the observer keeps receiving events unless it threw before.
- **Usage:** the stopped run's tokens are summed from the stream (a run the monitor killed emits no `result`; the CLI's `error_max_turns` result is not read for usage) and added to those of the resume.
- **Cost is under-reported:** `CostUsd` is only the resume's cost; the killed run reports none.
- **Files:** without a session per conversation, the session file is deleted when the call ends (success or failure) unless `KeepSessions: true`. With `SessionMode: Conversation` the resume uses the conversation's session and does not delete it.
- Not applied once streamed content was emitted (in practice it never is, because with Claude Code tools the text is not streamed live).

## 12. Isolation, permissions, writing and allowed commands

Each call combines two independent barriers: the **isolation mode**, which decides how much of the user's Claude Code configuration enters the session and how far file tools reach, and the **permission rules**, which say which tool may act on what. In addition the provider always passes `--strict-mcp-config` (only the MCP servers of the profile's configuration load, plus the in-process server), `--permission-mode` (`dontAsk` by default: whatever no rule allows is denied; `bypassPermissions` is rejected) and `--permission-prompts none` (option `PermissionPrompts`; an empty value omits the flag).

### 12.1 What each mode isolates

Observed with Claude Code 2.1.325 on Windows:

| | `--safe-mode` (`Safe`) | `--restricted` (`Restricted`) |
|---|---|---|
| User's permanent permission rules | **still apply** | ignored: decisions come from the call's rules |
| `Read`, `Grep`, `Glob` outside the working directory and `--add-dir` | **allowed** | denied ("--restricted confines the file tools") |
| `Write`/`Edit` outside the allowed folder | **wrote** outside (via user rules) | denied |
| MCP stdio servers from `--mcp-config` | do not load | load |
| In-process `sdk` server and callback hooks | load | load |
| User's settings hooks | disabled | settings files ignored |
| User's global `CLAUDE.md` | not loaded | not loaded |

`Isolation: None` adds no flag: the user's whole configuration applies. It is not recommended.

The practical consequence: **"Claude Code only reads its working directory and `AddDirs`" is false under `--safe-mode`** on a machine whose user has permanent read or write rules, and true under `--restricted`. That is why `Auto` picks `--restricted` as soon as the call has a file tool, and `Safe` is left for calls that cannot touch files.

### 12.2 How `Isolation: Auto` decides

`ClaudeCodeSettings.EffectiveIsolationFor(hasAttachments)`: `Restricted` if there are external MCP servers (`McpServers` or `McpConfig`), `AllowedCommands`, `WritableDirs`, attachments, or any file tool in `Tools` (`Read`, `Grep`, `Glob`, `Write`, `Edit`, `MultiEdit`, `NotebookEdit`, `NotebookRead`, compared by rule name without arguments, case ignored, so `Read(...)` counts); `Safe` otherwise. With the default tools every `Native` call runs with `--restricted`. Text-only calls (`Tools: ""`), `Tags` without attachments and `InProcess` without built-in tools run with `--safe-mode`.

`Isolation: Safe` or `None` set by hand on a call with file tools is respected, with one warning per service and value; together with `WritableDirs` it is a configuration error.

### 12.3 Permission rules

- `--tools`: `Tools`, plus the shell with `AllowedCommands`, plus `Read`, `Write`, `Edit` with `WritableDirs`, plus `Read` with attachments.
- `--allowedTools` (`ClaudeCodeCommand.AllowedRules`): the call's tools except `Bash` and `PowerShell` (never allowed whole), entries with parentheses and, with `WritableDirs`, `Write` and `Edit`; every `McpServers` server whole (`mcp__<name>`; the servers of an `McpConfig` file get no rule, so allow them in `AllowedTools`); the in-process server in `InProcess`; one `<Shell>(<path> *)` rule per allowed command; one `Edit(//<path>/**)` rule per writable folder; and the rules of `AllowedTools`.
- `--disallowedTools`: `DisallowedTools` (default `Bash,PowerShell,Edit,Write,NotebookEdit,WebFetch,WebSearch`) and, for each `DenyReadPaths` pattern, `Read(p)`, `Grep(p)` and `Glob(p)`. Deny rules win over allow rules.
- `--add-dir`: `AddDirs`, `WritableDirs` and the attachment folder.

MCP server names accept only letters, digits, `-` and `_`. In `AllowedTools`, a shell allowed whole or with a catch-all pattern is a configuration error, and so is, with `WritableDirs`, any rule for `Write`, `Edit`, `NotebookEdit` or `MultiEdit`.

### 12.4 DenyReadPaths

Uses Claude Code's permission-rule syntax: an absolute path with `//` (`//c/repo/**/secrets/**`); a relative `**/x/**` pattern does **not** match folders of `AddDirs`. `Read` is denied and `Grep`/`Glob` leave those paths out of their results (observed with 2.1.319). The host's own exclusions do not apply to Claude Code's tools automatically: copy them into this option. A `PreToolUse` hook (section 8) can deny with criteria that permission rules cannot express. Not checked against PowerShell's `Get-Content`.

### 12.5 AllowedCommands

Gives Claude Code specific executables and nothing else, typically a read-only query tool:

<!-- snippet: skip fragment of appsettings.json -->
```json
"Options": { "AllowedCommands": [ "C:/tools/query-tool.exe" ] }
```

Each entry must be an existing absolute path, not a script, without `,`, `(`, `)`, `*` and **without spaces**; it is normalized to forward slashes, and all failures are reported together as `InvalidSettings`. The provider adds the shell tool (`CommandShell`: `PowerShell` on Windows, `Bash` elsewhere, or forced) to `--tools`, generates the narrow rule in `--allowedTools` and removes the shell from the **default** `DisallowedTools`; if `DisallowedTools` was set by hand and contains it, that is a configuration error. Applies in `Native` and `InProcess`; ignored in `Tags`.

Observed with 2.1.325 on Windows: there is no `Bash` tool, there is `PowerShell`. The rule matches the literal command text, so only the absolute path with forward slashes runs. In `dontAsk`, `&&`, redirections, `| Out-File`, `$(...)` and other executables are denied. **Known, non-configurable gap:** Claude Code's built-in read-only commands (`echo`, `whoami`, `Get-Content` inside the working directories) run without a rule, alone or chained with `;`. If that gap is not acceptable, publish the executable as a framework tool (`InProcess`) or as an MCP server instead.

### 12.6 Bounded writing (WritableDirs)

By default Claude Code writes nothing: no shell, `Write`/`Edit`/`NotebookEdit` denied and `dontAsk`. The output is the text it returns, and the host persists it. `WritableDirs` is a list of absolute folders where Claude Code may create and edit text files with its own `Write` and `Edit` tools, and nowhere else:

<!-- snippet: skip fragment of appsettings.json -->
```json
"Options": { "WritableDirs": [ "C:/output/reports" ] }
```

For each folder the provider generates the rule `Edit(//c/output/reports/**)` in `--allowedTools` and adds the folder to `--add-dir`; the call runs with `--restricted` (which `Auto` picks) and `dontAsk`. `Write` and `Edit` enter `--tools` (and `Read`, because `Edit` requires a prior read), leave the default `DisallowedTools`, and are **not** allowed whole: the only thing that authorizes writing is the per-folder rule. `NotebookEdit` stays denied. The rule is `Edit` and not `Write` because Claude Code evaluates path rules only for `Edit(path)` and `Read(path)`, and the `Edit` rule governs `Write`, `Edit`, `NotebookEdit` and `MultiEdit`.

**Validation** (all errors together, `InvalidSettings`): each folder must be absolute and local (not UNC), existing, not a drive or system root, without spaces, `, ( ) * ? [ ] { } ! #` or quotes; `..` and repeated separators are resolved and a symlinked folder is replaced by its target. Also errors: `Write` or `Edit` set by hand in `DisallowedTools` (a rule with a path, such as `Edit(//c/output/reports/private/**)`, is kept and wins); any `Write`/`Edit`/`NotebookEdit`/`MultiEdit` rule in `AllowedTools`; a writable folder that contains or equals an `AddDirs` folder, the working directory or the attachment folder; `Isolation: Safe` or `None`; and a `PermissionMode` other than `dontAsk` (`acceptEdits` would make every `--add-dir` folder writable).

Use `ClaudeCodeWriteRecorder` (section 9) to know what was written. The provider does not control the content or size of what is written: the host must review it. Ignored in `Tags`; in `InProcess` it applies to Claude Code's own tools, not to framework tools.

## 13. Process environment and security

Only the configured executable is started, with an **argument list** rather than a command line, so nothing in a prompt, path or rule can become shell syntax. The prompt goes through stdin: it does not appear in the process list and is not limited by Windows' 32,767-character command line.

**Minimal environment.** The child's environment is emptied and receives only `PATH`, `PATHEXT`, system and user-profile variables, locale, proxy (`HTTP_PROXY`, `HTTPS_PROXY`, `NO_PROXY`, `ALL_PROXY`, both casings), certificates (`NODE_EXTRA_CA_CERTS`, `SSL_CERT_FILE`, `SSL_CERT_DIR`), `CLAUDE_CONFIG_DIR` and `XDG_*`; plus those named in `PassEnv` and those set in `Env`. `DISABLE_AUTOUPDATER=1` is always added, and in the interactive transport `CLAUDE_CODE_SDK_READS_SESSION_STATE=1`. `ANTHROPIC_API_KEY`, `ANTHROPIC_AUTH_TOKEN`, `ANTHROPIC_BASE_URL`, `ANTHROPIC_CUSTOM_HEADERS`, `CLAUDE_CODE_OAUTH_TOKEN`, `CLAUDE_CODE_USE_BEDROCK`, `CLAUDE_CODE_USE_VERTEX` and `CLAUDE_CODE_USE_FOUNDRY` are rejected in `Env` and `PassEnv` (`InvalidSettings`).

**Working directory.** By default `<TempDirectory>/cwd`, an empty folder, so that Claude Code does not accidentally load a project's `CLAUDE.md`. Claude Code's session folder depends on this directory.

**`ExtraArgs`** are appended at the end, but two groups of flags are rejected (compared on the text before `=`, case-sensitive), all together as `InvalidSettings`:

- **Forbidden**, because they would break isolation, statelessness or the permission floor: `--dangerously-skip-permissions`, `--allow-dangerously-skip-permissions`, `--bare`, `--resume`/`-r`, `--continue`/`-c`, `--session-id`, `--fork-session`, `--from-pr`, `--teleport`, `--bg`, `--background`, `--cloud`, `--remote-control`, `--worktree`/`-w`, `--chrome`, `--ide`, `--plugin-url`.
- **Managed by the provider**, because it writes them from its options; the error message names the option to use: `--input-format`, `--output-format`, `--mcp-config`, `--strict-mcp-config`, `--permission-prompt-tool`, `--settings`, `--system-prompt`, `--system-prompt-file`, `--append-system-prompt`, `--append-system-prompt-file`, `--tools`, `--allowedTools`/`--allowed-tools`, `--disallowedTools`/`--disallowed-tools`, `--permission-mode`, `--safe-mode`, `--restricted`, `--setting-sources`, `--plugin-dir`.

`--model`, `--max-turns`, `--max-budget-usd`, `--effort` and `--add-dir` have options of their own but are not rejected.

**Logs.** The prompt is never logged unless `TracePrompt: true` and level Trace, because a prompt may carry the code being analyzed.

## 14. Prompt cache

The subscription writes the main conversation's cache with a 1-hour TTL, and that write is billed at list price as 2x input. In a single call almost all input is written and never read back; in a loop (native, in-process or `Tags` rounds) each round writes only the new part and reads the rest. `PromptCache` picks the behaviour through Claude Code environment variables:

| `PromptCache` | Effect |
|---|---|
| `Auto` (default) | `Off` for a `Native` call without `Tools`, MCP servers or `AllowedCommands` (one model request); `FiveMinutes` otherwise (`Tags`, `InProcess`, any loop). |
| `Default` | Sets nothing. |
| `Off` | `DISABLE_PROMPT_CACHING=1`. |
| `FiveMinutes` (`5m`) | `CLAUDE_CODE_PROMPT_CACHE_TTL=5m`. |
| `OneHour` (`1h`) | `CLAUDE_CODE_PROMPT_CACHE_TTL=1h`. |

If `Env` or `PassEnv` already carry `DISABLE_PROMPT_CACHING` or `CLAUDE_CODE_PROMPT_CACHE_TTL`, the provider sets nothing and the log says `Env`. The mode applied appears in the `Invoking claude-code` line. `Auto` decides from the configured tools; the `Read` added by attachments does not count. Whether the cache changes how much subscription quota is consumed has not been measured.

## 15. Concurrency, quota and retries

**Concurrency.** The framework serves every `claude-code` profile with the one registered service instance, and any other instance a host builds draws on the same subscription, so the limit is per executable and shared between instances: one gate per **resolved path** of the executable (`claude` in `PATH` and its absolute path share limit and cool-down). **The limit of whoever creates the gate first wins.** `MaxConcurrentRequests` (2 by default) is the number of `claude` processes read at the same time.

**Quota.** The stream carries `rate_limit_event` lines with the utilization of the subscription's windows. The monitor keeps the fullest window and stops the call if the status does not start with `allowed`, or if utilization reaches `QuotaStopUtilization` (0.95 by default; `0` disables the threshold, not the stop on refusal). An `allowed_warning` status lets the call continue with a warning. That stop, and any failure classified as `QuotaExhausted` from its text, starts the gate's cool-down: for `QuotaCooldownSeconds` (300 by default; `0` disables it) every call on that executable fails immediately with `QuotaExhausted`, without starting a process. Quota monitoring needs `OutputMode: Stream`.

**Retries.** `RetryMaxAttempts` is the total number of attempts (2 by default, i.e. one retry) and only retriable failures are retried: in practice `Transient` (529, 5xx, 429, network). The delay starts at `RetryInitialDelaySeconds` (5) and doubles up to `RetryMaxDelaySeconds` (60). `Timeout` is reported as retriable to the framework, but the provider does not retry it, because the stopped run already spent quota. Quota, authentication, turns, budget, invalid output and configuration are never retried. These option names match the OpenAI service's, so the same JSON block configures either provider.

## 16. Errors

Every failure returns `LlmResult.Failure` with an `LlmProviderException` whose message starts with `[claude-code:<kind>]` and whose `Data["ClaudeCodeErrorKind"]` holds the kind (`ClaudeCodeErrorKind`). Each failure logs an Error line with kind, retriability and detail, except a call refused during the quota cool-down, which logs nothing. Two exceptions: caller cancellation propagates as `OperationCanceledException`, and in streaming `InvokeStreamingAsync` throws the same `LlmProviderException` instead of returning it (section 18).

| Kind | When | Retriable |
|---|---|---|
| `CliNotFound` | the executable is not at the path nor in `PATH` | no |
| `StartFailed` | the process does not start, or temp files cannot be created | no |
| `InvalidSettings` | invalid options, forbidden or managed flag in `ExtraArgs`, forbidden variable, executable that is a script, invalid in-process server name, invalid `WritableDirs`, invalid base64 in an attachment, attachments with `Read` denied | no |
| `NotSupported` | unsupported attachment type or size, attachment on an assistant or tool message, any attachment with `Attachments: Reject`; framework tools with `FrameworkTools: Reject` in `Native` | no |
| `McpUnavailable` | an `McpServers` server, or the in-process server, is not `connected` in the `init` line: the call stops before spending a turn | no |
| `Timeout` | `RequestTimeoutSeconds` exceeded; the process tree is killed | reported yes, not repeated by the provider |
| `QuotaExhausted` | stop by utilization or refusal, or usage-limit text; starts the cool-down | no |
| `AuthRequired` | login or credential text, or `api_error_status` 401/403 | no |
| `Transient` | `api_error_status` 429, 500, 502, 503, 504, 529, or overload or network text | yes |
| `MaxTurns` | monitor stop, `subtype: error_max_turns`, or the model kept calling framework tools after the refusal limit in `InProcess` | no |
| `BudgetExceeded` | `subtype: error_max_budget_usd` (`MaxBudgetUsd`) | no |
| `ExecutionError` | `subtype: error_during_execution` that matches nothing above | no |
| `ExitCode` | non-zero exit code whose text is not classified | no |
| `InvalidOutput` | no `result` object in the output, or the result has no text | no |
| `Error` | a `result` with an error that matches nothing | no |
| `HooksNotApplied` | the CLI rejected the hooks' `initialize`, answered `hooks_applied: false` or did not answer within 60 s (section 8) | no |

Classification order: turn or budget `subtype`, quota pattern, authentication pattern or status 401/403, transient status, transient pattern. With a non-zero exit code and no `result`, the text classified is stderr plus the stdout lines that are **not** conversation, so the content of a file that was read cannot turn a failure into `Transient` or `QuotaExhausted`. If a process emits more than one `result` line (a background sub-agent can cause this), the **last** one wins.

`--max-turns` and `--max-budget-usd` stop with no partial text (the budget can overshoot slightly). Leave margin: a generous `MaxTurns`, `MaxBudgetUsd` as a hard cap and, with `TurnBudgetHint`, ask the model to write before the stop.

## 17. Usage and cost

`service.Meter.Snapshot()` (`ClaudeCodeUsageMeter`) returns calls, failures, turns, tool calls (only with `Stream`), tokens (new input, cache write, cache read, output), accumulated list cost, elapsed time, usage per model and the last subscription utilization; `Reset()` zeroes it. Failures from the process start on (a process that does not start included) count as failed calls; configuration errors, a missing executable and cool-down blocks do not.

**Tokens.** The framework's `PromptTokens` is new input + cache write + cache read (everything sent to the model); `CachedPromptTokens` is the cache read. If `result.usage` is all zeros, `modelUsage` figures are summed. The reported model is the one in `modelUsage` with most output tokens.

**List cost.** `total_cost_usd` is the **API list price, not what the subscription charges**; quota consumption is better estimated from tokens and calls.

| Case | `CostUsd` of the call |
|---|---|
| Normal call | `total_cost_usd` of the `result` |
| Resumed session per conversation | `total_cost_usd` minus the accumulated cost stored in the state, never negative |
| `ResumeForAnswer` | only the resume's cost; the stopped run is not included, though its tokens are |
| `Tags` with a correction call | sum of both calls |
| `InProcess`, invocations that return `ToolCalls` | `0`, with the tokens of their segment |
| `InProcess`, final invocation | the whole turn's `total_cost_usd`, with the remaining tokens |

**`GetMaxContextTokens(model)`** returns the context window Claude Code reported in `modelUsage` for that model id or, if none, the `ContextTokens` value stored for that model name by the last request; for an unknown or null model, the constant 200,000. See section 22 about aliases.

## 18. Streaming and reasoning

`InvokeStreamingAsync` yields the answer while Claude Code writes it. It runs the same core as `InvokeAsync` (settings, session, live turn, hooks, attachments, retries, gate, quota, interpretation) and adds `--include-partial-messages`. The provider has no option of its own: set `UseStreaming: true` in the profile's or provider's `Inference`, with `OutputMode: Stream` (the default). See [docs/guides/llm-steps.md](../docs/guides/llm-steps.md#streaming) for how the step consumes chunks.

**The content rule.** Only text that is certainly the beginning of the final `Content` is emitted as content; the final chunk carries the rest. So the concatenation of the non-`IsThinking` deltas equals the `Content` that `InvokeAsync` would return. If emitted text were ever not a prefix of the final content, the final chunk adds nothing and a warning is logged, because what was delivered cannot be taken back.

Whether an assistant message is the answer or narration before a tool is only known at its end, so when Claude Code has tools of its own in play the text goes **per message** instead of live:

| Case | During the call | Final chunk |
|---|---|---|
| `Native` without own tools (`Tools: ""`, no MCP, no attachments) | text, piece by piece, as content | `IsComplete`, reason, usage; empty `Delta` |
| `Tags` with framework tools, no attachments | text before the first `<tool` tag | rest of the content and the calls as `ToolCallUpdates` |
| `InProcess` without own tools | the text of each segment | at a pause, `ToolCallUpdates` and reason `ToolCalls`; at the end, the usage |
| Own tools on (`Native` with `Tools` or MCP; attachments in any mode; mixed `InProcess`; `InProcess` already refusing calls) | narration of each message that ends in a tool, as `IsThinking` | the whole answer |
| `OutputMode: Json` | nothing | everything, with a one-time warning |

The final chunk carries `IsComplete`, `FinishReason`, `RawFinishReason`, the tokens, `NativeChunk` with the `result` object and, in `Tags` and `InProcess`, one complete `ToolCallUpdate` per call.

**Failures and cancellation.** A failure **before** any content is emitted is retried inside the provider as in `InvokeAsync`. One **after** is not retried (the caller would see the text twice): `InvokeStreamingAsync` throws the typed `LlmProviderException`. Narration emitted as `IsThinking` does not block a retry and is not withdrawn. Cancelling the token or stopping the enumeration cancels the core and kills the process, including a live `InProcess` turn.

**Cost in streaming.** `LlmStreamChunk` has no cost field, so the provider's `total_cost_usd` does not reach the step: `BaseLlmStep` prices the final chunk's tokens from the provider's `Models` list. Without a price there, the cost stays empty. `Meter` still records the list cost reported by the CLI.

**Retriability in streaming.** `BaseLlmStep` wraps an exception thrown by a streaming provider in a new `LlmProviderException` whose `IsRetriable` comes from `LlmProviderFailure.IsWorthRetrying` (only a `NotSupportedException` or an HTTP 4xx other than 408 and 429 is not retriable), so a quota failure in streaming ends up marked retriable for the framework's retry and circuit-breaker logic.

**Reasoning.** Claude Code's `thinking` blocks arrive with empty text and only a `signature` (observed with 2.1.325), so there is no reasoning text to show. A `thinking_delta` with text would be emitted as `IsThinking`.

## 19. MCP server for framework tools (ToolMcpServer)

With `InProcess` (section 7) framework tools are served from the host process and run by the step's loop. `AITaskAgent.ClaudeCode.Mcp.ToolMcpServer` is the alternative when the tools must live in **another process**, for example for a `Native` profile with a console host of its own: a small hand-written stdio server (line-delimited JSON-RPC 2.0) that publishes a list of `ITool`. Unlike in-process mode, Claude Code runs these calls through the server: they do not go through `MaxToolIterations`, the repetition detector, the step's events or the conversation history.

A console host builds the server and runs it on stdin/stdout:

<!-- snippet: context
IEnumerable<ITool> BuildMyReadOnlyTools() => [];
-->
```csharp
using AITaskAgent.ClaudeCode.Mcp;
using AITaskAgent.Core.Models;
using AITaskAgent.LLM.Tools.Abstractions;

IEnumerable<ITool> tools = BuildMyReadOnlyTools();   // your ITool instances
var server = new ToolMcpServer(
    serverName: "mytools",
    tools: tools,
    contextFactory: () => PipelineContextFactory.Create(),
    allowWriteTools: false,
    maxResultChars: 120_000);

await server.RunAsync(Console.In, Console.Out);
```

`contextFactory` returns the `PipelineContext` each tool call runs with; `PipelineContextFactory.Create()` uses the last `PipelineContextFactory` built in the process, so the host must have built one. Then declare the host in the profile's options; Claude Code starts it through the generated `--mcp-config`:

<!-- snippet: skip fragment of appsettings.json -->
```json
"Options": {
  "AddDirs": [ "D:/repos/project" ],
  "Tools": "Read,Grep,Glob",
  "MaxTurns": 12,
  "McpServers": { "mytools": { "Command": "C:/tools/MyToolsHost.exe", "Args": [ "--repo", "D:/repos/project" ] } }
}
```

The tools reach the model as `mcp__mytools__<tool>`; `ToolNameHints` can map the names the step's system prompt uses.

Behaviour:

- Handles `initialize` (negotiates `2025-11-25`, `2025-06-18`, `2025-03-26` or `2024-11-05`; an unknown version gets `2025-06-18`), `ping`, `tools/list`, `tools/call`, empty `resources/list` and `prompts/list`, and `notifications/cancelled`, which cancels the call in progress.
- Publishes only tools with `IsReadOnly` unless `allowWriteTools: true`; the others are skipped with a warning.
- Each request runs in its own task, so a slow tool does not block `ping` or other calls; responses are written serially.
- A tool that fails answers with `isError: true` and the message (readable by the model) instead of a protocol error; a result longer than `maxResultChars` (120,000 by default, minimum 1,000) is cut with a `[truncated: ...; narrow the query]` note.

The generated MCP config file is named after a hash of its content, so concurrent calls with the same servers share it. Values in `McpServers`, `AddDirs` and the other options take no placeholders other than `${NAME}`, which the configuration binder replaces with the environment variable in every string of the LLM section; set anything else per configuration (or on the command line, for example `--AITaskAgent:LlmProviders:Providers:ClaudeCode:Inference:Options:AddDirs:0=<path>`).

## 20. Options reference

All options are read by `ClaudeCodeSettings.From` from `LlmRequest.Options` (keys case-insensitive). Lists accept a JSON array or a comma-separated string (space-separated when there are no commas or parentheses). An empty array does not survive `IConfiguration`, so "no tools" is written `""` or `"none"`. Enumerations accept only one of their names, case ignored (`PromptCache` also `5m` and `1h`); any other text, a number (`"7"`) or a comma list (`"Safe,Restricted"`) is `InvalidSettings`. Numeric options with a minimum (`MaxTurns`, `MaxBudgetUsd`, `ContextTokens`, `MaxConcurrentRequests`, `RetryMaxAttempts`, `MaxAttachmentBytes`, `InProcessIdleTimeoutSeconds`, the retry delays) take their default when 0 or negative.

| Key | Default | What it does |
|---|---|---|
| `CliPath` | `BaseUrl`, else `claude` | Path of the `claude` executable. |
| `ToolMode` | `Native` | `Native`, `Tags` or `InProcess` (sections 6 and 7). |
| `InProcessServerName` | `aitask` | Name of the in-process server; letters, digits, `-` and `_`; must differ from the keys of `McpServers`. |
| `InProcessIdleTimeoutSeconds` | 600 | `InProcess`: seconds a parked turn waits for the next invocation before its process is killed; decimals allowed. |
| `InProcessQualifyToolNames` | `true` | Rewrites tool names in the step's system prompt with their prefix (section 7.4). |
| `Tools` | `Read,Grep,Glob`; none in `InProcess` | Claude Code's built-in tools (`--tools`); `""` or `none` for none. The shell is added with `AllowedCommands`, `Read`/`Write`/`Edit` with `WritableDirs`, `Read` with attachments. |
| `AllowedTools` | none | Extra rules for `--allowedTools`; a whole shell and, with `WritableDirs`, any write rule are rejected. |
| `DisallowedTools` | `Bash,PowerShell,Edit,Write,NotebookEdit,WebFetch,WebSearch` | `--disallowedTools`; from the default list the shell leaves with `AllowedCommands`, and `Write`/`Edit` with `WritableDirs`. |
| `DenyReadPaths` | none | Patterns that cannot be read or searched (section 12.4). |
| `AddDirs` | none | Folders readable besides the working directory (`--add-dir`). |
| `WritableDirs` | none | Absolute folders where Claude Code may write with `Write`/`Edit` (section 12.6). Ignored in `Tags`. |
| `Attachments` | `Files` | `Files` or `Reject` (section 5.1). |
| `MaxAttachmentBytes` | 20,971,520 (20 MiB) | Maximum decoded size of an attachment. |
| `WorkingDirectory` | `<TempDirectory>/cwd` (empty) | Working directory of the process. |
| `TempDirectory` | `%TEMP%/aitask-claude-code` | System prompt files, generated MCP config, default `cwd`, attachment folders, `sessions.json`. |
| `McpServers` | none | `{ "name": { "Command", "Args": [...], "Env": {...} } }` → generated MCP config; each server allowed whole. |
| `McpConfig` | none | An existing MCP config file; combined with `McpServers`. |
| `Isolation` | `Auto` | `Auto`, `Safe` (`--safe-mode`), `Restricted` (`--restricted`), `None` (section 12). |
| `OutputMode` | `Stream` | `Stream` (`stream-json --verbose`: in-flight control, streaming) or `Json` (result only: no monitor-side `MaxTurns`, no MCP check, no quota stop, no activity, streaming in one chunk). Forced to `Stream` in `InProcess` and with hooks. |
| `PermissionMode` | `dontAsk` | `acceptEdits`, `auto`, `manual`, `dontAsk`, `plan`; never `bypassPermissions`; only `dontAsk` with `WritableDirs`. |
| `PermissionPrompts` | `none` | `--permission-prompts`; an empty value omits the flag. |
| `MaxTurns` | 10; no cap in `InProcess` | Model round trips per call; enforced by the monitor and passed as `--max-turns`. |
| `MaxBudgetUsd` | no cap | `--max-budget-usd` per call, at list price. |
| `Effort` | the CLI's | `--effort`. |
| `SystemPromptMode` | `Replace` | `Replace`, `Append`, `InPrompt` (section 5). |
| `ToolNameHints` | none | `{ "view_file": "Read", "lookup": "mcp__mytools__lookup" }`: a mapping table at the start of the system prompt. |
| `VerifyHint` | `false` | Verification paragraph (only with tools). |
| `TurnBudgetHint` | `false` | Paragraph with the `MaxTurns` budget (only with tools and `MaxTurns` > 0). |
| `FrameworkTools` | `Warn` | `Warn`, `Ignore`, `Reject` for framework tools in `Native`. |
| `AllowedCommands` | none | Executables Claude Code may run through a narrow rule (section 12.5). |
| `CommandShell` | `Auto` | `PowerShell` on Windows, `Bash` elsewhere; can be forced. |
| `OnMaxTurns` | `Fail` | `ResumeForAnswer`: one resume at the turn cap (section 11). |
| `MaxTurnsAnswerPrompt` | see section 11 | Prompt of the resume. |
| `KeepSessions` | `false` | Keeps the `ResumeForAnswer` session file; does not apply with `SessionMode: Conversation`. |
| `SessionMode` | `None` | `Conversation`: one Claude Code session per conversation (section 10). |
| `SessionRetentionHours` | 168 | Hours of disuse after which the sweep deletes an indexed session; `0`: neither indexed nor swept. |
| `PromptCache` | `Auto` | `Auto`, `Default`, `Off`, `FiveMinutes` (`5m`), `OneHour` (`1h`) (section 14). |
| `QuotaStopUtilization` | 0.95 | Stop when the fullest window reaches this fraction; `0` disables it. |
| `QuotaCooldownSeconds` | 300 | Cool-down after a quota failure; `0` disables it. |
| `MaxConcurrentRequests` | 2 | `claude` processes read at once, per executable; the first creator's value wins. |
| `RetryMaxAttempts` | 2 | Total attempts, only for retriable failures. |
| `RetryInitialDelaySeconds` / `RetryMaxDelaySeconds` | 5 / 60 | Initial and maximum delay between attempts, doubling. |
| `ExtraArgs` | none | Raw arguments at the end; forbidden and managed flags in section 13. |
| `Env` | none | Extra process variables; credentials rejected. |
| `PassEnv` | none | Names of host variables passed besides the minimal set. |
| `PassMaxTokens` | `false` | Passes `MaxTokens` as `CLAUDE_CODE_MAX_OUTPUT_TOKENS` (a variable documented by Claude Code; its effect has not been verified with this provider). |
| `ContextTokens` | 200,000 | Context window reported to the framework until the CLI reports one (section 17). |
| `TracePrompt` | `false` | Writes the prompt to the Trace log. |

Not options: the interactive transport's internal waits (3 s for `idle`, 10 s to exit, 5 s to drain, 60 s for the hooks' `initialize` answer) and the in-process refusal cap of 10. Hooks are not configured in `Options` either: they go in the conversation metadata (section 8), with their timeout in `ClaudeCodeHooks.CallbackTimeout`. Streaming is enabled by the profile's `UseStreaming` (section 18).

## 21. What stays on disk

| What | Where | When it is deleted |
|---|---|---|
| System prompt of the call | `<TempDirectory>/system-<guid>.txt` | when the call ends; kept if deletion fails |
| Generated MCP config | `<TempDirectory>/mcp-<hash>.json` | never: reused by calls with the same servers. The in-process server leaves no file |
| Default working directory | `<TempDirectory>/cwd` | never (empty) |
| Attachments | `<TempDirectory>/attachments/<guid>/att-<n>.<ext>` | when the call ends, success or failure; in `InProcess`, when the turn ends or is abandoned |
| Files written by Claude Code | the `WritableDirs` folders | never: they are the output, managed by the host |
| `ResumeForAnswer` session | `<CLAUDE_CONFIG_DIR or ~/.claude>/projects/<cwd folder>/<id>.jsonl` (and `<id>/` if present) | when the call ends, unless `KeepSessions` |
| Session per conversation | same path, one per conversation | `ClaudeCodeSessions.Forget` or retention sweep |
| Session index | `<TempDirectory>/sessions.json` and `sessions.json.lock` | never; entries leave on sweep or forget |

Session files contain the prompts and the full content of what tools read (including attachments and, in `InProcess`, framework tool results). With `SessionMode: None` and `OnMaxTurns: Fail` (the defaults) the provider passes `--no-session-persistence` and Claude Code stores nothing.

## 22. Pitfalls and known limitations

- **`Safe` or `None` isolation set by hand** with file tools lets the user's permanent rules decide, so Claude Code may read or write outside the given folders; the provider only warns (section 12.1).
- **The native loop is observable but not controllable from the framework**: in `Native`, the framework's limits, repetition detector, exclusions and secret masking do not apply to what Claude Code reads. Copy exclusions into `DenyReadPaths`; masking can be done with a `PostToolUse` hook (section 8). `InProcess` solves this for framework tools, not for built-in ones.
- **Live `InProcess` turns** keep a process alive while the framework runs its tools; call `ClaudeCodeLiveTurns.Abandon` when a step will not come back. Hooks and observer are those of the first invocation. An abrupt host death is not covered.
- **No partial text**: a stop for `MaxTurns` (without `ResumeForAnswer`), budget, timeout or exhausted refusals loses what was spent.
- **Streaming**: with Claude Code's own tools the answer comes in the final chunk, not live; a failure after emitting text is not retried; the step uses catalog prices instead of the list cost, and the provider's retriability flag is lost by `BaseLlmStep` (section 18).
- **Attachments**: one extra round trip each, only the types of section 5.1, not announced when they arrive mid-turn in `InProcess`. `PromptCache: Auto` ignores the `Read` they add, so a text-only call with attachments runs with the cache off even though it makes two round trips.
- **Writing**: text only, no control of content or size, no folders with spaces (section 12.6).
- **Built-in PowerShell read-only commands** pass without a rule when `AllowedCommands` is set, and command paths with spaces are rejected (section 12.5).
- **Session per conversation**: in-process lock only, incompatible with parallel branches, the session grows with all tool traffic, and the system prompt must be stable (section 10).
- **Cost** is list price, not subscription consumption, and is under-reported with `ResumeForAnswer` (section 17).
- **Profile fallbacks in configuration overlays**: an array in `IConfiguration` is not emptied by an overlay but overwritten by index, so an overlay that moves a profile to this provider must also replace `Fallbacks:0`.
- **`GetMaxContextTokens` with aliases**: each request stores `ContextTokens` under the requested alias (`sonnet`) and the reported window under the full model id the CLI returns, so `GetMaxContextTokens("sonnet")` returns `ContextTokens`, not the reported window.
- **`ToolNameHints` without tools**: the mapping table is added even when the call has no tools, also in `Tags`; the other parts of the hints paragraph require tools.
- **Observer in `Tags`**: the observer is installed in any `ToolMode`, so `OnAssistantText` is called in `Tags` too (and, with attachments, the activity of `Read`).
- **Retention 0**: with `SessionRetentionHours: 0` sessions are not indexed, and `ClaudeCodeSessions.Forget` then deletes using the host's `CLAUDE_CONFIG_DIR`, not the one set in the profile's `Env`.

## 23. Not implemented

- **Attachments as content blocks** in the `stream-json` input, without a file and `Read`.
- **Per-call veto** through `can_use_tool` and `--permission-prompt-tool stdio`: today those requests are answered with an error and `--permission-prompt-tool` is rejected in `ExtraArgs`. Use a `PreToolUse` hook (section 8) to deny Claude Code calls.
- **`OnMaxTurns: ResumeForAnswer` in `InProcess`**.
- **Protection against an abrupt host death** for parked `InProcess` processes (no Windows Job Object).
- **`readOnlyHint` on framework tools**, which would need that information in `ToolDefinition` (calls arrive one at a time).
- **List cost in streaming**: `LlmStreamChunk` has no cost field.

## 24. See also

- [LLM steps](../docs/guides/llm-steps.md): profiles, the tool loop, `onToolLimit`, streaming.
- [Tag handlers](../docs/guides/tag-handlers.md): tags in the final text, processed as with any provider.
- [Attachments](../docs/guides/attachments.md): how images and PDFs are added to a conversation.
- [Custom LLM providers](../docs/extensibility/custom-llm-providers.md): the `ILlmService` contract this provider implements.
- [Configuration](../docs/guides/configuration.md): the `AITaskAgent:LlmProviders` section.
- [MCP](../docs/guides/mcp.md): MCP support in the framework.
