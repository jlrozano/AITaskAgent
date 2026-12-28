# CopilotCliLlmService

`ILlmService` over the native GitHub Copilot CLI used as a program (`copilot -p`). Service type: `copilot-cli`. Namespace `AITaskAgent.CopilotCli`. Package `AITaskAgent.Extensions.Llm.CopilotCli` (assembly `CopilotCliLlmService`).

Register it with `services.AddCopilotCliLlmService()` and bind it by configuration (`ServiceType: "copilot-cli"`; `BaseUrl` = absolute path of the native `copilot` executable, required).
Tests: `CopilotCliLlmService.Tests` (offline, with `CopilotCliLlmService.FakeCopilot` standing in for the CLI).

## What the adapter does

Sections below "Contract of the CLI" record the probe calls the adapter was designed from; this section is what the code does today (`CopilotCliCommand.cs`, `CopilotCliLlmService.cs`).

- **Executable.** `BaseUrl` must be an absolute path; `.cmd`, `.bat`, `.ps1` and `.sh` are refused (`InvalidSettings`) and a missing file is `CliNotFound`. The npm global root is not searched.
- **Argv.** The argv of the probe (below) plus `--model <model of the request>`, the profile's `Model`. The configuration binder rejects a profile without one; only a request built by hand without a model leaves the flag out, and then the CLI uses its default. `--max-ai-credits` is the `MaxAiCredits` option (30 by default; a lower value is raised to 30). `-C` is `<call folder>/work`, created empty for each call (`StartFailed` if it cannot be created or is not empty); the usage file is `<call folder>/usage.json`. The call folder is `<TempDirectory>/<guid>` (`TempDirectory` absent: `studio-copilot` under the system temp folder) and is deleted when the call ends.
- **Environment.** Not `env -u`: the child gets only an allowlist of host variables (system and profile folders, `COPILOT_HOME`, proxy and certificate variables; no token variable), plus the names in `PassEnv` and the pairs in `Env`, and `COPILOT_AUTO_UPDATE=false`.
- **Prompt.** System prompt (or `"You are a careful assistant. Follow the user's instructions exactly."`), then one `role: content` block per message, then the JSON instruction (and schema) when the request asks for `JsonObject`. `Transport: argv` (default) sends it as the `-p` argument and refuses a prompt over 24,000 characters with `InvalidSettings`; `Transport: stdin` writes it to standard input with a fixed `-p` instruction (the real CLI ignores it, see "Transport decision").
- **Result.** Timeout: `RequestTimeoutSeconds`, 120 s by default (0 or less, or above 86,400: none); on timeout the process tree is killed and the call fails with `Timeout` (retriable, not retried by the provider). A non-zero exit fails with `AuthRequired` when stderr or stdout match an authentication pattern, else `ExitCode`. Parsing follows "Adapter parsing rule" steps 3 to 5; the answer is returned with the tokens of the usage file, no cost (`CostUsd` null) and a context window of 128,000 (a constant). `Meter` (`CopilotCliUsageMeter`) sums calls, AI credits and tokens of the successful calls. Streaming yields one final chunk. Every failure is an `LlmResult.Failure` with an `LlmProviderException` whose message starts with `[copilot-cli:<Kind>]` and whose `Data["CopilotCliErrorKind"]` holds the kind (`CopilotCliException.Kinds`); `InvokeStreamingAsync` has no result to return and throws that exception. Caller cancellation kills the process tree and propagates as `OperationCanceledException`.

## Contract of the CLI (observed with Copilot CLI 1.0.118)

Everything below was observed in two live calls; anything not observed is marked `not observed`.


### Version and executable

- `copilot --version` prints `GitHub Copilot CLI 1.0.118.` (second line: `Run 'copilot update' to check for updates.`). The npm package metadata says 1.0.105, the executable self-updates; every probe passes `--no-auto-update`.
- `copilot` on PATH is a shim. The native executable is `$(npm root -g)/@github/copilot/node_modules/@github/copilot-win32-x64/copilot.exe`; it exists and `--version` printed the same version as the shim, so both live calls used the native executable directly. The adapter takes this path from the configuration (`BaseUrl`) and does not resolve the npm global root itself; no `.cmd`/`.ps1` shim involved.
- Flags used were gated against the saved help of this version with the saved help output.

### Argv used (both calls)

