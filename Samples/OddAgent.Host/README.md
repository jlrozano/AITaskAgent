# OddAgent.Host

Minimal API that serves the ODD agent (`Samples/OddAgent`) to a chat: `POST /turn`, `GET /events` (SSE) and `GET /health`. Independent project: it references `OddAgent` (and through it the framework) and no other sample. One `OddRuntime` is shared by the whole host (the framework keeps process-wide registries).

## Run

```powershell
# from the repository root
copy Samples\OddAgent\odd.settings.example.json <config>\odd.settings.json   # provider, models per role, maxCostUsd; Verifier must differ from Coder
$env:ODD_LLM_API_KEY = "..."                                                   # the key is never read from a file
$env:ODD_HOST_RepoRoot = "<path of the repository the agent works on>"
$env:ODD_HOST_SettingsFile = "<config>\odd.settings.json"                      # absolute: a relative path resolves against the content root
dotnet run --project Samples\OddAgent.Host
```

It listens on `http://127.0.0.1:5200` (loopback). Configuration errors are printed at start-up, all at once, and the process exits with code 1.

## Configuration

`appsettings.json`, section `OddHost`; any key can be overridden with `ODD_HOST_<Key>` (`ODD_HOST_HostApiKey`, `ODD_HOST_Nested__Key`).

| Key | Default | Meaning |
|---|---|---|
| `RepoRoot` | required | Repository the agent reads and edits and where commands run. Fixed by the operator; no request can change it. |
| `DocsRoot` | `<RepoRoot>/docs` | Documents repository (`<DocsRoot>/odd` is the memory). |
| `SettingsFile` | `odd.settings.json` | Provider, models per role, `maxCostUsd` (see `OddAgent/odd.settings.example.json`). Must exist. Relative paths: content root. |
| `AllowListFile` | `odd.allowlist.json` next to the settings file | Persistent allow list of command names (JSON). Starts as `dotnet`, `git`; written when the user grants a command. |
| `PersistenceDir` | none | Folder where conversations and suspended contexts are saved as JSON to survive a restart. Not set: memory only. |
| `HostApiKey` | none | If set, `/turn` and `/events` require `X-Api-Key: <key>` or `Authorization: Bearer <key>` (constant-time comparison; never logged or echoed). |
| `MaxConversations` | 200 | A new conversation over the limit gets 503. |
| `ConversationTtlMinutes` | 720 | Idle time after which a conversation and its files are dropped (a janitor runs every minute). |
| `MaxEventBuffer` | 1000 | Events kept per conversation for `Last-Event-ID`. |
| `MaxMessageChars` | 20000 | Longer messages get 413. |
| `EventTextMaxChars` | 500 | Free text in SSE events (LLM output, tool output, errors) is cut to this. |
| `MaxConversationCostUsd` | 0 | Cost cap of a whole conversation: 0 = same as `maxCostUsd` of the settings, negative = none. |
| `TurnTimeoutMinutes` | 30 | A longer turn is cancelled and answers `failed`. Keep it at or below `pipelineTimeoutMinutes` of the settings (60): the engine cuts a run at that limit first, and the host warns at start-up when this value is longer. |
| `KeepAliveSeconds` | 15 | Silence after which SSE sends `: keep-alive`. |
| `AllowedHosts` | loopback names | `Host` header values accepted (`host` or `host:port`, `*` any). Not set: `localhost`, `127.0.0.1`, `[::1]` (on the listening ports) when the host listens on loopback only, any host beyond loopback (a key is then mandatory). Others get 421 `host_not_allowed` (DNS-rebinding guard; it applies with or without `HostApiKey`). |
| `MaxConcurrentTurns` | 1 | Turns running at once in the whole host (one repository: two `dotnet test` on the same tree collide). A turn that gets no slot within `TurnQueueSeconds` (120) answers 429 `host_busy`. Two host processes on one repository are not coordinated. |
| `MaxGlobalCostUsd` | 0 | Cost cap of the whole host per UTC day (0 = none); persisted in `PersistenceDir` (`budget.json`) when set. Over it, turns answer `cost_limit`. |
| `MaxRequestBodyBytes` | 262144 | Larger bodies get 413 `body_too_large`; an `answer` over `MaxMessageChars` gets 413 `answer_too_long`. |

## Time limits of the engine

The framework's own defaults (10 minutes per step, 60 minutes per run) can cut a real turn: a model that loops over tools plus a real `dotnet test` may not fit (a step then fails with `Step <id> exceeded its limit of 600 s`). The limits are settings of `odd.settings.json` (or environment variables, which win), in minutes, applied by `OddRuntime` to `AITaskAgent:Timeouts`:

| Setting | Variable | Default | Meaning |
|---|---|---|---|
| `stepTimeoutMinutes` | `ODD_STEP_TIMEOUT_MINUTES` | 30 | One step: a model call with its tool loop, a script, a command. Becomes `DefaultStepTimeout`. |
| `pipelineTimeoutMinutes` | `ODD_PIPELINE_TIMEOUT_MINUTES` | 60 | A whole turn. Becomes `DefaultPipelineTimeout`. |

