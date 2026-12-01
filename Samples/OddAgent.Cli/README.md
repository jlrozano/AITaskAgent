# OddAgent.Cli

Console conversation with the ODD agent over a repository, to try the workflow with a real model. It reuses the HTTP host's services in process (`OddAgent.Host`: `TurnService`, `ConversationStore`, options, permissions, suspended runs, cost caps): the generic host is built through `AddOddHost` and never started, so there is no Kestrel and no port. The conversation logic is not duplicated.

```powershell
dotnet run --project Samples/OddAgent.Cli -- --repo <path/to/repo> --settings <config>/odd.settings.json --state <config>/state
```

| Option | Meaning |
|---|---|
| `--repo <path>` | Required. Repository the agent reads, edits and runs commands in. |
| `--docs <path>` | Documents repository (`<docs>/odd` is the memory). Default `<repo>.odd-docs`, a sibling folder. |
| `--settings <file>` | `odd.settings.json` (see `Samples/OddAgent/odd.settings.example.json`). Default `<state>/odd.settings.json`. |
| `--state <folder>` | Persisted conversations and the allow list (`odd.allowlist.json`). Default `<repo>.odd-state`. Must be outside the repository and the docs. |
| `--max-cost <usd>` | Overrides `maxCostUsd` of the settings. |
| `--grant <name>` | Non interactive mode only (stdin redirected): grants that command; repeatable; shell interpreters are rejected. |
| `--turn-timeout <min>` | Per-turn limit in minutes: integer from 0 to 20160 (14 days). Default 60. `0` means no limit of its own (the console hands the host the 14-day ceiling; `pipelineTimeoutMinutes` of the settings still cuts the run). A negative, decimal, non numeric or larger value is a usage error (exit 2, nothing runs). |
| `--quiet` | Hides the progress lines. |

`--help`, an unknown argument, a missing value or a missing `--repo` print the usage and exit with code 2 before anything is built: nothing runs and no model is called. A configuration error (settings, missing key variable) exits with 1, also before any model call.

In the conversation: one line is one turn. `awaiting_user` shows the question and the next line is the answer; `awaiting_permission` shows command, args, reason and risk and asks `[s/N]` (s = yes); `suspended` shows the options (a number picks one) and resumes the run; `cost_limit` and `failed` show the reason and the conversation goes on. After each turn: `[coste: turno X USD, acumulado Y USD]` (turn cost and accumulated cost). `/salir`, `/exit`, `/quit` or end of input ends. The console's own messages are in Spanish. A turn is cancelled after 60 minutes by default (`--turn-timeout <min>` changes it, `0` = no limit of its own; `OddCliHost.DefaultTurnTimeoutMinutes`); the engine's own limits come from the settings (`stepTimeoutMinutes` 30 and `pipelineTimeoutMinutes` 60 by default, `0` = none; see [`OddAgent.Host/README.md`](../OddAgent.Host/README.md#time-limits-of-the-engine)), and the console prints a warning when the turn limit in force (`--turn-timeout`, 14 days for `0`) exceeds `pipelineTimeoutMinutes`.

A turn that ends `done` with `outcome: already_satisfied` (the request already existed; nothing was changed) prints the report, which starts with «Ya cumplido» ("already done"), and a dim `[resultado: already_satisfied]` line.

Progress lines (dimmed on a terminal): labelled steps, tools, failures and the model's answers; `--quiet` hides them. With stdin redirected each line is a message and permissions are denied unless granted with `--grant`.

The API key is read from the variable the settings name (`apiKeyEnvVar`, default `ODD_LLM_API_KEY`), never from a file.

Tests: `Samples/OddAgent.Tests/OddCliTests.cs` (argument parsing, help/unknown arguments without side effects, and the loop with the scripted model).