```
env -u GH_TOKEN -u GITHUB_TOKEN -u COPILOT_GITHUB_TOKEN <copilot.exe> -p <prompt>
  --output-format json --stream off --no-color --no-auto-update --no-ask-user
  --no-custom-instructions --disable-builtin-mcps --disallow-temp-dir
  --deny-tool=shell --deny-tool=write --deny-tool=read --deny-tool=url --deny-tool=memory
  --max-ai-credits 30 -C <workdir> --usage-output-file <path>
```

No `--model` (the CLI chose `claude-sonnet-5.5`, reported as `providerId: copilot`). No allow flag of any kind. Call A used an empty local temp folder as `-C`. Call B ran with an empty `-C` value, so the working directory was the host application folder; `-C ""` is accepted silently by the CLI, so the adapter must always pass a non-empty, existing directory and verify it.

### Environment

- `GH_TOKEN`, `GITHUB_TOKEN`, `COPILOT_GITHUB_TOKEN`, `COPILOT_ALLOW_ALL` were all unset in the calling shell, and the calls additionally ran under `env -u`. Both calls authenticated with the stored login (no `copilot login` needed, no authentication prompt). Authentication failure behaviour: `not observed`.
- Workspace folder trust: for a folder not in `trustedFolders` the CLI emits a `session.warning` event (`warningType: folder_not_trusted`) and skips workspace `.mcp.json` servers. It exits 0. In the empty temp folder no warning appeared.
- A user-level plugin MCP server (`workiq`, source `plugin`) is loaded despite `--disable-builtin-mcps` and sits in status `needs-auth`; `--disable-builtin-mcps` only disabled the built-in `github-mcp-server`. No tool of that server appeared in the tool list sent to the model (21 tools: powershell, view, create, edit, web_fetch, grep, glob, task, sql, ... ). The adapter must not rely on `--disable-builtin-mcps` alone for isolation; deny rules for the kinds remain the control. Whether a configured MCP server with valid auth would be exposed: `not observed`.

### Exit codes

- Call A: exit 0. Call B: exit 0 (the run completed although the model could not read its input). A model-level failure therefore does not surface in the exit code; the adapter must validate the answer text.
- Any non-zero exit (authentication, policy, credit cap exceeded, invalid flag): `not observed`.

### stdout JSONL event sequence

With `--output-format json --stream off`, stdout is one JSON object per line. Common envelope fields: `type`, `data`, `id`, `timestamp`, `parentId`, optionally `ephemeral: true`. Observed `type` values, in order for Call A (success, one model call):

`session.start`, `session.mcp_server_status_changed` (several, ephemeral), `commands.changed` (ephemeral), `session.model_change` (x2), `session.mcp_servers_loaded` (ephemeral), `session.tools_updated` (ephemeral), `instruction.update`, `user.message`, `assistant.turn_start`, `model.call_start` (ephemeral), `model.call_finished` (ephemeral), `assistant.message`, `model.call_final_result` (ephemeral), `assistant.turn_end`, `session.usage_checkpoint`, `assistant.idle` (ephemeral), `result`.

Call B added `session.warning`, `assistant.reasoning`, `tool.execution_start`, `tool.execution_complete`, a second `assistant.turn_start`/`assistant.message`/`assistant.turn_end` pair.

- Final answer text: the `assistant.message` event with `data.toolRequests == []` (empty array) and non-empty `data.content`; path `data.content`. In Call A, `data.content` was exactly `{"probe":"p1-argv","ok":true}` (a string, the model obeyed the "only this JSON" instruction without code fences). With tool use, earlier `assistant.message` events carry `content: ""` and non-empty `data.toolRequests`; the answer is the last `assistant.message`.
- Model: `data.model` of `assistant.message` (`claude-sonnet-5.5`), also `session.model_change.data.newModel`.
- Last line is always `{"type":"result","timestamp":...,"sessionId":...,"exitCode":<n>,"usage":{"premiumRequests":<n>,"totalApiDurationMs":<n>,"sessionDurationMs":<n>,"codeChanges":{"linesAdded":0,"linesRemoved":0,"filesModified":[]}}}`. It carries `exitCode` and premium requests, not credits or tokens.
- `session.usage_checkpoint` is large (about 10 KB; prompt-cache and tool hashes). It carries `data.totalNanoAiu` and `data.totalPremiumRequests` but the usage file is the cleaner source.
- Excerpts (redacted by the wrapper; ids shortened):