`0` means no limit; a negative number, one above 14 days or a value that is not a number is a configuration error. The five steps of the package that run other steps inside their own execution (`explore`, `doc_loop`, `plan_loop`, `work`, `work_batch`) declare no limit in `workflow.yaml`, so the run limit is what covers them (a loop or a parallel counts the time of all its children). The framework's `DefaultToolTimeout` is opt-in (no limit by default) and this host does not set it, so `run_command` is only limited by its own timeout (`OddToolOptions.CommandTimeout`, 2 minutes, `Tools/OddPermissions.cs:17`). `TurnTimeoutMinutes` (30 here, 60 by default in the console, `--turn-timeout`) should not exceed `pipelineTimeoutMinutes`.

## Security

- `HostApiKey` needs at least 16 characters. `SettingsFile`, `AllowListFile` and `PersistenceDir` must be outside `RepoRoot` and `DocsRoot` (real paths, links followed): the agent writes there and could rewrite its own configuration. `DocsRoot` may be inside `RepoRoot` (default) or outside; outside, it is granted to the file tools and `host.file` as a second root.
- Commands get a minimal environment (never `ODD_*`, the API key or anything that looks like a secret) and live in a job object that dies with the call.
- `maxCostUsd` > 0 requires `prices` for the model of every role in `odd.settings.json` (or `allowUnpricedModels`); the cost is metered per model call.
- A denied command stays denied for the whole conversation; `permission { command, grant: true }` lifts it (also without a pending request). The permission answer carries `risk` (`low` for `dotnet`/`git`, `high` otherwise).
- On Windows the host moves its current directory out of the repository and refuses to start if a `dotnet.exe` or `git.exe` sits in `RepoRoot`, the host folder or the current directory.

- **This host can run commands in `RepoRoot`** (and edit its files). Treat it like a shell on that repository.
- It listens on loopback only. To change it (`Kestrel:Endpoints:Http:Url`, `urls`, `ASPNETCORE_URLS`), set `HostApiKey`: a non-loopback address without a key makes the host refuse to start. Even with a key, put TLS in front of it; the key travels in a header.
- The allow list holds **names**, not command lines: allowing `dotnet` allows everything `dotnet` can do (`dotnet run`, `dotnet tool`...). Shell interpreters (`cmd`, `powershell`, `bash`, `sh`, `env`, `wsl`...) are always blocked, in the allow list file too. `run_command` has no shell: executable plus argument list.
- A permission answer must name the command that is pending in that conversation; anything else is refused (the one exception is `grant: true` for a command denied earlier, which is accepted with nothing pending).
- Browsers' `EventSource` cannot send headers: with a `HostApiKey`, read `/events` with `fetch` or through a proxy that adds the header.
- SSE events are a fixed projection of the framework's events (no step results, tool arguments or prompts); free text is cut to `EventTextMaxChars`, and the host key and the provider key are masked wherever they would appear.
- Persisted files hold the workflow's JSON keys (plan, decisions, user messages), the pending permission, the cost and, for a suspended run, its step results: no API key, no allow list, no live object.

## Contract

JSON, camelCase, nulls omitted. Errors: `{ "error": "<code>", "message": "..." }`.

### `POST /turn`

```bash
curl -s http://127.0.0.1:5200/turn -H "Content-Type: application/json" -H "X-Api-Key: $KEY" \
  -d '{"message":"Add validation of negative amounts to the orders"}'
```

Body: `message` (required unless `permission`), `idConversacion` (absent: a new one is created and returned; only ids the host minted exist), `idContexto` (resume a suspended run), `permission` (`{ "command": "node", "grant": true }`), `answer` (resume only: JSON answer; absent, the answer is `{ "choice": message }`).

Answer:

```json
{ "status": "done", "idConversacion": "3f2a...", "response": "...", "finalReport": { "status": "done", "verified": [], "riskLine": "Risk: none", "nextStep": "...", "deliveryQuestion": "..." },
  "costUsd": 0.42, "turnCostUsd": 0.42 }
```

