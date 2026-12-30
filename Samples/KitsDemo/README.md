# KitsDemo

**English** · [Español](README.es.md)

> [!NOTE]
> The framework is under active development and is not yet production-ready. APIs and behaviour may change without notice.

KitsDemo is the showcase of the AITaskAgent framework: one web page, served by a small ASP.NET Core host, where a principal
agent coordinates background sub-agents, proposes a plan and runs it while you watch the graph, asks you questions,
creates new agents on request, saves files for you to download and draws Excalidraw and Mermaid diagrams inside the chat.
Next to it sit a plain chat with tools and the LLM configuration editor, the two React kits of the repository
(`@jlrozano/aitaskagent-chat` and `@jlrozano/aitaskagent-llm-config`). Everything in the **Agents** tab also runs **without any model**:
simulated mode, on by default, replaces the LLM with a scripted one, so the whole tour costs nothing and needs no key.

![A plan running in simulated mode: the two researchers finished, the writer working and the reviewer pending, with the live graph and the process panel](docs/images/plan-running-en.png)

## Contents

- [Quick start](#quick-start)
- [Feature tour](#feature-tour)
- [Architecture at a glance](#architecture-at-a-glance)
- [Reference](#reference)
- [Tests](#tests)
- [Troubleshooting](#troubleshooting)
- [In development](#in-development)
- [Limits (on purpose)](#limits-on-purpose)
- [License](#license)

## Quick start

You need the **.NET 10 SDK** (the repository targets `net10.0`) and **Node.js 22** with npm to build the client (Vite 8 asks
for Node `^20.19.0 || >=22.12.0`). The built client (`wwwroot/`) is not in git, so build it once before the first run:

```bash
cd Samples/KitsDemo/ClientApp
npm install          # once
npm run build        # typecheck + vite build into ../wwwroot
cd ..
dotnet run           # serves http://127.0.0.1:5197
```

Open **http://127.0.0.1:5197**. The address is fixed (`KitsDemoApp.Url`); `?tab=agents` or `?tab=config` opens that tab
directly. To work on the client, keep `dotnet run` going and start `npm run dev` in `ClientApp/`: Vite serves
http://localhost:5173 and proxies `/api` to 5197.

**Without a model.** Open the **Agents** tab and type `Prepare a note on solar energy and review it`, the example the empty
tab suggests. The scripted model recognises its phrases in English and in Spanish whatever the language of the UI, and
writes its answers in the language of the UI; the full list is under *Simulated phrases* in the
[Reference](#reference). In the **Chat** tab, `/demo` answers without calling any model.

**With a real model.** Open the **Configuration** tab, add a provider and a profile, mark the profile as default and save.
The editor writes `llm.json` in the project folder (another folder with `KitsDemo:DataDir`); the file is ignored by git and,
when missing, the host creates it with a `claude-code` provider and a `default` profile on `haiku`. Saving reloads the
configuration, so the next chat turn or agent flow already uses the new profile. `llm.example.json` is a template to copy:
a Claude Code provider with `ToolMode: InProcess` and an Azure OpenAI provider whose key is `${AZURE_OPENAI_KEY}`, expanded
from the environment (`ApiKey` supports `${VAR}`; see [Configuration](../../docs/guides/configuration.md#environment-variables-in-apikey)).
The service types offered are the ones the host registers: `claude-code`, `copilot-cli`, `openai`, `openai-responses`,
`azure-openai`, `azure-openai-responses`, `openrouter`, `ollama` and `gemini`.

Claude Code needs its CLI installed and signed in, and in its default `ToolMode` (`Native`) it runs its own tools and
ignores the framework's: set `ToolMode` to `InProcess` or `Tags` to see the demo's tools, which the agent coordinator
requires. For a free end-to-end check, build `ClaudeCodeLlmService.FakeClaude` and set its `claude-fake.exe` as the
provider's `BaseUrl`: the chat answers `FAKE-OK: <your text>`.

## Feature tour

Each stop says what to type, what to look for and which part of the framework does the work. Unless stated otherwise the
prompts go to the **Agents** tab with simulated mode on.

### A principal that delegates to background sub-agents

**Try** `Prepare a note on solar energy and review it`. The principal launches `researcher` and `writer` in parallel, and
`reviewer` because the text asks for a review. The writer asks you which tone you want, with «Formal» and «Friendly» as
options (free text also works); the reviewer asks the coordinator
instead, and the principal answers it. While this runs you can keep writing to the principal, reload the page (the view
is rebuilt from the event stream) or open the same session in another tab with `?tab=agents&sid=<id>`. It takes about
15 seconds plus your answer.

**You'll see** one line per live sub-agent above the message box, a card per process in the side panel with its timer,
tokens and live output, and the principal's answer once the agents finish.

**Powered by** `AgentCoordinatorStep` from `AITaskAgent.Extensions.Agents`, with agents defined as Markdown files (frontmatter
plus system prompt) and run in the background; the demo streams the coordinator's events to the browser over a
per-session SSE. See [Agent coordinator](../../docs/guides/agent-coordinator.md).

### Plans with a live graph, and YAML workflows

**Try** `Prepare a technical report on serverless computing, researching pros and cons`. The principal proposes a plan (two
researchers in parallel, then the writer, then the reviewer) and waits for **Run** or **Change…**. Once confirmed, the plan
becomes a process (`p-1`) with one child process per agent step (`p-1.1`, `p-1.2`…), and each step receives only what the
step before it produced.

![The plan proposed by the principal: the graph of the proposed plan, one line per step and the Run and Change… options](docs/images/plan-confirmation-en.png)

**You'll see** the plan card with its numbered steps (1a, 1b, 2, 3) and, folded inside it, the plan graph: one box per
agent step, frames for sequences and parallel blocks, and the state of every node updated live from its process. Clicking
a step scrolls the panel to its process. At the end the principal presents the writer's report untouched, with the
reviewer's verdict in its introduction, and the report's Excalidraw diagram is drawn in the chat.

**Powered by** `run_plan`, a tool the coordinator gives the principal (not a command, skill or agent, so it is not in the
`/` menu), which runs the plan with the framework's pipeline engine, and the coordinator's `ask_user` for the
confirmation. A plan holds only agent steps, sequences and parallel blocks. Plans can also be written ahead of time: every
`Agents/Prompts/workflows/*.yaml` is a workflow the principal runs by name, with the same three step types
(`reviewed-note.yaml`, write a note and review it, ships with the demo). See
[Plans and workflows](../../docs/guides/agent-coordinator.md#plans-and-workflows).

### Questions in both directions

**Try** `Prepare a note on solar energy, but ask me the format first`: the principal asks straight away, with three options,
launches nothing and the flow waits for your answer; your next message is that answer. With
`Prepare a note on solar energy and ask me while you work if you need anything` it launches the agents and asks about the
audience at the same time.

**Powered by** `ask_user` (the principal's, added by the coordinator, and the sub-agents') and `ask_coordinator`. Questions
can have a deadline (`questionTimeoutSeconds`), and a flow that only waits for you goes to rest and resumes with your next
message. See [Questions from the principal](../../docs/guides/agent-coordinator.md#questions-from-the-principal) and
[Rest, saved state and resuming](../../docs/guides/agent-coordinator.md#rest-saved-state-and-resuming).

### Stopping agents

**Try** `stop the writer` in the middle of a flow, or the **Stop** button on any live process card. The
principal has `cancel_agent` and uses it when you ask in plain language; the button calls the same cancellation. What the
agent did is kept and its card ends as cancelled. **Cancel flow** stops everything, and **New session** starts over in
that browser tab only.

### Results that survive across flows

**Try**, after the note above, `Redo it as a report with diagrams`. The principal
lists the processes of earlier flows, passes their results to a new `writer` as `inputs`, and publishes the outcome with
`present_result`, so the model does not rewrite it. The writer loads the `excalidraw-diagrams` skill and keeps the tone
you chose before.

**Powered by** the agent result store (`FileAgentResultStore`, one JSON per process under `App_Data/agent-results`): process
ids belong to the conversation, not to the flow. See [Handing results on](../../docs/guides/agent-coordinator.md#handing-results-on-inputs-and-present_result)
and [Results across flows](../../docs/guides/agent-coordinator.md#results-across-flows-the-result-store).

### Creating agents, and launching them by name

**Try** `/create-agent create two agents: a notice writer and a web researcher`. The creator designs both (in simulated mode,
`copywriter` and `web-researcher`), with their tools, skills and prompt, and saves them in the **library** (a folder of
agent files). Then `/copywriter Write a water-outage notice` launches one of them directly, without the principal; asking
the principal `create an agent that …` leaves the new agent in the **conversation** only, and `/save-agent <name>` moves it
to the library.

**Powered by** the coordinator's agent creator and `launch_agent`. Creation can be turned off per flow or in the
configuration. See [Agents beyond the catalog](../../docs/guides/agent-coordinator.md#agents-beyond-the-catalog).

### Slash commands and skills

**Try** typing `/` in the message box: the menu lists commands (`/help`, `/agents`, `/create-agent`, `/save-agent`,
`/delete-agent`, `/cancel p-N`), skills and agents, and a name wins in that order: command, then skill, then agent.
`/excalidraw-diagrams a customer sign-up flow` sends `a customer sign-up flow` to the principal with that skill loaded for
that activation only (see [Limits](#limits-on-purpose)), and the answer is a diagram. Both shipped skills are visible to
the model, so the agents granted them (`writer`, `reviewer`) load them on their own; the principal has no skills of its
own and gets one only when you call it. `/writer <task>` launches that agent directly,
without the principal. A mistyped `/name` gets a suggestion instead of reaching the model. The menu has a section for each kind, Commands, Skills and Agents
(the agents grouped by where they come from: catalog, library, this conversation), shows at most five entries per section
with a «N more» row for the rest, filters across every section as you type and moves across them with the keyboard. It
lists only what you can call: an entry switched off in the Configuration tab (below) is not there, and typing its `/name`
is refused.

![The / menu over a running plan: the coordinator's commands with their usage, then the skills and the agents](docs/images/slash-menu-en.png)

**Powered by** the coordinator's command router and the framework's skill registry (`skills/*/SKILL.md`); the menu is the
chat kit's `slashEntries`. See [Commands and skills](../../docs/guides/commands-and-skills.md) and
[What the user types](../../docs/guides/agent-coordinator.md#what-the-user-types-commands-skills-and-agents).

### Files to download

**Try** `give me a file with a summary`, or `download it` to save the principal's last answer. **You'll see** a file card in
the thread and the side panel's file list, with a download link and a bin. In the Chat tab, `/demo file` (or
`/demo fichero`) creates a sample file without a model.

![The Chat tab after /demo file: the file card with its Download button, the answer with the link and the file in the Features panel](docs/images/chat-demo-file-en.png)

**Powered by** the demo's `create_download` tool, available to the chat, the principal and every sub-agent. Files are kept
for 24 hours after their creation or last download, and deleted with the session.

### Rich Markdown in the chat kit

**Try** `/demo` in the **Chat** tab. The answer arrives without a model: a reasoning block, a simulated tool call and a long
Markdown sample with tables, four Mermaid diagrams (a small one, a 30-node flowchart, a long sequence and a state
diagram), code in a dozen languages (JSON, YAML, SQL, C#, TypeScript, Python, Bash, PowerShell, XML, HTML, CSS and
diff) and three long blocks to test scrolling.

**You'll see** Mermaid in the kit's viewer (zoom, pan, full screen, themes, downloads), code highlighted with Shiki and
loaded per language, one-line JSON and XML pretty-printed, and ` ```excalidraw ` blocks (or ` ```json ` blocks holding a
scene) drawn as diagrams with copy, `.excalidraw` download, JSON view and full screen. All of it comes from
`loadRichMarkdown()` in `@jlrozano/aitaskagent-chat/rich`. See [`Web/chat/README.md`](../../Web/chat/README.md#markdown-and-mermaid).

### A chat with tools and a panel of switches

**Try**, with a real profile, `What time is it, and what does the front page of https://example.com say?`. The turn runs as one framework step (`BaseLlmStep` in a `Pipeline`) with a tool loop, and its events
reach the browser as `chat-protocol/1`: streamed text and reasoning, tool calls with input, output, time and error.

The **Features** panel on the right switches every capability on and off live: each tool (`get_current_time`, `web_fetch`, `web_search`,
`create_download` and the nine file tools, unchecked until you tick them), the feedback level, tool calls, inspector and reasoning, attachments (images and PDF go to the model,
text files are pasted into the message), the model picker and a reasoning-level picker that overrides the profile for one
turn only, and the Markdown options. See [LLM steps](../../docs/guides/llm-steps.md), [Tools](../../docs/guides/tools.md) and
[Attachments](../../docs/guides/attachments.md).

### The LLM configuration editor

The **Models** sub-tab of the **Configuration** tab is the `@jlrozano/aitaskagent-llm-config` kit over the framework's
`AITaskAgent.Extensions.Llm.AspNetCore` endpoints: providers, profiles, defaults for every profile, fallbacks and prompt templates (`templates/`), with each service's
own settings form, model listing and validation before saving. See [`Web/llm-config/README.md`](../../Web/llm-config/README.md)
and [Configuration](../../docs/guides/configuration.md).

### Observability (opt-in)

With the standard `OTEL_EXPORTER_OTLP_ENDPOINT` variable set, the demo exports the framework's traces, its metrics and the logs over OTLP/gRPC (`DemoTelemetry.cs`); without it nothing changes. The quickest backend is the
Aspire Dashboard in a container:

```bash
docker run --rm -d --name aspire-dashboard -p 18888:18888 -p 4317:18889 \
  -e DOTNET_DASHBOARD_UNSECURED_ALLOW_ANONYMOUS=true mcr.microsoft.com/dotnet/aspire-dashboard:latest
OTEL_EXPORTER_OTLP_ENDPOINT=http://localhost:4317 dotnet bin/Debug/net10.0/KitsDemo.dll   # from this folder, after a build
```

Open `http://localhost:18888`. A flow shows as one trace, `Pipeline.agent-flow > Step.Coordinator > Agent.principal > Step.principal > LLM.Invoke / Tool.*`, with an
`Agent.<name>` per activation of an agent: when it asks something, the gap until the next one is the wait for the answer. The
tokens and cost of every model call are on its `LLM.Invoke`. The dots on the bars are the log lines written inside that span.
Answers, prompts and tool arguments and results stay out of the spans unless `AITaskAgent__Observability__IncludeContent=true`,
and out of the logs above the `Trace` level (`Logging__LogLevel__AITaskAgent=Trace`). The dashboard keeps nothing after a restart and the command
above turns its authentication off: development only.

### Who can call skills, agents and commands

**Try** the **Skills**, **Agents** and **Commands** sub-tabs of **Configuration**. Each skill and agent has two switches,
«In / menu (user can call it)» (`user-invocable`: the user can call it with `/name`) and «Model can use it» (the inverse of
`disable-model-invocation`: for a skill, models may load it; for an agent, the principal gets a tool for it and can launch
it or put it in a plan), and each command one, «Enabled». A skill without either field is in the menu and visible to the
model, as in Claude Code; `invocation: explicit` (the first format) is the only way to keep a skill out of the
model's listings, the principal's included, while it can still be granted to agents. An agent with the menu off and the model on is for internal
use (only the principal launches it, plans included). With both off nobody can use the item, and the tab says so with a
warning. Turn off `/cancel` or the menu switch of `writer` and type `/` in a new flow of the Agents tab: the entry is
gone, and typing it gets a refusal. A change applies to the next flow; a running one keeps what it started with.

The built-in items (the example skills, the catalog agents, the coordinator's commands) are never rewritten: the changes go
to `App_Data/invocation-overrides.json`, laid over what their files say, and «Restore defaults» removes an item's
override. The agents of the library are yours: their switches, description and profile are written to their own `.md`
file, keeping every other field.

The same sub-tabs edit content. **Skills**: «New skill» writes a `SKILL.md` to `App_Data/skills/<name>/` (name,
description, argument hint, `user-invocable`, `disable-model-invocation` as `false`, `true` or `invocation: explicit`, and
the Markdown body, with a preview), and it is in the `/` menu and the registry on the next read, without restarting. A shipped skill is read-only; «Duplicate to edit» copies its folder to
`App_Data/skills/`, the copy wins over the shipped one (marked «customized») and «Restore original» deletes it. **Agents**:
the list includes `principal` and `creator` (origin «System»), every agent shows its system prompt, and the switches
that make no sense for them are disabled with the reason as tooltip. A library agent is edited whole (description,
profile, prompt, tools and skills from the demo's lists); a catalog or system agent gets its description, prompt and
profile in `App_Data/agent-overrides/<name>.md`, never in the shipped file, and «Restore original» removes it. A profile
set there makes that catalog agent, or the creator, run on it instead of the flow's profile. «Advanced»
lists, read-only, the coordinator's internal prompts and where to replace them. **Commands** says which ones run
deterministically and which use the `creator` agent, with a link to it.

**Powered by** the `user-invocable` and `disable-model-invocation` fields of skills and agent files and the coordinator's
`DisabledCommands`. See [Commands and skills](../../docs/guides/commands-and-skills.md#the-format) and
[Who can launch an agent](../../docs/guides/agent-coordinator.md#who-can-launch-an-agent).

### Bilingual UI

**Try** the **EN**/**ES** selector in the header: the whole page changes language on the spot, the two kits included
(their defaults are English, and `ClientApp/src/i18n/kitLabels.ts` passes each kit's own `labelsEs` in Spanish). The first visit takes
the browser's language (Spanish for any `es*`, English for anything else) and the choice is remembered in `localStorage`
(`kitsdemo.lang`). Texts already written in the Agents thread keep the language they were written in.

Every request to the server carries the language of the page in `Accept-Language`, and the server writes its own texts in
it: errors and notices, the `/demo file` answer, the descriptions of the `/` menu, the coordinator's plan confirmation and
everything the scripted model says. An Agents flow keeps the language of the message that started it. The instructions for
the models are in English, and the principal is told to always answer in the language of the user (the sub-agents write
in the language of their task), so with a real model the answers are meant to follow the language you write in,
whatever the selector says.

**Powered by** the demo's own dictionaries (`ClientApp/src/i18n/en.ts` and `es.ts`, with the same keys, checked by the
typecheck), `DemoLanguage.cs` on the server and the per-language coordinator texts of `Agents/Prompts/coordinator/en/` and
`coordinator/es/`.

## Architecture at a glance

| Part | What it does |
|---|---|
| `KitsDemoApp.cs`, `Program.cs` | The host: `AddAITaskAgent()`, the nine LLM services, the llm-config endpoints over `llm.json`, the chat, agents and files endpoints |
| `ClaudeCodeDemoDefaults.cs` | The demo's default under each `claude-code` request (`InProcessMaxResultSizeChars`) |
| `ChatEndpoints.cs`, `Attachments.cs`, `DemoReply.cs` | The Chat tab: one framework step per turn, attachments, `/demo` |
| `DemoLanguage.cs` | The language of each request, from its `Accept-Language` header (`es*` is Spanish, anything else English) |
| `Tools/` | `get_current_time`, `web_fetch` (with SSRF guard), `web_search` (Tavily or SearXNG), `create_download`; the file tools come from the `FileTools` project |
| `FileEndpoints.cs`, `Tools/Downloads.cs` | Downloadable files: store, purge and `/api/files` |
| `Agents/` | The Agents tab: sessions and background runner (`AgentFlowSessions`), event log and SSE, event translation, secret redaction, catalog (`AgentsDemoCatalog`), the scripted model (`SimulatedAgentsLlm`), who can call what (`InvocationOverrides`, `InvocationEndpoints`), user skills (`DemoSkillStore`) and agent overrides (`AgentOverrides`) |
| `Agents/Prompts/` | Every instruction for the models, as `.md` files; `workflows/*.yaml` are the plans run by name |
| `skills/` | The example skills (`SKILL.md`) |
| `templates/` | Prompt templates managed by the configuration editor |
| `ClientApp/` | React 19 + Vite client: `ChatDemo.tsx`, `AgentsDemo.tsx` (with `useAgentFlow.ts` and the `agentFlow.ts` reducer), `InvocationSettings.tsx` (the Skills, Agents and Commands sub-tabs, with `SkillsPanel.tsx`, `AgentsPanel.tsx` and `invocationParts.tsx`), `planGraph/`, `i18n/` (dictionaries, language selector and `kitLabels.ts`, which picks each kit's labels for the UI language) |

**Framework pieces it consumes** (project references in `KitsDemo.csproj`): `AITaskAgent.Extensions.Llm.AspNetCore` (the
configuration endpoints, which bring the core), `AITaskAgent.Extensions.Agents` (coordinator, commands, skills, creator,
result store), `AITaskAgent.FileTools` (the file tools), and the providers `OpenAILLmService` (OpenAI, Azure OpenAI and OpenRouter), `OllamaLlmService`,
`GeminiLlmService`, `ClaudeCodeLlmService` and `CopilotCliLlmService`. On the client, the two kits come from their sources
in `Web/chat` and `Web/llm-config` through Vite aliases (the demo builds against the repository's sources, not the npm packages); the plan graph uses `@xyflow/react`
and `@dagrejs/dagre`. The only third-party NuGet packages of the demo itself are SmartReader and ReverseMarkdown, for
`web_fetch`.

**Prompts live in files.** No instruction for the model is in the demo's code. `Agents/Prompts/` is copied to `agents/` in
the output folder and read with the framework's `FileTemplateProvider` on first use, so you can edit it there without
compiling. The `coordinator/en/` and `coordinator/es/` subfolders override, file by file, the coordinator's own texts in the
language of each flow (the plan confirmation, for instance). `KitsDemo:Agents:PromptsDirectory` points to another folder.

**Adding things:**

- **An agent:** create `Agents/Prompts/catalog/<name>.md` with `name` (lowercase, digits and single hyphens) and
  `description` in the frontmatter, the tools and skills it may use, and its instructions as the body. Restart the demo:
  the catalog is read once. See [Agent files and catalogs](../../docs/guides/agent-coordinator.md#agent-files-and-catalogs).
- **A skill:** create it in Configuration → Skills (it goes to `App_Data/skills/`, no restart), or add a folder with a
  `SKILL.md` under `skills/` (without flags it is in the `/` menu and the agents granted it load it on their own, as in Claude Code;
  `disable-model-invocation: true` for a skill only the user calls with `/name`, `invocation: explicit` for one only the
  agents it is granted to get, `user-invocable: false` to keep it out of the `/` menu) and list it in the `skills` of the
  agents that may use it.
- **A workflow:** add a YAML file to `Agents/Prompts/workflows/`, with `AgentStep`, `GroupStep` and `ParallelStep` steps as
  in `reviewed-note.yaml`. See [YAML pipelines](../../docs/guides/yaml-pipelines.md).

## Reference

The sections below are the detailed contract of the demo: tools, endpoints, events, options and limits.

<details>
<summary><strong>Chat tab: the turn, tools, web search and attachments</strong></summary>

#### The turn

`ChatEndpoints.cs` runs each turn as **one framework step** (`BaseLlmStep` + `Pipeline`) with its tool loop (at most
`KitsDemo:Chat:MaxToolIterations` iterations, 100 by default, within 1..1000; at the limit a final answer is requested).
The same setting limits the principal, the agents and the agents created in the Agents tab. The Features panel can change
it for the chat turn (empty: the server's). A chat turn also has a time limit, `KitsDemo:Chat:TurnTimeoutMinutes`
(60 by default, within 1..1440), which the panel can change too. A turn cut by it, by the user or by a failure keeps in
the conversation the tool calls that got their result, unless the goldfish memory is on. Framework events become `chat-protocol/1`: `LlmResponseEvent`
(streaming) becomes `text.delta`/`thinking.delta`, `ToolStartedEvent`/`ToolCompletedEvent` become
`tool.started`/`tool.completed` (with input, output, time and error). The step streams unless the profile or provider says
`UseStreaming=false`.

With `claude-code` in its default `ToolMode` (`Native`) the server detects that the framework tools would not reach the
model, sends a `notice` (`tools.unsupported`) and does not send them. Set `ToolMode` to `InProcess` or `Tags` to use the
tools with Claude Code; with OpenAI, Gemini, Ollama and the rest they work as they are.

The switches of the panel are saved in `localStorage`. What the server cares about travels in the turn's
`MessageRequest.options` and the server honours it; the rest are props of the kit:

| Switch | What it does | Where |
|---|---|---|
| Tools (one by one) | The server offers the model only those checked: `options.tools = ["get_current_time", ...]` | server |
| Tool iterations | Number field, empty by default with the server's limit as placeholder (`maxToolIterations` of `GET /api/chat/models`); travels as `options.maxToolIterations` and the server keeps it within 1..1000 | both |
| Time limit (min) | Number field, empty by default with the server's limit as placeholder (`turnTimeoutMinutes` of `GET /api/chat/models`); travels as `options.turnTimeoutMinutes` and the server keeps it within 1..1440 | both |
| Feedback level, tool calls, inspector, reasoning | `feedbackLevel`, `showToolCalls`, `toolInspector`, `showThinking` of `ChatView` (with a level chosen, the three switches are disabled: an explicit filter would win over the level) | client |
| Attachments | Clip button of the message box («Attach files», the `attachments` of `ChatView`): uploads to `POST .../attachments`; the turn carries `options.attachments = [ids]` | both |
| Model picker | Drop-down in the `toolbar` with the profiles and the `Models` of each provider; travels as `options.profile` (`options.role` accepted as alias) or `options.modelRef = { profileId, modelId }` (the same shape `turn.start` returns) | both |
| Reasoning picker | Drop-down next to the model one with the levels of the option that the service of the chosen profile or provider marks with `x-reasoning` (`GET /api/chat/models` returns per profile and provider `reasoning = { key, levels, closed, value }`, with the effective value); travels as `options.reasoning` and the server sets it in that key for that turn only, without touching the configuration | both |
| Markdown, Mermaid, code highlighting | On by default with `loadRichMarkdown()` of `@jlrozano/aitaskagent-chat/rich`; Markdown off replaces the `text` renderer with plain text. Mermaid uses the kit's viewer (react-super-mermaid); the Mermaid toolbar, theme, background and transparent-PNG switches set `mermaidViewer.toolbar`, `defaultTheme`, `defaultPattern` and `exportOptions.transparent` (the viewer's choice is kept in `kitsdemo.mermaidTheme`, `.pattern` and `.png`); «Format JSON» and «Max code height» set `prettyJson` and `codeMaxHeight` | client |
| Custom labels, custom empty state | `labels` and `emptyState` | client |

#### Tools (`Tools/`)

| Tool | What it does |
|---|---|
| `get_current_time` | Local and UTC time of the server. |
| `web_fetch(url)` | Downloads an http(s) page and returns its main content as **Markdown**: [SmartReader](https://github.com/Strumenta/SmartReader) 0.12.0 (port of Mozilla Readability, Apache-2.0) picks the article and [ReverseMarkdown](https://github.com/mysticmind/reversemarkdown-net) 6.4.1 (MIT) converts it; with no article, the whole page goes through ReverseMarkdown without scripts or styles. At most 1 MB downloaded, 15 s, and `KitsDemo:WebFetch:MaxChars` characters returned (12 000 by default); when it cuts, it says so at the end: `[Truncated: showing the first N of M characters.]` (`M+` if the download also stopped at 1 MB). |
| `web_search(query)` | Offered only when a search engine is configured (see below). |
| `create_download(name, content)` | Saves a text as a downloadable file of the session and returns only JSON: `{"fileId","name","size","url"}` (`url` = `/api/files/{fileId}/{name}`). See *Downloadable files*. |
| `view_file`, `write_to_file`, `replace_file_content`, `multi_replace_file_content`, `list_dir`, `find_by_name`, `grep_search`, `view_file_outline`, `view_code_item` | The file tools of `AITaskAgent.FileTools`, confined to one folder. See *File tools*. |

**File tools**: `services.AddFileTools(folder)` registers them and the chat's catalog offers them. The folder is
`App_Data/workspace` under the data folder (`KitsDemo:FileTools:Directory`, relative to the data folder or absolute);
relative paths resolve against it and a path outside it is refused, so `llm.json` stays out of reach with the default
folder. They start unchecked in the Chat tab because they read and write on the server's disk. The shipped agents do
not have them; an agent that lists them in its `tools:`, or one created with them, does. The root is one per process
(`FileToolsConfiguration` is static): every session and agent shares the folder.

**Whole files.** Here `view_file` reads a whole file in one call: `KitsDemo:FileTools:MaxViewLines` (lines per call) and
`KitsDemo:FileTools:MaxLineChars` (characters per line) are 0, no limit, by default; the package's own are 800 and 2000.
`KitsDemo:FileTools:MaxSearchLineChars`, the characters of each line `grep_search` shows, is 0 too (the package's is 300).
`view_file` also reads several files in one call (`AbsolutePaths`, a `.pas` and its `.dfm`, for instance).
So that the files already read stay in the requests of the turn, the demo turns the framework's
sliding window off (`AITaskAgent:Conversation:UseSlidingWindow`, `true` in the framework, with 8192 tokens) unless the
configuration sets it: past the model's context the provider answers with an error. With `claude-code` in `ToolMode` `InProcess`, Claude Code on its own
does not show the model a tool result over about 50 000 characters (it saves it to a file, which the model cannot open
here), so the demo sets the provider option `InProcessMaxResultSizeChars` to 500 000, the most Claude Code allows, on each
request that does not carry it; `llm.json` is not edited. A value in the provider or the profile wins, and
`KitsDemo:ClaudeCode:MaxResultSizeChars` changes the demo's default (0: leave Claude Code's limit). A result over 500 000
characters, the files of one `view_file` call together, still does not arrive: see
[File tools](../../docs/guides/file-tools.md#other-settings).

**`web_fetch` SSRF guard**: http(s) only, no credentials in the URL; it rejects loopback, private networks (10/8, 172.16/12,
192.168/16, 100.64/10), link-local (169.254/16, cloud metadata included), multicast, reserved ranges and their IPv6
equivalents, and the names `localhost`/`.local`/`.internal`. The check runs on the URL and again on the address the socket
connects to (against DNS rebinding); redirects are followed by hand (at most 5) and each hop is validated. No proxy
(`UseProxy=false`): behind a mandatory corporate proxy `web_fetch` cannot get out. `web_search` has no such block: it talks
to the engine set in the server's configuration, not to URLs from the model.

#### Web search configuration

`web_search` is a pluggable provider (`ISearchProvider`), chosen in `SearchProviderFactory`:

1. **Tavily** when there is a key: environment variable `TAVILY_API_KEY` or `KitsDemo:Search:TavilyApiKey`. Free plan: 1000
   credits a month, with a key (https://tavily.com).
2. **SearXNG** when `KitsDemo:Search:SearxngUrl` is set: self-hosted, no key, JSON API (`GET /search?q=...&format=json`;
   the instance needs `json` in `search.formats` of its `settings.yml`). **By default it points to
   `http://127.0.0.1:8888`** (`appsettings.json`).
3. With neither (empty both keys), the tool **is not offered** to the model and its switch is disabled.

`KitsDemo:Search:Provider` (`tavily` | `searxng`) forces one. For another engine, implement `ISearchProvider` and change the
factory. With the default SearXNG URL and the instance stopped, `web_search` is offered but fails when called (the model
gets the error).

#### Attachments

`POST /api/chat/sessions/{id}/attachments` (multipart, field `file`; `DELETE .../{attachmentId}` removes it). Limits: 10 MB
per file, 5 pending per session, types by extension: **images** (png, jpg, webp, gif) and **PDF** travel as the framework's
`MessageAttachment` in that turn only (`OnConversationCreated`; see [Attachments](../../docs/guides/attachments.md), also for
which providers accept images or PDF); **text files** (txt, md, csv, json, yaml, code…, UTF-8, up to 100 000 characters)
are pasted into the message. All in memory: lost on restart. Attachments are not kept in the history of later turns. The
kit does not model attachments in `send`, so the user bubble does not show them; the server emits a `notice` with the
names and `turn.start.attachments` with their count.

#### Chat endpoints

`GET /api/chat/models`, `GET /api/chat/tools`, and under `/api/chat/sessions/{id}`: `POST /messages` (the turn, as a
`chat-protocol/1` SSE stream), `POST /cancel`, `POST /attachments`, `DELETE /attachments/{attachmentId}`. The configuration
editor's endpoints are mounted by `MapLlmConfigEndpoints()` under `/api/llm-config`.

</details>

<details>
<summary><strong>Downloadable files</strong></summary>

`create_download` is available to the chat (switch), the principal (`tools:` of `principal.md`) and every sub-agent (common
tool, `SharedToolNames`). The session comes from the context: the `DownloadStore.SessionMetadataKey` key of `Metadata` (the
chat sets `chat:{sessionId}`) or, without it, the agents' conversation key (the `sid` of the Agents tab); with no session
the tool fails. The file is saved as `{id}.bin` (id = 16 random bytes in hex), always created new, in UTF-8 without BOM;
the index (session, name, size, dates) lives in memory, so a restart forgets the files and the purge later deletes what is
left on disk untouched for the retention period. The name is sanitized: no folder (`/` or `\`), no control characters or
`<>:"|?*`, no spaces or dots at the ends, `_` in front of a reserved Windows name (`CON`, `con.txt`, `COM1`…), cut keeping
the extension, and `fichero.txt` if nothing is left.

| Endpoint | Response |
|---|---|
| `GET /api/files?sid=X` | `200 { files: [ { id, name, size, createdAt, url } ] }`, newest first; `400` without a valid `sid` |
| `GET /api/files/{id}/{name}?sid=X` | The file, always as an attachment: `Content-Disposition: attachment` (with UTF-8 `filename*`), `Content-Type: application/octet-stream`, `X-Content-Type-Options: nosniff`, `Cache-Control: no-store`, `Content-Security-Policy: sandbox`. `404` if the id does not exist, belongs to another session, the name does not match or `sid` is missing. Renews the retention |
| `DELETE /api/files/{id}?sid=X` | `204` or `404` |
| `DELETE /api/files?sid=X` | `200 { deleted: n }` (the client calls it on «New session»); `400` without a valid `sid` |

`sid` = `^(chat:)?[A-Za-z0-9._-]{1,80}$`. Configuration (`KitsDemo:Downloads`): `Directory` (relative to the data folder;
`%TEMP%/KitsDemo/downloads` by default), `MaxBytes` (5 MiB, in UTF-8 bytes), `MaxNameLength` (100), `MaxFilesPerSession`
(50), `RetentionMinutes` (1440, sliding, from creation or the last download) and `SweepMinutes` (60: the purge runs at
start-up and then every interval). In the chat, after the `tool.completed` of a successful `create_download` comes a
`notice` with `code: "kd.file"` and the tool's JSON in `message`; `/demo file` really creates a sample `demo.md` without a
model (any `/demo` whose text contains `file` or `fichero`). In simulated mode, «give me a file…» or «download it» (the
latter with the principal's last answer as content) make the principal call `create_download` and answer with the link.

In the client, each file has a card in the thread (name, size and a download button; «no longer available» if it was
deleted) and the file list of the side panel, with its bin, in both tabs. Every link to `/api/files/` carries the tab's
`sid` (`chat:{sessionId}` in the chat): a link the model writes in its text gets it when clicked (also with the middle
button or the context menu). «New session» (Agents) and «New conversation» (Chat) delete the files of the session left
behind.

</details>

<details>
<summary><strong>Agents tab: how it works</strong></summary>

A demo of the coordinator with sub-agents ([agent coordinator guide](../../docs/guides/agent-coordinator.md)) with the flow
**in the background**: every POST returns 200 at once and everything that happens arrives through **one separate, long SSE
per session**. A principal coordinates three sub-agents: `researcher` (with `web_fetch` and, with a search engine
configured, `web_search`), `writer` (with the skills `excalidraw-diagrams` and `redaccion-concisa`; asks the user the tone
with `ask_user`) and `reviewer` (with `redaccion-concisa`; asks the coordinator with `ask_coordinator`). `get_current_time`
and `create_download` are shared (`SharedTools`): every sub-agent has them, created ones included; the principal has
`create_download` from its own file and never `get_current_time`. The principal coordinates and integrates: it delegates
what is specialised or long and does the synthesis and final assembly itself, or presents an agent's deliverable as it is
with `present_result`. It can also ask the user, with the `ask_user` the coordinator adds to it.

Between the thread and the message box, the kit's `activity` strip shows one line per live sub-agent of the last flow
(running or at rest): working, queued, waiting for the coordinator or waiting for your answer (highlighted, with the
question as detail), with its timer, which stands still at rest. Those that finish, fail or are cancelled leave the strip;
with none, it takes no space. The «Active subagents above the message box» switch (View group of the panel, on by
default, kept in `localStorage`) hides it; it does not travel to the server.

Every live card of the process panel has **Stop**: it asks for confirmation in the card itself and calls
`POST .../processes/{processId}/cancel`; the card stays in «Stopping…» until its `agent.completed` arrives. The `activity`
strip has no button: the kit's `ActivityItem` has no room for actions. **New session** cancels the running flow or discards
the one at rest and opens another session **in that tab only**: each tab's `sid` lives in `sessionStorage`; `localStorage`
keeps the last one, which is what a new tab opens, and `?sid=<id>` opens that session in the tab without changing the
others' (on «New session» the parameter leaves the URL).

**Simulated phrases.** The scripted principal decides what to do from phrases in your message. It recognises each one in
English and in Spanish, whatever the language of the UI, and ignores case and accents (`ask me`, `ask me while` and `redo`
count only as whole words); everything it writes back, questions and options included, is in the language of the UI.
Without any of them, a request launches `researcher` and `writer` in parallel.

| Phrase | Also in Spanish | What the scripted principal does |
|---|---|---|
| `review` | `revis…` (`revisa`, `revísala`) | Adds `reviewer` to the launch |
| `pros and cons` | `pros y contras` | Proposes a plan with `run_plan` (see *Plans*) |
| `Change…` (on its own, after a proposed plan) | `Cambiar…` | Asks what to change; any other answer gets the plan proposed again with that change |
| `ask me` | `pregúntame` | Asks the format before launching anything (see below) |
| `ask me while` | `pregúntame mientras` | Launches the agents and asks about the audience (see below) |
| `redo` | `rehaz…` (`rehazlo`) | A report on what earlier flows produced, with `inputs` and `present_result` |
| `give me a file` | `dame un fichero` | Calls `create_download` with a sample note and answers with the link |
| `download it` | `descárgalo` | Calls `create_download` with its last answer as content |
| `create an agent` | `crea un agente` | Asks the agent creator for a new agent of the conversation |
| `use the agent X to …` (or `for …`) | `usa el agente X para …` | Launches X with `launch_agent` |
| `stop` / `cancel` (`the`) X, at the start | `para` / `detén` / `cancela` (`al` \| `a la` \| `el`) X | Stops X with `cancel_agent` (see below) |

Two of them, in the message that starts a flow, make the principal ask you with the coordinator's `ask_user`:

- **`ask me`** (not followed by `while`), e.g. `Prepare a note on solar energy, but ask me the format first`: the principal
  asks at once «What format do you prefer for the result?» with three options and launches no agent. The flow **does not
  end**: it waits for that answer only. The next message is the answer (`delivery: posted`): it wakes the principal in
  that same flow, which follows the usual script on the original request, and the agents' tasks carry the choice.
- **`ask me while`**, e.g. `Prepare a note on solar energy and ask me while you work if you need anything`: launches the
  agents and, in that same activation, asks «Who is it aimed at?» with two options. The answer is sent as a normal message
  with the flow alive (`delivery: posted`) and the principal acknowledges it. The writer's question about the tone goes its
  own way (`/answers`).

The message after a principal's question is always taken as its answer, so the phrases do not count in it. Also when the
flow that asked was cancelled: then the answer starts a new flow (`delivery: started`) on the original request.

**Stopping a sub-agent is asked of the coordinator**, in natural language: «stop the writer», «cancel the research», «stop
the reviewer». The principal has the `cancel_agent` tool (by `processId`, or by agent name if it has a single live
process, with an optional reason) and its prompt tells it to use it when the user asks to stop an agent. It is the same
cancellation as `/cancel`: the work done is kept and the process's `agent.completed` arrives with `status: "cancelled"` and
the reason in `error` («cancelled by the coordinator: …»). If the agent has no live process, has finished or has several,
the principal says so (with several, it asks which). It only sees the processes of its flow and cannot stop those a user
command launched (`/create-agent`). In simulated mode a message that **starts** with «stop / cancel (the) X» (or «para /
detén / cancela (al | a la | el) X») is a stop order: X is the agent's name or «research», «writing», «review» (or
«investigación», «redactor», «revisión»…); a word that names no agent only counts after «agent» («stop the agent foo»), so
«Stop by tomorrow…» is still a request. As the first message of a flow it finds nothing to stop (each flow has its own
processes) and launches no agent.

**With a real model**: untick simulated mode and pick a profile. The principal and the sub-agents use that profile
(provider, model and inference; each agent keeps its own instructions). The coordinator works with framework tools: with
`claude-code` it needs `ToolMode` `InProcess` or `Tags`; otherwise the server refuses to start with a 409 that explains it.
A real flow makes several model calls per agent.

#### Plans: `run_plan`

When steps depend on each other (research, write with the research, review), the principal **plans** instead of launching
everything at once: its prompt (`catalog/principal.md`) asks it to research in parallel what is independent (pros and cons
at the same time), consolidate and write with all of it and review at the end, with `run_plan` (see «Plans and workflows»
in the guide). `run_plan` is a tool of the principal (`AgentToolNames.RunPlan`), not a command, skill or agent. The
coordinator runs the plan with the framework's engine and passes each step only the results of the step before it. A plan
has only `AgentStep` (an agent and its task), `GroupStep` (steps in sequence) and `ParallelStep` (branches at the same
time), at most 8 levels of nesting and 60 steps. A one-step job, or steps nobody uses afterwards, is launched directly as
usual.

- **Confirmation.** A plan of more than one agent step is proposed first with the coordinator's `ask_user`: the usual
  question card, one line per step and the options **Run** and **Change…**. The demo's wording is in
  `Agents/Prompts/coordinator/en/` and `coordinator/es/` (`plan-confirm-question.md`, `plan-outline-parallel.md`,
  `plan-option-run.md`, `plan-option-change.md`), which replace the package's in the language of the flow, so in Spanish
  the options are «Ejecutar» and «Cambiar…». «Run» starts the plan without waking the principal; any other
  answer reaches it as the answer to its question, with a note that the plan was not approved, and it proposes another.
  `principal.question` also carries `plan` (the plan tree) and `GET .../state` returns it in `principalQuestion.plan`.
- **Events.** The plan is a process (`p-N`, agent `plan`) and each agent step another (`p-N.M`): `agent.started` carries
  `planId` and `planStep`, and `plan.started` (`processId`, `title`, `workflow`, `confirmed`, `plan` with `processId`, `title`
  and `root`, the step tree with the `processId` of each agent step) arrives after the plan's `agent.started`. The end of the
  plan is its `agent.completed`.
- **View.** The thread shows a plan card with its steps numbered as in the question (1a, 1b, 2…) and the state of each
  process, and the panel groups the step processes under the plan's (Stop on the plan stops them all). Each step shows the
  task the plan gives it, not the one the coordinator composes with the `brief`.
- **Plan graph.** The plan card also holds, foldable, the plan graph with the look of the designer's canvas: each agent
  step is a box (agent, `processId` and state), sequences and parallel blocks are frames around their children, and arrows
  mark the order. The state of each node (pending, queued, running, waiting for an answer, completed, failed, cancelled;
  «did not run» if the plan ended without reaching it) comes live from the events of its `p-N.M` processes, and a block's from
  its children. It is unfolded while the plan runs (a plan drawn already finished starts folded). Clicking a step (or Enter
  on it) unfolds the panel, scrolls to its process and highlights it. The confirmation card shows the same graph, all
  pending, before «Run» (from the `plan` of `principal.question`, or `principalQuestion.plan` of `GET .../state` after a
  reload). A YAML workflow is drawn the same way. It follows the system's light or dark theme. It is a minimal copy of
  `Samples/WorkflowDesignerWeb/ClientApp/src/features/canvas` (`ClientApp/src/planGraph/`), with `@xyflow/react` 12.12.0 and
  `@dagrejs/dagre` 3.1.1, loaded on demand (`React.lazy`): its chunk is downloaded the first time there is a plan to draw.
- **Workflows.** `Agents/Prompts/workflows/*.yaml` is copied to `agents/workflows/` in the output and is the coordinator's
  `WorkflowsDirectory`: plans written in advance that the principal runs by name (`run_plan` with `workflow`), with the
  same three step types and limits; a file that does not parse or uses another step type is left out with a warning.
  `reviewed-note.yaml` ships with the demo (write a note and review it).

In simulated mode, with «Change…» the principal asks what to change; with any other text it proposes the plan again with
that change.

#### Results across flows: `inputs` and `present_result`

Processes belong to the **conversation**, not to the flow: the demo uses the `sid` as conversation key and registers a
`FileAgentResultStore` in `App_Data/agent-results` (`KitsDemo:Agents:ResultsDirectory`, relative to the data folder; ignored
by git), one JSON per process in a folder per conversation. That is why ids continue from one flow to the next (the second
flow of a session starts at `p-3` if the first used `p-1` and `p-2`), and the principal sees in `list_agents` the finished
processes of earlier flows (`earlierProcesses`): it reads them, passes them to another agent with `inputs` or presents them
with `present_result`, but cannot write to them or cancel them.

- **`inputs`** in `agent_<name>` and `launch_agent`: ids of finished processes whose result the coordinator appends to the
  task, as it is, with a header per process. If they exceed `MaxInputCharacters` (60 000) the launch is refused with the
  size of each; nothing is truncated. `agent.started` carries `inputs`.
- **`present_result(processId, intro?)`** publishes the result as the principal's answer, without the model rewriting it,
  and closes its turn. It reaches the client as the text (`text.delta`) of that principal activation, with its full
  Markdown; an Excalidraw scene in it (a ` ```excalidraw ` block) is drawn by the chat kit.

**Expiry.** The store's purge deletes a conversation after `SessionIdleMinutes` (1440) without activity, the same period
after which the session is retired; when a session is retired the demo also deletes its results at that moment. A new flow
of a live session always finds the earlier ones.

#### Agent files

The agents of this tab are agent files of the package, in the format of
[Agent files and catalogs](../../docs/guides/agent-coordinator.md#agent-files-and-catalogs). They live in
`Agents/Prompts/catalog/`, copied to `agents/catalog/` in the output: `principal.md` (`mode: primary`), `researcher.md`,
`writer.md` and `reviewer.md` (`mode: subagent`) and `creator.md`, the agent creator. Each file has a frontmatter (`name`,
`description`, `mode` and the `tools` and `skills` it may use) and the system prompt as its body.

`AgentsDemoCatalog` reads the folder with `AgentCatalog.LoadDirectory` on first use and keeps that catalog while the process
lives, so a change in a file needs a restart. `creator` is left out of the catalog the principal sees (`Without`) and runs
as the coordinator's `CreatorAgent`. Every agent runs on the flow's profile (the chosen profile or the scripted model)
through `AgentResolution.ProfileFor`, except a catalog agent or `creator` whose override (Configuration → Agents) names a
profile: that one runs on it when it exists and can call tools, and on the flow's profile otherwise; the principal always
runs on the flow's. With the scripted model every agent runs on it. A tool or skill the demo does not offer (`web_search` without a search engine, a skill
without a skill registry) is removed from the agent; it does not invalidate it.

#### Prompts

`principal-creation.md` (added when agent creation is on) and `agent-tool-limit.md` (the notice when an agent runs out of
tool calls) are `.md` files of `Agents/Prompts/`, copied to the output under `agents/` with the agent files. They are read
with the framework's `FileTemplateProvider`, once, on first use, and can be changed in the output folder without compiling;
if one is missing, the error names it. In the `coordinator/en/` and `coordinator/es/` subfolders, each `.md` replaces, in the
language of the flow, the coordinator's text of the same name (wake-up message headers, the `inputs` block, the creator's instructions…), which are framework templates with
`{{ name }}` syntax rendered with a typed model (see «Prompt templates» in the guide); without it, the package's are used.
The source folder is `Agents/Prompts` and not `agents/` because on a case-insensitive file system it would be the code
folder `Agents`.

#### Commands, skills and agent creation

A message that starts with `/` does not go to the principal: the coordinator routes it. Typing `/` opens the kit's menu
(`slashEntries`, see `Web/chat/README.md`) with what the flow accepts, which the client asks of `GET /api/agents/slash`:

- **Commands** of the package: `/help`, `/agents` (the agents of the catalog, of this conversation and of the library; the
  creator appears in the catalog), `/create-agent <what it must do>`, `/save-agent <name>` (moves a conversation agent to
  the library) and `/delete-agent <name>`. A command does not wake the principal: the reply arrives as a notice in the
  thread. Nor does it answer the principal's open question: only a normal message or a skill does. `/cancel p-N` stops a
  process, like the Stop button. The client draws each result **by its code** (`command.completed`: `code`, `args`, `data`):
  `/help` and `/agents` from `data`, the rest with a sentence per code; the package's `message` is shown only for a code the
  client does not know.
- **Example skills**, in `skills/` (`SKILL.md` folders, copied to the output): both are visible to the model: the agents
  that list them (`writer` both, `reviewer` `redaccion-concisa`) see them in their index and load them with `load_skill`
  when useful; the principal lists none (`principal.md`), so it only gets a skill the user calls. `excalidraw-diagrams` has no
  `disable-model-invocation` (the default, `false`) and `redaccion-concisa` writes `disable-model-invocation: false`
  explicitly. `/skill <arguments>` sends the arguments to the principal as your message, with the skill in its system
  prompt for that activation only (without arguments, a short note that you called the skill); like a normal message, it
  answers the principal's open question. `/excalidraw-diagrams <what to draw>` makes the scripted principal answer with an
  Excalidraw scene. The activation arrives as `skill.activated` and the client draws it as a note.
- **Agents**: `/name <task>` launches that agent with the task, without the principal. It works for those of the catalog
  (`/researcher …`, `/writer …`; not the creator, whose entry is `/create-agent`) and for created ones, from the conversation
  or the library. It is a normal process: it shows in the strip and the panel with «by /name», its result goes to the
  result store and, when it ends, it wakes the principal, which presents or integrates it as with those it launches itself
  (it gets a note that you launched it). The command ends as soon as the process starts (`command.completed` with
  `code: "agent.launched"`, `args.name`, `args.processId` and `processId`). Without a task, `/name` gives `command.usage`.
  The `/` menu marks them as **agent** with the usage `/name <task>`; `GET /api/agents/slash` lists those of the catalog and,
  with creation on, those of the library and, with `sid`, those of that conversation, and the client asks again when the
  session's agents change. `/help` lists them too.
- **Precedence**: if a name is at the same time a command, a skill and an agent, the command wins; between skill and agent,
  the skill. The principal can still launch the agent by its name.
- A `/name` you may not call (switched off in the Configuration tab, see below) is refused: `command.completed` with
  `status: "failed"`, `code: "command.notUserInvocable"` and `args.name` and `args.kind` (`command`, `skill` or `agent`);
  nothing runs. The menu, `/help` and `GET /api/agents/slash` leave such entries out.
- A `/name` that does not exist does not reach the model or answer the principal's question: `command.unknown` carries the
  code, the valid entries and, if there is a similar name, `args.suggestion`; the client shows it with the list.

**Agent creation.** With creation on (default; «Agent creation» switch of the panel, flow option `creation`), the catalog
has the **creator** and the principal gets `launch_agent` to launch created agents by name. Agents are created in two ways:
you with `/create-agent …`, which starts the creator as your process (shown with «by /create-agent») and saves the agent in
the **library**; or the principal, when you ask «create an agent that …», which leaves it in the **conversation** (this session
only; `/save-agent` moves it to the library). The creator can give the agent the configured profiles (`profile`; in
simulated mode only the scripted one), the demo's tools (`get_current_time`, `web_fetch`, `web_search`) and the two skills;
a granted skill reaches it as automatic, even one whose file says `invocation: explicit` (one with `disable-model-invocation: true` cannot be granted). Each creation emits `agent.created` and the thread shows a card with
model, tools, skills, prompt and what you asked for that could not be granted. A `/create-agent` can create several agents
(a team): the command's notice shows a card per agent and `command.completed` lists them all (`args.name` is the first,
`args.names` all of them separated by «, », `args.count` how many, and `data` the list). The side section of created agents
lists those of the conversation and those of the library (`createdAgents` of `GET .../state`).

In simulated mode the script recognises: `/create-agent` or «create an agent that …» with «diagram», «chart», «draw» or
«sketch» (creates `excalidraw-artist` with the Excalidraw skill), with «research», «search» or «web» (`web-researcher`, with
the three tools) or with «write» or «text» (`copywriter`, with `redaccion-concisa`); otherwise a generic `agent-…`. The
Spanish words work too («diagrama», «dibuja», «esquema»; «investiga», «busca»; «redacta», «escribe»), and in a Spanish UI
the agents are named `dibujante-excalidraw`, `investigador-web`, `redactor` and `agente-…`. If it asks for several («create
two agents: a notice writer and a web researcher», «a team of …»), it creates one per part (separated by commas,
semicolons, «and» or «y»), up to six. If the request asks for e-mail, a database or images, the card marks it as not
granted. «use the agent X to …» makes the principal launch it with `launch_agent`. If the name exists, the creator tries
`-2`, `-3`…

The library is a folder of files, `App_Data/agent-library` under the data folder (`KitsDemo:DataDir`, or the content root),
ignored by git. Configuration (`KitsDemo:Agents`): `SkillsDirectory` (`skills`, relative to the output), `Creation:Enabled`
(`true`; with `false` no flow creates agents, whatever its option), `Creation:LibraryDirectory` (`App_Data/agent-library`),
`UserSkillsDirectory` (`App_Data/skills`) and `AgentOverridesDirectory` (`App_Data/agent-overrides`), the last three relative
to the data folder.

**Who can call what (Configuration → Skills, Agents, Commands).** The sub-tabs read and change the two flags of each skill
and agent and switch commands on and off. The built-in items (the skills of `skills/`, the catalog agents, the
coordinator's commands and the host's) keep their files: what changes goes to one JSON file, `App_Data/invocation-overrides.json`
under the data folder (`KitsDemo:InvocationOverridesFile`), laid over the skills on every read of the registry and over
the catalog agents and the commands (as `DisabledCommands`) every time a flow's coordinator is built, so the next flow and
the `/` menu see it. A file that cannot be read is logged and treated as empty. The agents of the library have no override:
a change rewrites their `.md` through the library, keeping every other field, and only they can also change their
description (required, at most 1000 characters) and profile (one of the configuration; it replaces a provider and model of
their own). «Model can use it» is on for a skill unless the effective `disable-model-invocation` is `true`: turning it off
writes `true`, turning it on goes back to what the file says, so a skill without the field (`excalidraw-diagrams`) is
listed again to the agents granted it.

**User skills.** `DemoSkillStore` is the demo's `ISkillRegistry`: it reads `skills/` (shipped) and `App_Data/skills/`
(the user's, `KitsDemo:Agents:UserSkillsDirectory`) and reloads both when a `SKILL.md` appears, disappears or changes size
or date, so a skill created, edited or deleted from the tab or by hand is seen on the next read. On a name collision the
user's copy wins; `/api/agents/slash`, `load_skill` and the agents' grants see that one. A user skill has no override: its
switches are written to its file (turning «Model can use it» back on writes `disable-model-invocation: false`, and the editor's «invocation: explicit»
choice writes that field of the first format, the only way to keep a skill out of the principal's index while agents can
still be granted it). Every write builds
the file, parses it with the framework's `SkillDefinition.Parse` before touching the disk and replaces it atomically (temporary
file, then move); other frontmatter keys of the file are kept, and a rename moves the folder with its resources.

**Agent overrides.** A catalog agent, `principal` or `creator` keeps its shipped file; its description, system prompt and
profile go to `App_Data/agent-overrides/<name>.md` (`KitsDemo:Agents:AgentOverridesDirectory`), an agent file validated with
`AgentSpecification.ParseMarkdown`, laid over the shipped one every time a flow is built. An override equal to the shipped
agent is deleted instead of written, and one that no longer parses is logged and ignored. The principal's profile is the
flow's and cannot be pinned; the system agents have no switches (the principal is not called by name and `creator` runs
only to create agents, for `/create-agent` or when the principal asks for one). The prompts the host adds after an agent's own (`principal-creation` for the principal when
creation is on, the coordinator's `creator` template for `creator`) are shown but not edited here.

| Method and route | Body | Response |
|---|---|---|
| `GET /api/invocation` | — | `{ skills, agents, commands, profiles, tools }`, descriptions in the request's language. Skills and agents carry `name`, `description`, `userInvocable`, `modelInvocable`, `defaults` (what their file says; `null` for a library agent) and `overridden`; skills add `usage`, `origin` (`builtin` \| `user`), `customized` (a user skill hiding a shipped one) and `editable`; agents add `origin` (`system` \| `catalog` \| `library`), `role`, `profile`, `model`, `editable`, `contentOverridden`, `flagsApplicable` and `profileEditable`; commands carry `name`, `description`, `usage`, `runs` (`deterministic` \| `agent` \| `host`), `agent` (`creator` when it runs one), `enabled`, `defaults` and `overridden`; `profiles` and `tools` are what an agent may name |
| `PUT /api/invocation/{section}/{name}` | `{ userInvocable?, modelInvocable?, enabled?, description?, profile?, systemPrompt?, tools?, skills? }` (`section` = `skills`, `agents` or `commands`) | The item as `GET` lists it. For a user skill the switches are written to its file; for a catalog or system agent `description`, `systemPrompt` and `profile` go to its override; a library agent takes everything. `400 request.invalid`, `400 invocation.notEditable` (content of a skill or command, `tools`/`skills` of a non-library agent), `400 invocation.flagsNotApplicable` (switches of a system agent), `400 invocation.profileNotEditable` (the principal), `400 invocation.descriptionInvalid`, `400 invocation.promptInvalid` (empty or over 64 K characters), `400 invocation.profileUnknown`, `400 invocation.toolUnknown`, `400 invocation.skillNotGrantable`, `400 invocation.invalid` (the agent file does not parse), `413 request.tooLarge` (body over 512 KB), `404 invocation.notFound` |
| `DELETE /api/invocation/{section}/{name}` | — | Restores a built-in item's switches and returns it. `400 invocation.notRestorable` for a library agent, `400 invocation.flagsNotApplicable` for a system agent, `404 invocation.notFound` |
| `GET /api/invocation/skills/{name}` | — | The item plus `file` (`name`, `description`, `argumentHint`, `userInvocable`, `disableModelInvocation`, `body`), `resources` (the other files of its folder, read-only), `warnings` of the parser and `original` (the shipped file a customized skill hides) |
| `POST /api/invocation/skills` | `{ name, description, argumentHint?, userInvocable?, disableModelInvocation?, body }` | `201` with the detail. `400 skills.invalid` (name outside lowercase letters, digits and single hyphens, up to 64; missing description; a file the parser refuses), `409 skills.exists`, `413 skills.tooLarge` (`SKILL.md` over 256 KB) |
| `PUT /api/invocation/skills/{name}/content` | same as `POST` | The detail; a different `name` renames the folder. `400 skills.notEditable` for a shipped skill, `404`, `409`, `413` as above, `500 skills.io` (the folder could not be written) |
| `DELETE /api/invocation/skills/{name}/content` | — | `{ deleted, item }`: deletes the user's folder; `item` is the shipped skill it was hiding, if any (that is «Restore original»). `400 skills.notEditable` for a shipped skill |
| `POST /api/invocation/skills/{name}/duplicate` | — | `201` with the copy's detail: the shipped folder (up to 200 files, 4 MB) copied to the user folder with the switches in effect. `409 skills.exists` if it is already customized |
| `GET /api/invocation/agents/{name}` | — | The item plus `systemPrompt`, `tools`, `skills`, `mode`, `original` (`description`, `systemPrompt`, `profile` of the shipped file when there is an override) and `addedPrompts` |
| `DELETE /api/invocation/agents/{name}/content` | — | Deletes the override of a catalog or system agent and returns it as shipped. `404 invocation.notFound` otherwise |
| `GET /api/invocation/prompts` | — | `{ directory, problem, items }`: the coordinator's templates in the request's language (`source` `demo` when `agents/coordinator/<language>/` replaces it, `framework` otherwise) and the host's (`principal-creation`, `agent-tool-limit`), with their text; `directory` is where they are replaced |

Errors are `{ code, message }`, the message in the request's language.

</details>

<details>
<summary><strong>Agents tab: endpoints, options and SSE events</strong></summary>

A **session** (`sid`, generated by the client) is a conversation; a **flow** is one run of the coordinator (`flowId` = the
run's `CorrelationId`). A message with the session idle starts a flow; with a flow running it goes to the principal; with a
flow at rest it resumes it. The principal's conversation is kept across the session's flows. All in memory.

| Method and route (`/api/agents`) | Body | Response |
|---|---|---|
| `GET /catalog` | — | Agents of the catalog, option defaults and `creationAvailable` (`Creation:Enabled`) |
| `GET /slash?creation=true\|false&sid=…` | — | `{ creation, entries }`: commands, skills and agents of a flow started now with that option (`true` if omitted), each with `kind` (`command` \| `skill` \| `agent`), `name`, `description`, `usage` and `group` (for agents, `catalog`, `library` or `conversation`; otherwise `null`); only what the user can call. Agents are those of the catalog and, with creation, those of the library and of the conversation `sid` (optional); a command or skill of the same name hides them. Another `creation` value or an invalid `sid` give `400 request.invalid` |
| `POST /sessions/{sid}/messages` | `{ text, options? }` | `200 { flowId, delivery: "started" \| "posted" \| "resumed" }` without waiting for the model (`resumed`: there was a flow at rest and this message resumes it, with the same `flowId`); if the principal had an open question, this message answers it. Errors `{ code, message }` before starting anything: `request.invalid`, `agents.profileUnknown` (400); `agents.notConfigured`, `agents.configInvalid`, `agents.toolsUnsupported`, `flow.closing` (409) |
| `POST /sessions/{sid}/answers` | `{ processId, questionId, text }` | `200 { accepted: true }`; with the flow at rest the answer resumes it and the body is `{ accepted: true, delivery: "resumed" }` · `409 question.notPending` (with the flow at rest it is decided by what was left waiting, without resuming it) · `409 flow.closing` (the question is still waiting, but the coordinator is closing the flow for time and accepts no answers now: resend after `flow.hibernated`) |
| `POST /sessions/{sid}/cancel` | — | `202 { cancelled }`; the end arrives on the stream: each sub-agent running, queued or waiting ends with its cancelled `agent.completed`, then `flow.completed`. With a flow at rest it discards it: deletes its saved context, emits the cancelled `agent.completed` of each live process (`error`: «cancelled: the flow at rest was discarded») and `flow.completed` with `reason: "cancelled"` |
| `POST /sessions/{sid}/processes/{processId}/cancel` | — | Stops a process (`p-N`). `202 { cancelled: true, delivery: "cancelled" }` with the flow running (the end arrives as a cancelled `agent.completed`); with the flow at rest it resumes it with `/cancel p-N` and returns `delivery: "resumed"`. `400 request.invalid` (malformed id) · `409 process.notFound` (does not exist or already ended) · `409 flow.none` (no flow) · `409 flow.closing` |
| `GET /sessions/{sid}/state` | — | Does not create the session. `{ sessionId, running, flowId, lastSeq, snapshot, principalQuestion, hibernated, createdAgents }`. `createdAgents`: the agents of the conversation and the library, read from where they live, with `unavailable` if the current flow cannot launch them. `hibernated`: there is a flow at rest; then `running` is `false`, `flowId` is that flow's and `snapshot` is the one taken when it went to rest, with `isClosed: true` and `closeReason` (`idle` or `stepTimeout`). `snapshot` = `AgentFlowSnapshot` of the running flow, with the sub-agents' pending questions (`pendingQuestions`, each with its `options`, `[]` if it offers none) and, in its own `principalQuestion`, the principal's according to the coordinator. The session's `principalQuestion` = `{ flowId, questionId, question, options, askedAt }` or `null`: the principal's open question, which outlives the flow |
| `GET /sessions/{sid}/events` | `Last-Event-ID` or `?after=<seq>` | SSE: replays the session log from that `seq` and continues live; it does not end with the flow. The replay may come compacted (see *Compacted log*) |

`options` (only when a flow starts): `simulated`, `profile` (`role` accepted as alias), `creation` (agent creation; `true` by
default, no effect if the configuration turns it off), `wakePolicy` (`EachCompletion` \| `AllCompleted`), `resultDelivery`
(`Reference` \| `Inline`), `maxConcurrentAgents` (1-16), `questionTimeoutSeconds` (0 = no deadline; applies to the
sub-agents' questions to the user and to the principal's), `idleTimeoutSeconds` (seconds the flow may spend only waiting for
the user before going to rest; 0 = the configured `IdleTimeoutMinutes`), `coordinatorTimeoutSeconds` (seconds the coordinator
step may last in one run before closing the flow and keeping its state; 0 = the one the server computes, see *Deadlines*).
`flow.started` returns in `options.idleTimeoutSeconds` and `options.coordinatorTimeoutSeconds` the deadlines that apply.

Each SSE event carries `id: <seq>` (an increasing integer per session), `event: <type>` and a JSON with `seq`, `type`, `ts`
and `flowId`:

| `type` | What it is |
|---|---|
| `flow.started` / `flow.completed` | Start and end of a flow (`reason`: `completed`, `error`, `cancelled`) |
| `flow.hibernated` / `flow.resumed` | The flow goes to rest (its run ends, the flow does not) and starts again with the same `flowId`. Between them there are no events of that flow. `flow.hibernated` carries `reason`: `idle` (it only waited for the user) or `timeout` (the coordinator step's deadline ran out) |
| `user.message` | User text accepted (`delivery`: `started`, `posted` or `resumed`); the client draws user messages only from here. It carries `questionId` when it answers the principal's open question |
| `user.answer` | User answer accepted (`processId`, `questionId`, `text`), before the `agent.answered` it causes |
| `principal.started` / `principal.event` / `principal.completed` | One activation of the principal and its traffic: `event` with the shape of chat-protocol/1 (`text.delta`, `thinking.delta`, `tool.started`, `tool.completed`, `usage`). `principal.completed` carries `questionId` when the activation ended asking the user |
| `principal.question` | Principal's question to the user (`activation`, `questionId`, `question`, `options`: 2 to 4 texts, or `[]` if open) |
| `principal.question_timed_out` | The principal's question expired unanswered (`questionId`) and is no longer open; the principal goes on without it |
| `plan.started` | A plan started running (see *Plans*) |
| `agent.started` / `agent.completed` | Activation and end of a process (`processId`, `agent`); `agent.started` repeats on each re-activation and carries `origin` (`catalog`, `conversation`, `library`) and, if a command launched it, `commandId` (`/create-agent`: replies to the thread) or `launchCommandId` (`/name <task>`: informs the principal) |
| `command.started` / `command.completed` | A user command (`commandId`, `command`, `arguments`) and its end (`status`: `succeeded` \| `failed`; `code`, e.g. `help`, `agents.list`, `library.notFound`, `process.cancelled`, `command.usage`; `args` and `data` of the result; `message`, the package's text; and `processId` if it launched a process, as `/create-agent` or `/name <task>` of an agent, whose `code` is `agent.launched`). Everything goes through secret redaction |
| `command.unknown` | `/name` that is neither command, skill nor agent (`name`, `code`, `args` with `name` and, if there is a similar one, `suggestion`; `message`, `entries`: what is valid) |
| `skill.activated` | Skills switched on (`skills`, `activation`) |
| `agent.created` | A new agent (`agent`, `description`, `origin`, `provider`, `model`, `tools`, `skills`, `systemPrompt`, `processId` of the creator and `commandId` if it came from `/create-agent` or `/save-agent`) |
| `file.created` | File created with `create_download` (`fileId`, `name`, `size`, `url`, and `processId` of the process that created it, `null` if it was the principal). Arrives after the `tool.completed` of that call |
| `agent.event` | LLM and tool traffic of a sub-agent, with its `processId` (taken from the path of the step that carries the event, `StepPath`); it is `null` only if the event has no path and several processes of the same agent are running |
| `agent.question` / `agent.answered` / `agent.question_timed_out` | A sub-agent's question (`target`: `user` or `coordinator`) and its closing. `agent.question` always carries `options`: 2 to 4 texts when the sub-agent offers alternatives to the user, or `[]` if the question is open or goes to the coordinator. The answer (`POST .../answers`) is still free text: it is not checked against the options |
| `log.truncated` | What was asked for is not there: `trimmed` (older than what is kept) or `ahead` (the server restarted; the client drops what it drew and reads `GET .../state` again) |

</details>

<details>
<summary><strong>Agents tab: compacted log, secrets, sessions and the principal's question</strong></summary>

#### Compacted log

Each session's log keeps up to `EventLogCapacity` events (5000). So that a long flow does not eat that capacity with bits of
text, **consecutive deltas of the same stream are merged**: a stream is a principal activation or an agent process, and
reasoning and text are kept apart. The merged event keeps the `seq` and position of the first and carries `merged: { to,
count }` (last `seq` included and how many it merges); other events change neither order nor `seq`. While a connected reader
has not gone past those deltas they are not merged; a long, open stream is merged in segments that grow in the same event.
A reader that reconnects in the middle of a merged segment gets only what it lacks, with the same `merged.to`. Client rule
(`agentFlow.ts`): per stream, a delta whose `seq` does not exceed the highest `seq` or `merged.to` already applied is
dropped. Reloading mid-flow or at the end therefore gives the same thread seen live.

#### Secrets

Nothing that reaches the browser carries a key: event text, nested JSON (tool arguments and results, command `data`), user
messages and `GET .../state` go through `AgentFlowRedactor`, which replaces with `***` the providers' `ApiKey` (also those
of a profile's `Fallbacks`) and the search key. A key may arrive split across deltas: the end of a delta that could be the
start of a key is held back until the next delta of that stream or until the stream ends, and the merged text of the log is
redacted as well.

#### Sessions

A session is created with its first message or its first stream; `GET .../state` does not create it. It is retired after
`SessionIdleMinutes` (1440) unused, with no flow running and no stream connected; if it had a flow at rest, its saved
context is deleted, and so are its agents' results (`App_Data/agent-results`). Clean-up runs at most once a minute, on the
back of another request.

#### The principal's question

When the principal needs a decision only the user can make, it calls `ask_user(question, options?)`; `options` are 2 to 4
short alternatives, and free text always works. The tool **belongs to the coordinator** (`CoordinatorAskUserTool`, package
`AITaskAgent.Extensions.Agents`; see «Questions from the principal» in the guide): the demo neither defines nor assigns it,
it only translates its events. It **closes the principal's turn**, whether or not agents are working, and suspends nothing:
the question is that activation's answer and stays in its conversation. **The flow waits**: while the question is open it
does not end, even with no agent running.

- **Events of the activation that asks**, in this order: `principal.started`, its traffic (`principal.event`: reasoning,
  usage, the tools launched before and any text written next to the call), `principal.question` and `principal.completed`
  with `ok: true` and the same `questionId`. No `flow.completed` follows: the flow stays alive. The question text travels
  **only** in `principal.question`: it does not arrive as `text.delta`, and `ask_user` produces no `tool.started` or
  `tool.completed`.
- **The next message answers the open question.** There is no answer endpoint or correlation: the session keeps at most one
  principal question (a new one replaces the previous) and the next message accepted by `POST .../messages` closes it, and
  its `user.message` carries the `questionId`. It goes to the running flow (`posted`) and wakes the principal as
  `[User message]`. A message accepted before `principal.question` is in the log does not close it. The package's
  `coordinator.answered` is not translated: the closing is that `user.message`.
- **Deadline.** With `questionTimeoutSeconds` greater than 0, if nobody answers in time the coordinator withdraws the
  question and wakes the principal with the notice so it concludes with what it has. `principal.question_timed_out` arrives
  with the `questionId`, which closes it. If a message closed it earlier in the session, that event is not emitted: one
  closing signal per question. Without a deadline, the question waits until the flow goes to rest (and stays open there) or
  until the run's limit (`FlowTimeoutMinutes`).
- **`GET .../state`** returns the open question in `principalQuestion`, also with the flow ended, for the client that
  connects when the event is no longer in the log.
- **If the flow dies with the question open** (cancellation, maximum time, error), nobody has answered: the question stays
  open in the session after `flow.completed`, and the next message starts a new flow on the same conversation (`started`)
  and closes it with its `questionId`. `POST .../answers` is only for the sub-agents' questions and does not close it.

</details>

<details>
<summary><strong>Agents tab: rest, resuming and deadlines</strong></summary>

A flow that **only waits for the user** (no agent working or queued, the principal stopped with nothing pending, and an open
question: the principal's or a sub-agent's to the user) for `IdleTimeoutMinutes` (or the `idleTimeoutSeconds` given at
start) does not keep a run busy: the coordinator closes it in a controlled way, saves its state and the run ends. The clock
only runs at rest and restarts with anything that happens; with an agent working it does not fire. The package does it
(`AgentCoordinatorOptions.IdleTimeout`; see «Rest, saved state and resuming» in the guide); the demo only configures it,
remembers the sleeping flow and resumes it.

- **On going to rest** `flow.hibernated` arrives (not `flow.completed`) and the session is free: `GET .../state` gives
  `running: false`, `hibernated: true`, the sleeping flow's `flowId` and its `snapshot`. The principal's open question stays
  in `principalQuestion`.
- **The next message resumes it** (`POST .../messages` returns `delivery: "resumed"`): `flow.resumed` and `user.message` with
  `delivery: "resumed"` arrive (with the `questionId` if it answers the principal's question), and the principal continues
  in its next activation, in the same flow. The `options` of that message do not count: the flow is the one it was.
- **Or the answer to a sub-agent's question** (`POST .../answers`): `flow.resumed` and `user.answer` arrive, and the same
  process (`processId`) continues with `agent.answered` and an `agent.started` with the next activation. An answer to a
  question that is not waiting gives `409 question.notPending` without waking the flow.
- **`POST .../cancel`** with the flow asleep discards it: its live processes end with a cancelled `agent.completed` and
  `flow.completed` arrives with `reason: "cancelled"`; the next message starts a new flow.
- **Two POSTs at once** on a sleeping flow: one resumes it and the other finds it running and goes through the queue
  (`posted`) or, if it was just closing, gets `409 flow.closing`. Never two resumptions.
- `seq` numbering continues, and later `principal.*` and `agent.*` events carry the same `flowId` and `processId`s.

A real sequence of a simulated flow that goes to rest with the principal's question open and resumes with the message that
answers it (`principal.event` and `agent.event` traffic omitted):

```text
  1 flow.started
  2 user.message          delivery=started
  3 principal.started     activation=1
  7 principal.question    activation=1 questionId=q-e7e2fba2
  8 principal.completed   activation=1 questionId=q-e7e2fba2 ok=true
  9 flow.hibernated
 10 flow.resumed
 11 user.message          delivery=resumed questionId=q-e7e2fba2
 12 principal.started     activation=2
 31 agent.started         processId=p-1 agent=researcher activation=1
 32 agent.started         processId=p-2 agent=writer activation=1
 33 principal.completed   activation=2 ok=true
 68 agent.question        processId=p-2 agent=writer questionId=q-d932c342
 69 principal.started     activation=3
 70 agent.completed       processId=p-1 agent=researcher status=completed
 74 user.answer           processId=p-2 questionId=q-d932c342
 77 agent.answered        processId=p-2 agent=writer questionId=q-d932c342
 79 agent.started         processId=p-2 agent=writer activation=2
100 agent.completed       processId=p-2 agent=writer status=completed
106 principal.completed   activation=3 ok=true
107 principal.started     activation=4
167 principal.completed   activation=4 ok=true
168 flow.completed        reason=completed
```

**Rest by the coordinator's deadline (`reason: "timeout"`).** The coordinator step has a deadline of its own, shorter than
the run's (see *Deadlines*). When it runs out the coordinator cuts nothing: it stops starting work (it neither re-activates
the principal nor launches agents), **waits for what is running to finish** (the principal's activation and the working
agents, each with its `StepTimeoutMinutes`), saves the full state of the flow, including the notices the principal did not
get to see, and the run ends with `flow.hibernated` and `reason: "timeout"`. The package does it (see «The close when the
step's time is up» in the guide); the demo sets the deadline and resumes. If the flow was already only waiting for the
user, it closes at once.

- It resumes like any flow at rest, with the same `flowId` and `processId`s. **There may be no open question**: then the
  next message resumes it (`POST .../messages`, `delivery: "resumed"`), and the principal gets in that activation the message
  and the notices left pending. Every run (the resumed one too) gets the whole deadline again.
- **While it waits for what is running** the coordinator accepts no messages or answers. A message waits up to 3 s for the
  run to end and then resumes the flow (`resumed`); if it takes longer, `409 flow.closing`. An answer to a question still
  open behaves the same: it resumes (`delivery: "resumed"`) or gets `409 flow.closing`. In both cases, resend after
  `flow.hibernated`.
- If, once what was running finishes, there is nothing to go on with (no pending notices, questions or re-activations), the
  flow ends with a normal `flow.completed`.

A real sequence of a simulated flow (`SimulatedDelayMs` 30, `coordinatorTimeoutSeconds` 2) whose deadline runs out with the
researcher working, and which resumes with a message (traffic omitted except the result reads; the deadline expires between
63 and 85):

```text
  1 flow.started
  2 user.message          delivery=started
  3 principal.started     activation=1
 12 agent.started         processId=p-1 agent=researcher activation=1
 13 agent.started         processId=p-2 agent=writer activation=1
 20 principal.completed   activation=1 ok=true
 26 agent.question        processId=p-2 agent=writer questionId=q-36a99413
 27 user.answer           processId=p-2 questionId=q-36a99413
 28 agent.answered        processId=p-2 agent=writer questionId=q-36a99413
 29 agent.started         processId=p-2 agent=writer activation=2
 49 agent.completed       processId=p-2 agent=writer status=completed
 50 principal.started     activation=2
 53 principal.event       read_agent_results ["p-2"]
 63 principal.completed   activation=2 ok=true
 85 agent.completed       processId=p-1 agent=researcher status=completed
 86 flow.hibernated       reason=timeout
 87 flow.resumed
 88 user.message          delivery=resumed
 89 principal.started     activation=3
 92 principal.event       read_agent_results ["p-1"]
145 principal.completed   activation=3 ok=true
146 flow.completed        reason=completed
```

**Where it is kept.** The sleeping flow's context is saved by the pipeline in the `IPipelineContextStorage` that
`AddAITaskAgent()` registers: `InMemoryPipelineContextStorage` by default (in memory, keeps the same context object), or
`FilePipelineContextStorage` if `AITaskAgent:Storage:Context` chooses file. While the principal's question is open and the
flow alive, the coordinator also keeps a copy of the flow there, deleted when the question closes; the demo deletes what is
left when a flow ends without going to rest. Besides the context, resuming needs the flow's coordinator (its steps and its
model), which the session keeps in memory: **a sleeping flow does not survive a server restart**, whatever the storage.

**Deadlines.** `FlowTimeoutMinutes` is the limit of **each run** of the flow (the first and every resumption), and it cuts
the flow whatever its state, without saving it. To keep that from happening with work in progress, the coordinator step has
a deadline of its own that expires earlier: `FlowTimeoutMinutes` minus `StepTimeoutMinutes` (what the longest running
activation may still take) minus 30 s of margin to save, that is 19.5 min with the defaults; if that is not positive, or
the requested `coordinatorTimeoutSeconds` is not below the run's limit, half that limit. On expiry the flow goes to rest with
`reason: "timeout"`. If what was running takes longer than what is left of the run, the run's limit cuts it, without
saving. `IdleTimeoutMinutes` must be below the run's limit; if it is not (or the requested `idleTimeoutSeconds` is not), the
demo uses half the run's limit. Even so, a flow that goes to rest when its run has less left than that period is cut by the
run's limit before it sleeps.

Configuration (`KitsDemo:Agents`): `FlowTimeoutMinutes` (30, per run), `IdleTimeoutMinutes` (10, rest), `StepTimeoutMinutes`
(10, per activation of the principal or an agent), `SimulatedDelayMs` (100), `EventLogCapacity` (5000 events per session) and
`SessionIdleMinutes` (1440).

#### The client

**The client uses neither `useChat` nor `ChatClient`** (they are one turn per POST): `useAgentFlow.ts` opens an
`EventSource`, reduces the events with `agentFlow.ts` and hands `ChatView` an object with the shape of `UseChat`. From the
kit it reuses the reducer, the message list, the renderers and the question card, which here can be answered with several
open at once and with the principal writing. The principal's question uses that same card, inside the turn that asked it:
it is answered with a normal message (from the card or from the message box), closes with the `user.message` that carries
its `questionId`, and that message draws no separate bubble because its text stays in the card. A flow at rest is a third
state for the client (neither running nor ended): the panel marks it «at rest», open cards and the message box keep
working, and on resuming the same turns and processes continue; on connecting it is taken from `hibernated` in
`GET .../state`, which does not carry the `reason`, so the panel text tells rest by waiting, by the coordinator's deadline
or for an unknown reason apart. A `409 flow.closing` when answering a card leaves it open, with the error and a «Retry» that
resends that same answer.

</details>

<details>
<summary><strong>Where to look in the code</strong></summary>

| What | Where |
|---|---|
| Panel of switches and chat | `ClientApp/src/ChatDemo.tsx`, `features.ts` |
| Ready-made Markdown, Mermaid and highlighting | `@jlrozano/aitaskagent-chat/rich` (`Web/chat/src/rich.ts`; optional packages `react-super-mermaid` + `mermaid` + `svg-pan-zoom`, `@streamdown/mermaid` and `@streamdown/code`) |
| Excalidraw blocks | The chat kit: `Web/chat/src/renderers/ExcalidrawBlock.tsx`, `excalidrawScene.ts`, `excalidrawRender.tsx` |
| Configuration kit, client and server | `ClientApp/src/App.tsx`; `KitsDemoApp.cs` (`AddLlmConfigEndpoints` + `MapLlmConfigEndpoints`) |
| Turn, events, chosen model, attachments | `ChatEndpoints.cs`, `Attachments.cs`, `DemoReply.cs` |
| Tools and search | `Tools/` (downloadable files: `Tools/Downloads.cs` and `FileEndpoints.cs`) |
| Agents: sessions, background runner, rest and resuming, event log | `Agents/AgentFlowSessions.cs`, `AgentFlowEventLog.cs`, `AgentFlowEndpoints.cs` |
| Agents: framework events to the stream | `Agents/AgentFlowEventTranslator.cs` |
| Agents: catalog, prompts and scripted model | `Agents/AgentsDemoCatalog.cs`, `SimulatedAgentsLlm.cs` |
| Agents: the principal's question | Tool and events belong to the package (`AITaskAgent.Extensions.Agents/Tools/CoordinatorAskUserTool.cs`, `Events/AgentEvents.cs`); here, `AgentFlowEventTranslator.cs` (translation) and `AgentFlowSessions.cs` (the session's open question) |
| Agents: client | `ClientApp/src/AgentsDemo.tsx`, `useAgentFlow.ts`, `agentFlow.ts`, `planGraph/` |
| Configuration → Skills, Agents, Commands | Client: `ClientApp/src/InvocationSettings.tsx`, `SkillsPanel.tsx`, `AgentsPanel.tsx`, `invocation.ts`; server: `Agents/InvocationEndpoints.cs`, `InvocationEndpoints.Editor.cs`, `InvocationOverrides.cs`, `DemoSkillStore.cs`, `AgentOverrides.cs` |
| Agents: commands, skills and creation | Routing, commands and creator belong to the package (`AITaskAgent.Extensions.Agents`); here, `skills/`, `AgentsDemoCatalog.cs` (`CreationOptions`), `SimulatedAgentsLlm.cs` (scripts of the creator and of created agents), `AgentFlowEndpoints.cs` (`GET /slash`); the `/` menu is the kit's (`Web/chat/src/components/SlashMenu.tsx`) |
| How the chat sees a configuration change | `llm.json` is an `IConfiguration` source and the store reloads on save; `IOptionsSnapshot<LlmEnvironment>` resolves the profile on every turn |
| The kits, from their source | `ClientApp/vite.config.ts` and `tsconfig.json` (aliases to `Web/chat/src`, `Web/chat/src/rich.ts` and `Web/llm-config/src`) |

</details>

## Tests

```bash
dotnet test Samples/KitsDemo.Tests/KitsDemo.Tests.csproj -p:WarningsNotAsErrors=NU1801
cd Samples/KitsDemo/ClientApp
npm run build        # typecheck + vite build
npm test             # client tests (node --test)
```

If the local NuGet source of the repository does not exist, restore first with
`dotnet restore Samples/KitsDemo.Tests/KitsDemo.Tests.csproj --ignore-failed-sources -p:WarningsNotAsErrors=NU1801` and add
`--no-restore` to `dotnet test`.

`npm test` bundles `tests/*.test.ts` with rolldown (the kit from `Web/chat/src`) and runs them with `node --test`:

| File | What it covers |
|---|---|
| `agentFlow.test.ts` | The Agents thread: replay and reload mid-flow with the compacted log, partial and repeated deltas, command cards by code and `data`, the unknown `/name` notice, created agents after an `ahead`, plan cards and steps, the `file.created` card |
| `planLayout.test.ts`, `planNodes.test.ts` | The plan graph: nodes, arrows only in sequences, boxes inside their blocks, the state of every node and block |
| `i18n.test.ts` | Interpolation, plurals, the same keys and params in both dictionaries, the browser's language, the saved choice, number formats |
| `invocation.test.ts` | The pure side of the Configuration sub-tabs: list updates, name and description checks, skill drafts, the `disable-model-invocation` choice, agent edits and the «nobody can use it» rule |

The .NET tests (`Samples/KitsDemo.Tests`, simulated mode or a fake model, no real LLM):

| File | What it covers |
|---|---|
| `KitsDemoTests.cs` | Chat tab: SSE order, a `DefaultProfile` change, an `llm.json` with the old keys, the tool loop and the tool switches, `web_search` with and without an engine, model and reasoning per turn, attachments and upload limits, `/demo`, the `web_fetch` guard and Markdown extraction, the SearXNG provider |
| `WebFetchCapTests.cs`, `DownloadTests.cs` | The `web_fetch` cut and its note; downloadable files (name sanitizing, size and count caps, sessions, headers, sliding purge with a fake clock, `/demo file`, «give me a file» and «download it») |
| `AgentFlowTests.cs` | Flows in the background: the stream from start to end, questions and answers, messages mid-flow, `Last-Event-ID`, cancellation, a second flow, the principal's question, rest and resuming, the coordinator's deadline |
| `AgentFlowControlTests.cs`, `AgentFlowStopTests.cs` | Stopping a process running and at rest, `cancel_agent` from plain language, a command that leaves the principal's question open, session retirement |
| `AgentFlowEventLogTests.cs`, `AgentFlowAttributionTests.cs` | The compacted log; which process an agent event belongs to |
| `AgentFlowPlanTests.cs`, `AgentFlowRedoTests.cs` | A plan approved and not approved; results handed on across flows with `inputs` and `present_result` |
| `AgentCreationTests.cs` | `GET /slash`, `/create-agent` (one agent and a team), the library, `/save-agent`, `/delete-agent`, `/help`, `/agents`, `/name <task>`, `/skill`, unknown names with a suggestion, creation turned off |
| `InvocationSettingsTests.cs`, `ConfigEditorTests.cs` | The Configuration sub-tabs: overrides of skills, agents and commands, user skills (create, edit, rename, duplicate, restore), agent overrides, the system agents, the coordinator's prompts |
| `AgentFlowSecretsTests.cs` | No key of a provider, profile, fallback or search engine in the events or the state |
| `LanguageTests.cs` | `Accept-Language` end to end: English plans, flows, errors and `/` menu, and «stop the research» against «Stop by tomorrow…» |

The expiry of the principal's question is covered by the package's own tests (`AITaskAgent.Extensions.Agents.Tests`).

## Troubleshooting

- **The page is blank or 404.** The client is not built: run `npm install` and `npm run build` in `ClientApp/` (the output
  goes to `wwwroot/`, which is not in git).
- **Port 5197 is busy.** The address is a constant (`KitsDemoApp.Url`); change it there, and the proxy in
  `ClientApp/vite.config.ts` if you use `npm run dev`.
- **The Agents tab answers 409 `agents.toolsUnsupported`.** The profile cannot run framework tools: with `claude-code` set
  `ToolMode` to `InProcess` or `Tags`, remove `ToolSupport=false` if the profile or provider declares it, or pick another
  profile. Simulated mode needs none of this.
- **409 `agents.notConfigured`.** There is no default profile: create a provider and a profile in the Configuration tab and
  mark it as default, or use simulated mode.
- **The chat shows `tools.unsupported`.** Same cause with Claude Code in `Native` mode: the turn runs without the demo's
  tools.
- **`web_search` fails.** The default SearXNG URL (`http://127.0.0.1:8888`) has no instance behind it: start one, set a
  Tavily key, or empty both keys so the tool is not offered.
- **`web_fetch` cannot reach anything.** It never uses a proxy, on purpose; behind a mandatory corporate proxy it cannot get
  out.
- **`npm` says `node` is not recognized while `node` works in your shell.** On Windows a very long `PATH` can break npm's
  script shell; run the script directly (`node tests/run.mjs`, or `npx tsc --noEmit -p tsconfig.json && npx vite build`).

## In development

Planned for a future version (0.2). **None of this is available yet**; the names and the shape may change.

- **Workflow chat mode.** The chat could be bound either to the generic coordinator, as today, or to a YAML workflow. In
  workflow mode every user message enters the workflow: an intent step with a JSON output schema and a `SwitchStep` that
  routes on its field, prompt improvement, the context needed when revising, and questions to the user through
  `SuspendStep`. A concrete process is better as a defined workflow with bounded steps (its LLM steps do not create
  sub-agents) than improvised by the coordinator each time; the coordinator stays for open-ended tasks. The first example
  will be a story-writing workflow ported from the `Samples/AdvancedLlmPipeline` sample.
- **Workflows as a tool of the coordinator.** The coordinator launches a workflow with its own context and receives only
  its final answer, so both modes compose.
- **Explicit inputs per plan step.** Today a step only sees the results of the step before it.
- **Saved workflows called as `/name args`**, without an LLM in between.
- **An expert agent that writes complete YAML workflows**, with the steps available in the framework and its extensions
  and the configuration of the available providers and models.
- **A shared workflow-view kit** with the designer, and `create_download` and the plan graph moved into the framework.

## Limits (on purpose)

The Chat tab keeps what the tools returned and sends it again with every message of the conversation; «Goldfish memory»
in the panel turns that off. A cancelled or failed turn keeps only what was said.

In the Chat tab: no proposals, questions or turn resuming (if the stream breaks, the kit reports `connection.lost`). The
history lives in memory per session. Profile `Fallbacks` are not applied: the
turn runs on the profile's provider alone (the provider's circuit breaker, which lives in `BaseLlmStep`, does apply).

A skill called with `/name` is in the principal's prompt for that activation only. The next activation (for example
when agents finish, or a plan ends and wakes the principal) no longer has it.

In the Agents tab: there is no guaranteed order between events of different actors (the start of the principal activation
that a process end wakes may arrive before that end); `ask_user` and `ask_coordinator` produce no tool events, only
`agent.question` (nor does the principal's `ask_user`, only `principal.question`); the answer to the principal's question is
not correlated, it is the next message; the demo session and the coordinator each decide under their own lock whether a
message answers the question, and in the window between the tool registering it and `principal.question` entering the log
they may disagree (the coordinator takes it as answered and the session keeps it open until the next message); if the
activation that asks fails or is cancelled before it ends (`principal.completed` with `ok: false` and `questionId`), the
question already emitted stays open even though that turn is not kept in the principal's conversation; a launch refused by a
limit arrives as a successful tool with the error in its text (that is what the model reads); on cancelling, the principal's
interrupted activation arrives as `principal.completed` with `ok: false`; sessions live in memory and nothing survives a
restart (neither does a flow at rest); a flow at rest whose saved context is gone ends with `flow.completed`
(`reason: "error"`) when resuming is attempted, and if it was a message, that message starts a new flow.

The file tools share one folder between all sessions, and whoever can open the page can have the model read and
write in it. Do not point `KitsDemo:FileTools:Directory` at a folder that holds secrets, such as the data folder with
its `llm.json`.

The configuration endpoints read and write secrets and have no authentication here: this is a local sample bound to
127.0.0.1. The same goes for the skill and agent editors, which write files from the browser: they only write under
`App_Data/skills/<name>/` and `App_Data/agent-overrides/<name>.md` (and the library, through its own store), with names
limited to lowercase letters, digits and single hyphens and checked to land directly inside those folders, so a name
cannot climb out of them; bodies are capped (512 KB per request, 256 KB per `SKILL.md`, 64 K characters per prompt) and a
shipped file is never rewritten. A skill's body reaches the model as instructions: whoever can open the page can change
what the agents are told.

## License

[MIT](https://github.com/jlrozano/AITaskAgent/blob/master/LICENSE) © 2026 Juan Luis Rozano Alba. Built with Claude (Anthropic).