```
{"type":"assistant.message","data":{"messageId":"...","model":"claude-sonnet-5.5","providerId":"copilot","content":"{\"probe\":\"p1-argv\",\"ok\":true}","toolRequests":[],...},...}
{"type":"model.call_final_result","data":{"model":"claude-sonnet-5.5","isByok":false,"result":"success"},"ephemeral":true,...}
{"type":"result","timestamp":"...","sessionId":"...","exitCode":0,"usage":{"premiumRequests":1,"totalApiDurationMs":1035,"sessionDurationMs":7846,"codeChanges":{...}}}
```

### Usage file (`--usage-output-file`)

Written when the session ends; a single pretty-printed JSON object. Key paths observed:

- AI credits: `totalNanoAiu` (nano AI units; credits = value / 1e9, derived, the file has no key named credits). Call A 6 612 550 000 (6.61255), Call B 8 834 920 000 (8.83492); both below the 30 cap. `aiCreditsStatus` was `complete`.
- Premium requests: `totalPremiumRequestCost` (1 and 1) and `totalUserRequests` (1 and 1).
- Tokens: `modelMetrics.<model>.usage.{inputTokens, outputTokens, cacheReadTokens, cacheWriteTokens, reasoningTokens}`; also `tokenDetails.{input,cache_read,cache_write,output}.tokenCount` (input there excludes cached tokens). A trivial prompt cost 26 375 input tokens (system prompt and 21 tool schemas, 26 371 written to cache), 19 output tokens.
- Other: `totalApiDurationMs`, `sessionStartTime`, `codeChanges.{linesAdded,linesRemoved,filesModifiedCount}`, `currentModel`, `providerModelMetrics[]`, `agentMetrics.main`.

### Latency

Wrapper wall time 11.3 s (Call A) and 11.1 s (Call B); API time 1.0 s and 2.9 s; `sessionDurationMs` 7.8 s and 9.5 s. Start-up overhead (about 7 s) dominates a one-line prompt.

### Tool requests

- Call A: no tool request (`toolRequests: []`).
- Call B: the model requested the `powershell` tool (`[Console]::In.ReadToEnd()`) to read standard input; the CLI answered `tool.execution_complete` with `success:false`, `error.code: "denied"`, message `Permission to run this tool was denied due to the following rules: \`shell\``. The shell deny rule held; no file was read or written (`codeChanges` all zero). Denial of `read`, `write`, `url`, `memory`: `not observed` (never requested).

### Transport decision

Argv only. In Call B (instruction in `-p`, body on stdin) the CLI did not append standard input to the prompt: the `user.message` content was exactly the `-p` text, the model said it could not read stdin, tried to read it through the shell tool (denied) and answered that it did not know the task. Verdict `failed`: stdin is not a transport while `-p` is given. The adapter therefore passes the whole instruction and body as the single `-p` argument. Consequences: (a) Windows command lines are limited (about 32 767 characters through CreateProcess); the maximum prompt length accepted by `-p` was `not observed` (only 80-character prompts were tried), so the adapter rejects prompts above a conservative limit (24,000 characters) instead of truncating; (b) stdin-only invocation without `-p` and a prompt file read through an allowed `read` rule were not tried (they would need a third call or a permission this provider never grants), so they are not used.

### Adapter parsing rule

1. Run the native executable with the argv above (always a non-empty existing `-C` directory, `--usage-output-file` to a file the adapter owns), capture stdout and stderr separately, enforce a timeout (an 11 s call is normal; the probes used a hard limit of 180 s, the adapter defaults to 120 s through `RequestTimeoutSeconds`).
2. Exit code non-zero: failure. Exit code 0 is necessary, not sufficient.
3. Parse stdout line by line as JSON; ignore unknown `type` values and malformed trailing blank lines. Require a final `type == "result"` object with `exitCode == 0`; otherwise failure (truncated or crashed run).
4. Answer = `data.content` of the last `assistant.message` event whose `data.toolRequests` is empty. If none exists or the content is empty, failure ("no answer"). A `tool.execution_complete` with `success == false` and `error.code == "denied"` means the model may have answered without the intended input; the adapter does not record it today (it ignores those events).
5. Model = `data.model` of that event. Usage: read the usage file, credits = `totalNanoAiu / 1e9`, tokens (`inputTokens`, `outputTokens`) from `modelMetrics.<model>.usage` (the first entry when the model has none); premium requests (`totalPremiumRequestCost`) are not read. A missing usage file after a run that reached the model is a warning, not a failure; a run that never reached the model (no `assistant.message`) has no usage file and does not count as a call in the ledger.
6. The adapter must never log the full stdout (it embeds system prompt hashes and session identifiers) beyond the answer text and the usage numbers.