| `status` | Meaning | Extra fields | What the chat does |
|---|---|---|---|
| `done` | Turn finished | `response` (text), `finalReport` (when the workflow produced one), `outcome` (optional, see below) | Show it. |
| `awaiting_user` | The agent needs clarification | `question` | Show it; the user's answer is the `message` of the next `/turn` with the same `idConversacion`. The reply need not be self-contained: the workflow keeps the original request and the question, and treats the next message as the answer (if it is really a different request, the classifier detects it and the old one is dropped). The chat history itself is not carried, only the workflow's keys. |
| `awaiting_permission` | The agent asked to run a command outside the allow list | `permission` `{ command, args, reason, requestedAt }`, `response` | Ask the user; answer with `permission` (below). Until then plain messages get 409 `permission_pending`. |
| `suspended` | A run waits for a decision (HITL) | `idContexto`, `question`, `options`, maybe `error` (answer rejected by the schema) | Show the question; resume with `idContexto` plus `answer` (or `message`). |
| `failed` | The turn failed or timed out | `error` | Show it; the conversation keeps the state of its last good turn. |
| `cost_limit` | The cost cap stopped the run (or the conversation's budget was already spent) | `error` | Tell the user; HTTP status is 200. |

`costUsd` is the conversation's accumulated cost, `turnCostUsd` this turn's.

`outcome` is a new optional field of a `done` answer, absent in every other case (a client that does not know it keeps working). The only value today is `already_satisfied`: the planner found, with code and existing tests it cites (`path:line`, in `finalReport.verified`), that what was asked already exists, so the workflow changed nothing and ran no RED/GREEN/regression. `response` then starts with «Ya cumplido» ("already done"; the workflow's prompts are in Spanish). Tests: `OddSimulation2FixesTests.cs` (`OddSimulation2HostTests`).

The workflow's context also carries `conversationId` (the `idConversacion`, set by the host in every turn, never taken from stored keys) and `projectName` (the repository folder as a memory segment); the `remember` prompt gives both to `memory_save` / `memory_session_summary`.

Errors: 400 `empty_message`, `invalid_json`, `invalid_request`, `invalid_permission`, `blocked_command`; 401 `unauthorized`; 404 `conversation_not_found`, `context_not_found`; 409 `turn_in_progress` (one turn at a time per conversation; different conversations run in parallel), `permission_pending`, `no_pending_permission`, `permission_mismatch`, `context_lost`; 413 `message_too_long`; 503 `too_many_conversations`. The 409 about permissions carry `permission`, except `no_pending_permission`.

**Permission.** After `awaiting_permission`:

```bash
curl -s http://127.0.0.1:5200/turn -H "Content-Type: application/json" \
  -d '{"idConversacion":"3f2a...","permission":{"command":"node","grant":true}}'
```

`grant: true` adds the name to the allow list (persisted) and resumes the agent with the standard "permission granted" message; `grant: false` denies it for the rest of the conversation ("permission denied"). Either way the agent continues the same plan (no new classification or exploration). A shell interpreter is refused with 400 whatever the pending request.

**Suspended run.** `status: suspended` ends the turn with a question; the run itself is kept (in memory and, with `PersistenceDir`, on disk, so it survives a restart):

```bash
curl -s http://127.0.0.1:5200/turn -H "Content-Type: application/json" \
  -d '{"idContexto":"<idContexto>","answer":{"choice":"<one of the options>","comment":""}}'
```

The steps already done are not repeated. An answer the step's schema rejects suspends again with the same `idContexto`. An `idContexto` is consumed when the run ends; a failed resume discards the run. A `/turn` on that conversation without `idContexto` discards the suspended run and starts a new turn. Limit of the framework ([Human in the loop](../../docs/guides/human-in-the-loop.md)): a `SuspendStep` inside a `ParallelStep` branch is lost; the ODD workflow suspends only outside parallel steps.

### `GET /events?idConversacion=<id>`

`text/event-stream`. Each event: `id: <n>` (increasing per conversation), `event: <type>`, `data: <json>`. Reconnect with `Last-Event-ID` (or `?lastEventId=`) to get what was missed (bounded buffer; an `odd.gap` event says older ones were dropped; after a host restart ids start again, and a cursor from before it replays the buffer when it is above the new last id). `: keep-alive` comments keep idle connections open; the stream ends when the client disconnects or the conversation expires.

Types: `turn.started`, `turn.completed` (`status`, `costUsd`), `pipeline.started`, `pipeline.completed`, `pipeline.suspended`, `step.started`, `step.completed`, `step.routing`, `step.validation`, `step.timeout`, `branch.started`, `branch.completed`, `loop.exhausted`, `llm.request`, `llm.response` (final answers only; no streaming or thinking chunks), `tool.started`, `tool.completed`, `tag.started`, `tag.completed`.

```bash
curl -N "http://127.0.0.1:5200/events?idConversacion=3f2a..." -H "X-Api-Key: $KEY"
```

## How a chat uses it

1. Open `/events` for the conversation (after the first `/turn` answer gives the `idConversacion`, or reconnect with `Last-Event-ID`) and show progress.
2. `POST /turn` with the user's text and keep `idConversacion`.
3. Switch on `status`: `done` shows `response`; `awaiting_user` shows `question` and the next user text is a normal `/turn`; `awaiting_permission` shows the command, args and reason with Allow / Deny buttons that post `permission`; `suspended` shows `question` and `options` and posts `idContexto` plus the chosen `answer`.
4. `cost_limit`, `failed` and the 409/503 errors are shown as they are.

## Tests

`Samples/OddAgent.Tests/OddHostTests.cs`: the host in memory with `WebApplicationFactory` (TestServer, no ports), the real workflow, a scripted model and a fake `dotnet`/`git`.
