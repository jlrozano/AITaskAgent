# @jlrozano/aitaskagent-chat

Reusable React 19 chat that consumes the `chat-protocol/1` protocol (SSE). It is a generic AITaskAgent component: it knows nothing about any particular host; the only thing it needs from one is the `HostAdapter`. MIT license, published to npm as `@jlrozano/aitaskagent-chat` (see [Install](#install)).

- Protocol contract: [`schema/chat-protocol.schema.json`](https://github.com/jlrozano/AITaskAgent/blob/master/Web/chat/schema/chat-protocol.schema.json) (shipped in the package, importable as `@jlrozano/aitaskagent-chat/schema`).
- Entry points: `@jlrozano/aitaskagent-chat` (`dist/index.js`, built from `src/index.ts`) and the optional `@jlrozano/aitaskagent-chat/mermaid` and `@jlrozano/aitaskagent-chat/rich` (see [Markdown and Mermaid](#markdown-and-mermaid)). Styles: `@jlrozano/aitaskagent-chat/chat.css`. The `src/…` files named below are in the repository, not in the package.
- Runtime dependencies: `react`/`react-dom` 19 (peer) and `streamdown` 2.7.0 (safe Markdown). `@streamdown/mermaid` 1.0.3 (diagrams, legacy block), `@streamdown/code` 2.0.1 (Shiki code highlighting) and the Mermaid viewer trio `react-super-mermaid` ^0.28 + `mermaid` >=10 <12 + `svg-pan-zoom` ^3.6 are **optional** peers.

## Install

```bash
npm install @jlrozano/aitaskagent-chat@next react react-dom
```

`0.1.0-preview.1` is a prerelease, published under the npm `next` dist-tag, so it has to be asked for by tag (`@next`) or by
version (`@0.1.0-preview.1`); a plain `npm install @jlrozano/aitaskagent-chat` only resolves once a stable version is on `latest`. React
and React DOM 19 are peers, `streamdown` (which draws the Markdown) comes as a dependency, and the Mermaid and
code-highlighting extras are optional peers (see [Markdown and Mermaid](#markdown-and-mermaid)).

## What is in it

| Piece | File | Purpose |
|---|---|---|
| `ChatClient` | `src/client.ts` | POST `{baseUrl}/messages` (SSE), `{baseUrl}/cancel`, and resumption with `GET {baseUrl}/turns/{turnId}/events` and `Last-Event-ID`. |
| `chatReducer`, `ChatState` | `src/state.ts` | Pure state: messages made of parts (`text`, `thinking`, `tool`, `agent`, `attachments`, `proposal`, `question`, `notice`, `error`, `usage`; `toolGroup` is not a part of the state, only the grouping `MessageList` draws). |
| `useChat` | `src/useChat.ts` | Hook that joins client, reducer and host (option `transformEvent`): `send`, `setTransformEvent`, `answer`, `answerPart`, `retry`, `canRetry`, `cancel`, `applyProposal`, `discardProposal`, `reset`. |
| `ChatView`, `MessageList` | `src/components/` | Full view (list, text box, Send/Stop) or the list alone. |
| `createRenderers`, `defaultRenderers` | `src/registry.ts`, `src/renderers/` | One renderer per part type; they can be replaced or extended. |
| `defaultLabels`, `labelsEs` | `src/labels.ts` | Interface texts, English by default (`defaultLabels`); `labelsEs` is the Spanish set, with the same keys (see [Language](#language)). Override any of them with `labels`. The few texts `ChatClient` writes itself (`clientBusy`, `clientConnectionLost`, `clientHttpError`, `clientHttpErrorBody`) are in the same set: pass them to the client (see below). |
| `applyTransform`, `TransformEvent` | `src/transform.ts` | The `transformEvent` pre-hook (see below). |
| `HostAdapter` | `src/host.ts` | The contract with the application that hosts the chat. |

## Minimal integration

```tsx
import { ChatClient, ChatView, useChat, type HostAdapter } from "@jlrozano/aitaskagent-chat";
import "@jlrozano/aitaskagent-chat/chat.css";

const client = new ChatClient({
  baseUrl: `/api/assistant/chat/sessions/${sessionId}`, // no trailing slash
  headers: { /* the host's authentication, if any */ },
});

const host: HostAdapter = {
  readDocument: () => myDocument(),              // opaque: goes in MessageRequest.document
  readContext: () => ({ selection: [] }),        // optional: MessageRequest.context
  setEditingLocked: (locked) => lockEditing(locked), // true on send; false on done/error/cancel
  applyProposal: async (p) => {                  // a single undo entry
    apply(p.document /* or p.changes, both optional */);
    return { outcome: "applied", operations: p.changes?.length };
  },
  discardProposal: (p) => clearHighlights(p),    // optional
};

function Assistant() {
  const chat = useChat({ client, host, sessionId });
  return <ChatView chat={chat} toolbar={<MyModelPicker />} />;
}
```

`applyProposal` returns `{ outcome: "applied", operations? }` or `{ outcome: "conflict" | "failed", message? }` (`ProposalOutcome`); the chat shows it, and the host decides how to tell the server the result.

## Protocol rules worth following

- One turn at a time. If the model asks a question (`question`), the turn closes; the answer is a new message (`answer` with the question's `callId`). An answer to a question that is no longer pending gets `409 assistant.noPendingQuestion`; to "Retry" after a failure, use `retry` (it resends the text as a normal message). `useChat` ignores a `send`/`answer`/`retry` while another turn is in flight (also while the host is being read) and never rejects: if the host (`readDocument`/`readContext`) or the client throws, the turn closes with a retryable `client.failed` error. `reset()` empties the conversation and cuts the turn in progress (`client.abort()`); the events of a turn always go to their own message, never to another one.
- **Forms (additive).** A `question` can be a form: items with an `id`, options with an opaque `value` defined by the server (the kit never interprets it), `needsText` (choosing the option requires the item's free text), `confirm` (an explicit confirmation the kit asks before sending, for irreversible actions), `disabled` (a reason why it cannot be chosen now), and per item `description`, `allowText`/`textLabel` and `answered` (already answered: read-only). With `final: true` the form lives inside a final reply: the turn ends with `done` reason `completed` and the form can be answered later and by parts (`partial` allows the same in a HITL request). The kit sends every answer in one `answer` with `items` (`id`, `values`, `text`, `confirmed`) plus the classic `answers` for servers that do not know `items`. What is marked is kept per `callId` (memory and `sessionStorage`), so redrawing the chat or reloading the page does not lose it; the kit never polls. A question that is not in the hook's live state (a form of an earlier turn that the host passes in `ChatView.messages`) is answered with `chat.answerPart(part, …)`; `ChatView` finds it by itself. The send button shows the progress with `labels.formSubmitProgress` (default `"{label} ({n} of {m})"`: `{label}` is `formSubmit` or the question's `submitLabel`, `{n}` the items ready, `{m}` the open ones). The mock server answers a message that contains `formulario` with an example form.
- Cancelling is `POST …/cancel`: closing the SSE connection does not cancel the turn (the server keeps it so it can be resumed). `ChatClient` is free as soon as it receives `done` (it does not wait for the server to close the connection) and, if the stream breaks, resumes up to 5 times in a row with exponential backoff (300 ms, doubling, capped at 5 s; `maxReconnects`/`reconnectDelayMs`); a stretch that brings new events resets the count.
- `ChatClient` writes a few texts of its own: the message of the `Error` that `send` throws while another turn is in flight (`clientBusy`) and the message of the synthetic `error` that closes a broken turn (`clientConnectionLost` for `connection.lost`; `clientHttpError`/`clientHttpErrorBody` for `http.<status>`, with `{status}` and `{body}`, the first 300 characters of the body). English by default; pass them in the `labels` option (it accepts the whole `labels` set of the view and only reads those keys) or later with `client.setLabels(labels)` (for example when the user switches language; `undefined` goes back to the defaults). The error `code` does not change.
- A proposal carries `operations` and, optionally, the full document (`proposal.document`) and `changes[]` to display it; the server works on its own copy and the host locks editing during the turn.
- The host is the one that creates the server session, and the one that switches sessions if the context changes (for example another data connection; how the server reports that is up to the server).
- The error's "Retry": `ChatView` wires it by itself with `chat.retry(messageId)` / `chat.canRetry(messageId)` from `useChat`. `canRetry` is true only if the message is the **last** one of the conversation, carries a `retryable` error and no turn is in progress; `retry` resends the text of the user message that caused it (or, if the failed turn was the answer to a question, that answer —the `summary` of `answer`— as a normal message; the answer to a `final: true` form is not kept as answered, so there it is the earlier user message that is resent) as a **new turn** (document and context are read again from the host; `sessionId`, `task` and `options` are the hook's) **without duplicating the user's message**: the failed turn stays in the thread and the new answer is added after it. The kit does not model attachments in `send`, so they are not resent. After the click, focus moves to "Stop". Whoever uses `MessageList` alone must put `retryTurn`/`canRetry` in the `RendererContext` (for example `chat.retry` / `chat.canRetry`); without them the button does not appear. `ChatView` accepts `retryTurn`/`canRetry` props that replace the hook's (the host wins).

## Timeline and tool inspector

Additive fields of `chat-protocol/1` that the reducer keeps:

- `tool.completed.output` (JSON, or a string if it was not JSON) and `outputTruncated: true` (the schema caps `output` at 16384 serialized characters: above that the server sends the start as a string and sets the flag) go to `ToolPart.output` / `ToolPart.outputTruncated`. `tool.started.stepId` / `tool.completed.stepId` go to `ToolPart.stepId`.
- `step.started` (`stepId`, `name`, `label?`, `kind: llm|tool|step`, `attempt >= 1`, `detail?`) and `step.completed` (`stepId`, `ok`, `elapsedMs?`, `errorCode?`, `summary?` and, only for `llm`, `model?`, `inputTokens?`, `outputTokens?`, `costUsd?`) create and close the `agent` part (`AgentPart`: `id` = `stepId`, `status: running|ok|error`, `attempt`, `detail`, `elapsedMs`, `summary`, `errorCode`, `model`, `inputTokens`, `outputTokens`, `costUsd`). A retry (same `stepId`, higher `attempt`) reopens the node. When `done` arrives, the steps and tools still running become `error`.
- **Timeline** (`MessageList` + `toolGroup`): with any step (`step.*`) in the turn, a collapsible panel appears (open while running, collapsed when finished unless `feedbackLevel` is `normal` or `detailed`; if the user touches it, the user decides) with an ordered list of nodes, **also with a single node**. A node holds the tools with its `stepId` and, among those without a known one, the ones that arrived while it was open (see «Linear sequence» below); the rest are drawn on their own. Without `step.*` or `stepId` everything renders as before (flat "N steps" panel). `ToolGroupPart` carries `entries` and `agentHeaders` for whoever replaces the renderer.
- **No class vocabulary**: the interface does not print "Agent", "Tool" or "Step" as a label. Each node is titled with its own description (`display`, see below; fallback `label ?? name`). Two distinct SVG icons remain as a visual aid (sparkle = workflow step, `kind: llm|step`; wrench = tool call, `kind: tool` and the tools), with `role="img"` and a neutral accessible name that can be overridden: `labels.iconStep` and `labels.iconCall`. `classAgent`, `classStep`, `classTool`, `countAgent(s)`, `countStep(s)` and `countTool(s)` are still accepted in `labels` (they compile) but **are not rendered**.
- **Node**: status icon (running with a spinning arc, still with `prefers-reduced-motion`; ok; error), type icon, title (`display`; while running the one from `*.started`, when finished the one from `*.completed`, which replaces it; without `display`, `label ?? name`), "attempt n", duration (live timer while running), `detail` in grey below (also while running), the **model, tokens and cost chip** on the node that carries them (`step.completed.model|inputTokens|outputTokens|costUsd`) and the result (`summary`) when finished. If every `llm` step carries tokens, the turn's separate `usage` line is not repeated; if any does not, it is kept.
- **Panel header** (no class words): while running, "Running: <title of the current node>" (the active tool wins over the step); when finished, "Completed · N actions · duration" (N = visible nodes, steps and tools; duration = sum of the top-level nodes; zeros are omitted) and, with failures, "· n with error". Labels `done`, `countAction`, `countActions`, `nowRunning`, `stepsWithErrors` (all overridable; `toolsToggle` is `@deprecated` and unused).
- **Linear sequence inside the step box**: after its header and `detail`, each step draws, in order of arrival, the reasoning (dimmed; open if short, collapsed if longer than 280 characters), the tool rows (with the eye button if `toolInspector`) and the model's text (markdown); the `summary` closes the box. There is no collapsible "Calls" block. Text/reasoning events carry no `stepId`: a step owns the `thinking`/`text`/`tool` parts that come after it and before its close, and the reducer records that close in the optional field `AgentPart.endIndex` (`parts.length` at `step.completed`, or when the turn closes with the step still open); while running it absorbs everything, with nested steps the last opened one wins, and tools with a known `stepId` stay in their box even if they arrive after the close. Without `endIndex` a finished step owns only the tools with its `stepId`. Text after the last close is shown as a message under the panel; if any step carries text, the panel does not collapse when finished. `showThinking`/`showToolCalls` apply inside the box. Mock: keyword `lineal`.
- **Legacy `phase` notice**: a `notice` with `code: "phase"` is drawn as an already finished node, with its name without underscores, instead of a raw line. The right thing is to emit `step.*` with `kind: "step"`.
- `agent` renderer (`AgentPart`, a step node; receives `part.tools`) registered in `defaultRenderers`; replace it with `createRenderers(defaultRenderers, { agent: Mine })`. `MessageList` puts the registry in use in `RendererContext.renderers` so that `toolGroup` finds it.
- **`toolInspector`** (boolean, default `false`) on `ChatView`, `MessageList` and `RendererContext`. When on, the tool row shows only status, title (its `display` if any, otherwise label/name), duration (and `errorCode` if it failed), with no inline arguments and no `summary` (the summary is only seen in the modal); the name is a link-styled button and there is also an icon-only button, and both open the same modal. It is **opt-in per project**: without it the row stays as always (arguments and summary). The icon button (`labels.toolInspect`, as `aria-label` and `title`) opens a modal (`role="dialog"`, `aria-modal`, focus trap, Esc and a click on the backdrop close it, focus is returned, vertical scroll) with the "Input" and "Output" sections. Own JSON viewer (no dependencies): collapsible objects and arrays, scalars colored with the variables `--atc-json-key|str|num|bool|null|punct` and `--atc-modal-bg|fg|border` (light by default; dark with `prefers-color-scheme` or `data-theme="dark"` on the document), long strings wrapped, copy button, plain text if it is not JSON. Output in progress: "running…"; failed tool: summary and error code; `outputTruncated`: a notice. The modal is mounted in `document.body` (portal). When off, the behaviour is the previous one. New labels, all overridable: `attempt`, `toolInspect`, `toolInspectorTitle`, `toolTechName`, `toolDisplayStart`, `toolDisplayEnd`, `toolInput`, `toolOutput`, `toolNoInput`, `toolNoOutput`, `toolOutputPending`, `toolOutputTruncated`, `toolFailed`, `copy`, `copied`, `close`, `jsonExpand`, `jsonCollapse`, `jsonKeys`, `jsonItems`.
- **`step.input`** (additive): event carrying what an `llm` step sends to the model (`input: { system?, user?, model?, tools? }`, plus `inputTruncated` if the server cut the texts). The reducer stores it in `AgentPart.input` / `AgentPart.inputTruncated` (a `step.input` without a previous `step.started` creates the agent). With `toolInspector` (and, if `feedbackLevel` is used, only at `detailed`: it is the heaviest and most sensitive), the header of an `llm` step that has `input` shows an eye button (`labels.stepInspect`) that opens a "Model input" modal with model, tools, system instructions and message (text viewer with copy; `stepInputTruncated` notice if it arrived cut). It may contain the client's data (real prompts): the server decides whether to emit it. New labels, overridable: `stepInspect`, `stepInspectorTitle`, `stepInputModel`, `stepInputSystem`, `stepInputUser`, `stepInputTools`, `stepInputTruncated`. Mock: keyword `entrada`.
- With `display`, the link and the row carry the `display` text; the technical name stays in the row's `title` and, in the modal, in a "Technical name" section next to the start and end `display` ("At start" / "At end"), above Input and Output.

```tsx
<ChatView chat={chat} toolInspector />
```

The modal's output value only appears if the server emits `tool.completed.output`; without it, the "Output" section shows the summary, if any, and "No output" (for a failed tool, the error). A running tool without input still opens the modal, saying it is running.

What to emit from an AITaskAgent server to take advantage of it: `step.started` (with `detail`: what the step does) and `step.completed` for each workflow step, with `kind: "llm"` for the steps that call the model (plus `model`, `inputTokens`, `outputTokens`, `costUsd` on completion) and `kind: "step"` for the deterministic phases (with `summary` = their result) (same `stepId`; a retry = same `stepId` with a higher `attempt`), the `stepId` of the most recently opened step in `tool.started`/`tool.completed`, and `output` (with `outputTruncated: true` if cut) in `tool.completed`. Without any of them the chat works as before. Tests: `tests/agents.test.tsx`, `tests/transform.test.tsx` and `tests/timeline.test.tsx`, plus the mock scripts `agentes` and `informe` (steps with a model and deterministic ones, with tools) in `mock-server/scripts.ts`.

### `transformEvent`: pre-reducer hook

```ts
type TransformEvent = (event: ServerEvent) => ServerEvent | null | undefined;
```

It is passed as a `ChatView` prop (`transformEvent`), as a `useChat` option (`useChat({ client, transformEvent })`) or as a `ChatClient` option (constructor, or the third parameter of `client.send(req, onEvent, { transformEvent })`). Precedence: the `ChatView` prop > the `useChat` option > the `ChatClient` one; in a turn **one** hook is applied (the highest-priority one), they are not chained. Exact semantics:

- It receives a **deep copy** (`structuredClone`) of the same JSON the server sent, before the reducer. Mutating it does not alter the original.
- Returns an event (modified or not): that is the one that reaches the reducer. Returns `null`: the event is discarded and the chat shows nothing of it. Returns `undefined`: **unchanged** (the original passes, even if you mutated the copy: to change something, return the event).
- It applies to **all** server events, including resumed ones (`GET .../turns/{id}/events`) and the mock's. It does not apply to the synthetic events the client itself creates (`error` `connection.lost`/`http.*` and their `done`).
- If the hook **throws**, the event passes untouched and the error is logged with `console.error`; it never breaks the turn. A result that is not a protocol event (no known `type`) is treated the same way.
- Safeguards: **`done` cannot be discarded or change type** (the original passes with a `console.warn`; it can be modified, for example its `reason`, as long as it stays `done`), because without it the turn stays "in progress". Discarding `error` or `turn.start` is allowed but warns with `console.warn` (the first hides a real failure; the second leaves the message without `turnId` or model): **`turn.start` and `done` should not be discarded**. `seq` tracking, deduplication and resumption use the original event, so a hook that changes `seq`/`turnId` does not break resumption.

```tsx
const hook: TransformEvent = (e) => {
  if (e.type === "notice" && e.code === "debug") return null; // drop an event
  if (e.type === "step.completed" && e.summary) return { ...e, summary: e.summary.replace(/\s+/g, " ") }; // rewrite a summary
  if (e.type === "notice" && e.code === "phase") return { ...e, message: "Phase: " + e.message }; // rewrite a notice
  return undefined; // unchanged
};
<ChatView chat={chat} transformEvent={hook} />
```

(`ChatView` registers the hook with `chat.setTransformEvent`; with `MessageList` alone, pass it to `useChat` or to the client.)

### Feedback level: `feedbackLevel`

A `ChatView` and `MessageList` prop (and `RendererContext`) that sets the display filters in one go; an explicit filter (`showThinking`, `showToolCalls`, `toolInspector`) wins over the level, and without a level the behaviour is the usual one.

| Level | Drawn inside each step |
| --- | --- |
| `minimal` | the step row, the model's text and its result (no reasoning, no tool calls) |
| `normal` | + tool calls (name, summary, time) |
| `detailed` | + reasoning, input/output inspector of each tool |

### Display filters: `showThinking` and `showToolCalls`

Props (default `true`) of `ChatView` and `MessageList`, also in `RendererContext` (the prop wins over the context). They apply **after** the hook and **independently** of it: the hook decides what enters the state; the filter, what is drawn (if the hook turns a `thinking.delta` into a `text.delta`, `showThinking=false` no longer hides it). The reducer's state keeps all the data.

- `showThinking=false`: `thinking` parts are not drawn.
- `showToolCalls=false`: tool nodes are hidden (standalone ones, nested ones and `kind: "tool"` steps) and disappear from the "N actions" count; steps (`kind: llm|step`) remain.

### `display`: templated presentation text

Optional field (`string`) in `step.started`, `step.completed`, `tool.started` and `tool.completed`. The reducer stores it as `displayStart` (from `*.started`) and `displayEnd` (from `*.completed`) in `AgentPart`/`ToolPart`. Presentation: the node's title is the start `display` while running and the end one when finished (**the end one replaces the start one**; if there was only the start one, it is kept); without `display` the title is `label ?? name` and `detail`/`summary` are drawn as always. In a tool with `display`, the row and the inspector link are that text; the technical name stays in the row's `title` and in the modal. **What to emit from the server**: the framework renders templates (`DisplayStart`/`DisplayEnd` of the step or tool, engine `TinyTemplateRendered`) into the `Display` of the step and tool events; a server maps that to `display` in the four events, and omits the field when there is no template (not `""`). It is plain one-line text, no markdown.

## Integration with an AITaskAgent server

The chat does not talk to AITaskAgent directly: it speaks `chat-protocol/1` over SSE with any server. A server built on AITaskAgent translates the events of the run's event channel (text, tools, steps, usage, question, end) into `chat-protocol/1` events. Steps to set one up:

1. **AITaskAgent container.** `services.AddAITaskAgent()` and `sp.UseAITaskAgent()`. The framework keeps state in statics (`AvailableTools.Instance`, the static `PipelineContextFactory`): one container per process (two would overwrite each other). The native configuration is the `AITaskAgent` section of `IConfiguration`.
2. **Model profile and agent.** An `LlmAgent` the step runs as: a profile (`LlmProfile`: provider, model, inference, fallbacks), built by hand or declared under `AITaskAgent:LlmProviders:Profiles`, plus the agent's system prompt, tools and skills (`LlmAgent.FromProfile(profile)` when it needs none).
3. **Tools.** Each tool must emit `ToolStartedEvent`/`ToolCompletedEvent`: tools that derive from `LlmTool` do it for you (an `ITool` written from scratch has to send them itself, as the MCP tool wrapper does).
4. **Flow.** An LLM step with tools and limits (a `BaseLlmStep` subclass in code, or `YamlLlmStep`, YAML tag `LlmStep`). `BaseLlmStep` sends the user's text as a literal `Prompt` (it does not render templates; `TemplateLlmStep` and `YamlLlmStep` do).
5. **Protocol mapping.** A mapper assigns each event a `type`, `turnId` and an increasing `seq`. Guaranteed order: `turn.start`, a mix of `text.delta`, `thinking.delta`, `step.*`, `tool.*`, `usage`, `notice`, and a close `(question?, proposal?, done)` or `(error, done)`.
6. **Endpoints.** `POST …/messages` (SSE), `POST …/cancel` and `GET …/turns/{turnId}/events` (resumption with `Last-Event-ID`, with a buffer of events with `seq`).

Real events are validated against `schema/chat-protocol.schema.json`.

## Customizing

```tsx
import { createRenderers, defaultRenderers } from "@jlrozano/aitaskagent-chat";

const renderers = createRenderers({ ...defaultRenderers, proposal: MyProposal }); // key = Part.type (plus `toolGroup`)
<ChatView chat={chat} renderers={renderers} labels={{ /* your own texts */ }} />
```

## Language

The texts are English by default. The kit also exports the Spanish set, `labelsEs` (typed `Labels`, so it has every key of
`defaultLabels`). To show the kit in Spanish, give it to the view and to the client:

```tsx
import { ChatClient, ChatView, labelsEs } from "@jlrozano/aitaskagent-chat";

const client = new ChatClient({ baseUrl: "/api/chat", labels: labelsEs }); // texts the client writes itself
<ChatView chat={chat} labels={labelsEs} />;

// Switching at run time: client.setLabels(lang === "es" ? labelsEs : undefined), and labels={lang === "es" ? labelsEs : undefined}.
// Your own texts go on top of either set: labels={{ ...labelsEs, empty: "Escribe tu primera pregunta." }}.
```

## `ChatView` slots (all optional)

`ChatView` can be completed without replacing it: `header` (content above the list: title, actions, notices), `messages` (messages drawn instead of `chat.state.messages`, for example a saved conversation plus those of the live turn), `emptyState` (replaces the `labels.empty` text when there are no messages), `toolbar` (between the list and the box), `activity` (a strip of work in progress, see below), `slashEntries` (a `/` menu in the default text box, see below), `composer` (a node or a function `({ send, cancel, busy, labels, slashEntries }) => node` that replaces the text box: attachments, character counter…) and `className` (added to `atc-chat`). Without any of them, the view is the usual one. Also `retryTurn`/`canRetry`, `feedbackLevel`, `toolInspector`, `showThinking`, `showToolCalls`, `markdown`, `noticeRenderers`, `renderers` and `labels` as described above.

### Attachments in the message box: `attachments`

`attachments={{ items, onAdd, onRemove, accept?, error?, busy? }}` puts a paperclip button (label `attach`) to the left of the default text box, chips for the pending files (`items: { id, name, kind?, size? }[]`, each with a remove button, label `removeAttachment`), and accepts dropping files on the box and pasting images into the textarea. Every file chosen, dropped or pasted goes to `onAdd(files: File[])`: **uploading, removing and sending the ids in the turn's options stay with the host**. `error` shows under the box with `role="alert"`; `busy` disables the clip. Ignored when `composer` is given. Classes `atc-attach*`, `atc-composer-field`; `is-dragging` while a file is dragged over (outline in `--atc-accent`). Tests: `tests/chatview-attachments.test.tsx`.

### Work in progress strip: `activity`

`activity={items}` (a `readonly ActivityItem[]`) puts a strip **between the message list and `toolbar`/the text box** with one line per item of work in progress (subagents, background tasks: the kit does not know what they are). Without the prop nothing changes; with an empty list the strip takes no space. The same component is exported alone as `ActivityStrip` (`items`, `maxLines?`, `labels?`, `className?`).

```ts
type ActivityStatus = "running" | "queued" | "waiting" | "attention"; // attention = waits for the user
interface ActivityItem {
  id: string;          // stable: key of the enter/leave animation
  title: string;       // bold name ("writer")
  tag?: string;        // monospace label ("p-2")
  status: ActivityStatus;
  detail?: string;     // short text, cut with an ellipsis (task, question…)
  startedAt?: number;  // epoch ms on the local clock: a running stopwatch
  elapsedMs?: number;  // fixed time instead of the stopwatch (e.g. a paused flow); wins over startedAt
  tooltip?: string;    // `title` of the line; default: title · tag · state · detail
}
```

- **Height**: at most `activityMaxLines` lines (default 3; `maxLines` in `ActivityStrip`), then the list scrolls; in browsers with scroll-driven animations the bottom edge fades while there is more below. Each line is `--atc-activity-row` high (`2em` when the host does not set it, on any ancestor).
- **Enter and leave**: an item that appears slides in; an item that stops coming stays about 300 ms marked `data-leaving` (and `aria-hidden`) while it collapses, then goes; when the last one leaves, the whole strip fades out. An item that comes back while leaving stays. `prefers-reduced-motion` turns every animation off and items leave at once.
- **Look**: status dot (pulse for `running` and `attention`, hollow ring for `queued`, slow breathing for `waiting`), bold title, monospace tag, a state pill for every status but `running` (for that one the dot, a faint sweep on the bottom edge and the stopwatch say it; screen readers get the text), detail with ellipsis, stopwatch with tabular digits on the right (`m:ss`, `h:mm:ss`). `attention` lines get an orange tint and edge. Colors: `--atc-activity-running` (default `--atc-accent`), `--atc-activity-queued`, `--atc-activity-waiting`, `--atc-activity-attention`; also `--atc-activity-bg`, `--atc-activity-border`, `--atc-activity-divider`, `--atc-activity-tag-fg`, `--atc-activity-detail-fg`. Classes `atc-activity*`, `data-status` on each line.
- **Accessibility**: the list is labelled `activity`; a visually hidden `role="status"` / `aria-live="polite"` region (always present while the prop is given) holds a summary built from `activityCountOne`/`activityCountMany` and `activityAttentionOne`/`activityAttentionMany` (`{n}` is replaced by the count). The defaults are generic («3 running · 1 is waiting for your answer»); a host names its items («3 agentes activos»). For a language with more plural forms than one and many, pass `activityCount(n)` and `activityAttentionCount(n)` (functions, for example over `Intl.PluralRules`): they win over the pairs. It only changes with the counts, not with the stopwatch. State texts: `activityRunning`, `activityQueued`, `activityWaiting`, `activityAttention`.

Tests: `tests/activity.test.tsx`. Example: the "Agentes" tab of `Samples/KitsDemo` passes its live subagents.

### `/` menu in the message box: `slashEntries`

`slashEntries={entries}` (`readonly SlashEntry[]`: `{ kind, name, description, usage?, group? }`, `name` without the slash; `kind` is `"command"`, `"skill"`, `"agent"` or any other string of the host; `group` is a free label the host groups by) gives the default text box a menu that opens when the text **starts with `/`** and the name is still being typed (no space yet). Without the prop nothing changes; with an empty list no menu opens. The kit does not know what the entries do: the host fetches them (for an AITaskAgent coordinator, `AgentCoordinatorStep.GetSlashEntries`) and the text is sent as typed.

- **Sections**: the open menu is split into sections with a header, in this order: commands (`slashSectionCommands`), skills (`slashSectionSkills`), agents (`slashSectionAgents`) and then every other `kind` under its own name; empty sections are not shown. Inside a section whose entries carry `group`, entries are ordered by group with a sub-header each: `catalog` (`slashGroupCatalog`), `library` (`slashGroupLibrary`), `conversation` (`slashGroupConversation`), then any other group alphabetically (its text from `slashGroup(group)` if given, else the value itself) and the ungrouped ones last. The AITaskAgent server sends `group` on agents.
- **Cap**: at most `SLASH_SECTION_LIMIT` (5) entries per section; a row at its end (`slashMore`, `{n}` = hidden entries) expands it by click or by Enter/Tab when it is the selected row, and `slashLess` folds it back. Expanded sections fold again when the text changes or the menu closes. `useSlashMenu` takes an optional fifth argument `{ sectionLimit }` to change the cap. The row is an `option` with class `atc-slash-more` and `data-action="more"|"less"`.
- **Filter**: entries whose name starts with what follows the slash come first, then those that contain it in the name or the description; case and accents do not count. It searches across all entries, also those beyond the cap (the cap applies to the results). The same function is exported as `filterSlashEntries(entries, query)`. With no match the menu says so (`slashNoMatch`) and Enter sends the text as it is.
- **Keyboard**: ↑/↓ move the selection over every selectable row in visual order, across sections (wrapping; headers are skipped), Enter or Tab put `/name ` in the box for the arguments (without sending; when what is typed is already the full name of the selected entry, Enter sends it as it is, so a command without arguments does not need two Enters), Esc closes the menu for the text of that moment (any change of the text forgets it) and does not reach the host's handlers (`stopPropagation`: it does not also close the dialog or panel around the box). With the menu closed, Enter sends as always.
- **Mouse**: hovering selects, pressing an entry inserts it; the text box keeps the focus.
- **Look**: a panel above the box with the name in monospace, the section headers tinted by kind (a badge with the kind is shown only for kinds other than command, skill and agent, in the muted colour; `slashCommand`, `slashSkill` and `slashAgent` remain as the kind names), the description (two lines at most) and `usage` as a hint; a footer with the keys (`slashHint`). Light by default and dark like the modal (`prefers-color-scheme` or `data-theme="dark"`); variables `--atc-slash-bg`, `--atc-slash-fg`, `--atc-slash-muted`, `--atc-slash-border`, `--atc-slash-active`, `--atc-slash-command`, `--atc-slash-skill`, `--atc-slash-agent`, `--atc-slash-other`, which the host may set on any ancestor (the kit's defaults live in private `--_atc-slash-*` variables, so they never shadow the host's); classes `atc-slash*`.
- **Accessibility**: the text box becomes a `combobox` (`aria-autocomplete="list"`, `aria-expanded`, `aria-controls`, `aria-activedescendant`) over a `listbox` labelled `slashMenu` that holds one `role="group"` per section (and per sub-group) labelled by its header, whose entries and «N more» rows are `option`s with `aria-selected`. A visually hidden `role="status"` region, present before the menu opens, announces the number of matching entries (not only the visible ones) (`slashResultsOne`/`slashResultsMany`, or a `slashResults(n)` function) or `slashNoMatch`.
- **Your own composer**: `useSlashMenu(entries, text, setText, labels?, options?)` is the hook the default box uses, exported for a host with its own `composer`. `ChatView` hands its `slashEntries` to the composer function in `ChatComposerApi.slashEntries`; call the hook in a component of yours (not inside the `composer` function itself: it is not a component), spread `inputProps` on your textarea, call `onKeyDown(e)` first in its key handler (when it returns `true` the key was the menu's: do not send) and render `menu` inside a `position: relative` container that holds the textarea (the list floats above it; the live region is part of `menu`).

```tsx
function MyComposer({ api }: { api: ChatComposerApi }) {
  const [text, setText] = useState("");
  const slash = useSlashMenu(api.slashEntries, text, setText, api.labels);
  return (
    <div style={{ position: "relative" }}>
      {slash.menu}
      <textarea {...slash.inputProps} value={text} onChange={(e) => setText(e.target.value)}
        onKeyDown={(e) => { if (slash.onKeyDown(e)) return; if (e.key === "Enter" && !e.shiftKey) { e.preventDefault(); api.send(text); setText(""); } }} />
    </div>
  );
}
<ChatView chat={chat} slashEntries={entries} composer={(api) => <MyComposer api={api} />} />
```

Tests: `tests/slash-menu.test.tsx`. Example: the "Agentes" tab of `Samples/KitsDemo` passes the commands and skills of its coordinator.

### Height: the container must have one

`.atc-chat` is a flex column with `height: 100%`: the message list (`.atc-messages`) scrolls inside and the box stays at the bottom **only if the element that holds `ChatView` has a height** (fixed, `calc(100vh - header)`, or a flex/grid cell with `min-height: 0`). Without one, the chat grows with the conversation and the page scrolls instead. `MessageList` follows the end when messages arrive only while the user is at the bottom (within 48 px); if they scrolled up (a scroll preceded by a wheel, touch, key or pointer gesture), it does not move them, except when they send a message. Content that grows without new messages (Mermaid, highlighting) is followed too, with a `ResizeObserver` when the browser has one.

## Zoomable viewers inside the chat (wheel, drag, touch)

A single rule: **the wheel scrolls the thread; zooming with the wheel needs Ctrl/Cmd** (a trackpad pinch arrives as Ctrl+wheel); dragging moves the drawing only when zoom is applied (the drawing overflows its frame); a vertical touch gesture scrolls the thread. Streamdown captures the wheel of the Mermaid block with `preventDefault`, always starts dragging, and sets `touch-action: none` inline; `TextPart` installs `useViewerGuards` (`src/viewerGuards.ts`) on the markdown container: capture-phase listeners that stop those events before they reach the block (`wheel` without Ctrl/Cmd, `pointerdown` without zoom) without cancelling the browser's scroll, and `chat.css` overrides `touch-action` and shows the "hand" cursor only when there is something to move. Tested with jsdom (`tests/viewer-guards.test.tsx`). This applies to Streamdown's own Mermaid block (`loadMermaidPlugin`); the kit's Mermaid viewer (next section) follows the same wheel rule with its own handlers.

## Markdown and Mermaid

The assistant's text is drawn with [Streamdown](https://github.com/vercel/streamdown) (no renderer of its own): it tolerates unclosed blocks while text is arriving and receives `isAnimating` (turn in progress and last part of the message). Unclosed markers (`**`, `***`, a backtick) are closed only while that part is arriving; a finished text is drawn as written, so a literal `***` (a redacted secret, for example) does not gain another one at the end. The host adds its own pieces **without replacing** the `text` renderer:

```tsx
import { loadMermaidPlugin } from "@jlrozano/aitaskagent-chat/mermaid"; // optional: requires installing @streamdown/mermaid
import type { DiagramPlugin } from "streamdown";               // a dependency of the kit
const [mermaid, setMermaid] = useState<DiagramPlugin | null>(null);
useEffect(() => { void loadMermaidPlugin().then(setMermaid); }, []);   // null if the package is not there
<ChatView chat={chat} markdown={{ plugins: mermaid ? { mermaid } : undefined, components: { /* a, code… */ }, rehypePlugins: [myCitation] }} />
```

- **Ready-made rich entry (optional)**: `@jlrozano/aitaskagent-chat/rich` exports `loadRichMarkdown(options?)`, which returns the `MarkdownOptions` with Mermaid **and** code highlighting already assembled (every Shiki language: json, yaml, sql, csharp, typescript, python, bash, powershell, xml, html, css, diff…). Mermaid comes as the kit's viewer (`plugins.renderers`, see below) plus Streamdown's block (`plugins.mermaid`) when each is installed. Like `/mermaid`, `index.ts` never imports it, and each piece is loaded with a deferred `import()`: a missing package is skipped without error (with no Mermaid at all the block stays plain code). `loadCodePlugin(shikiTheme?)` is exported too.

  ```tsx
  import { loadRichMarkdown } from "@jlrozano/aitaskagent-chat/rich"; // optional: @streamdown/mermaid and/or @streamdown/code installed
  import type { MarkdownOptions } from "@jlrozano/aitaskagent-chat";
  const [md, setMd] = useState<MarkdownOptions>({});
  useEffect(() => { void loadRichMarkdown().then(setMd); }, []);
  <ChatView chat={chat} markdown={md} />
  ```

- `markdown` (`MarkdownOptions`) also goes in `RendererContext.markdown` if `MessageList` is used directly. Fields: `plugins` (`mermaid`, `code`, `math`, `cjk`, `renderers`), `components`, `rehypePlugins`, `mermaidTheme` (`auto` by default: derived from the text color the chat inherits; for the kit's viewer it is the initial theme when `mermaidViewer.defaultTheme` is not set) `mermaidViewer` (options of the kit's Mermaid viewer, below), `excalidraw` (`false`, or `{ maxHeight }`: Excalidraw diagram viewer, below), `codeMaxHeight`, `prettyJson` and `prettyXml` (code blocks, below) and `imagePrefixes` (same-origin path prefixes whose markdown images are drawn; see Security).
- **Optional Mermaid**: `@streamdown/mermaid` is `peerDependenciesMeta.optional`; `index.ts` does not import it (only `@jlrozano/aitaskagent-chat/mermaid` does, with a deferred `import()`). Without the plugin, a ```mermaid block stays a code block. Invalid diagram: a code block with the message (label `mermaidError`) and the source; never an empty gap. Unclosed block while streaming: not drawn until it closes.
- **Tables**: shown whole. Streamdown caps a table box at 300px inline and relies on Tailwind's `overflow-y-auto` to scroll it; the kit ships no Tailwind, so a taller table spilled over the text after it. The kit disables that cap (`tableMaxHeight={0}`); set `--atc-table-max-height` (any CSS length) on the chat to cap them again, with the scroll inside the box.
- **Code blocks** (`src/renderers/CodeBlock.tsx`, replaces Streamdown's `components.code` in the `text` renderer; a host `components.code` still wins; `mermaid` and languages with a custom renderer keep Streamdown's path): the body scrolls vertically and horizontally above `--atc-code-max-height` (default `24rem`; `MarkdownOptions.codeMaxHeight` sets it per chat as a number in px or any CSS length; Streamdown's inline 400px is disabled), with the header (language) and the buttons fixed on top. Buttons once the block is closed: **Copy** (copies what is shown) and, from 12 lines, **Expand** in the kit's modal without height limit. Formatting only when the block closes (never while streaming, to avoid jumps) and only lossless: `prettyJson` (default on) indents a JSON object/array with 2 spaces if `JSON.stringify(JSON.parse(x))` gives back the same text without whitespace (huge integers, `1.50`, unicode escapes or duplicated keys leave it as is); `prettyXml` (default on) indents a well-formed XML that arrives in **one line** (tags only; text stays beside its tag; mixed content or malformed XML is left as is). HTML and CSS are **not** reformatted (no lightweight reliable formatter: HTML is not well-formed XML and a CSS splitter breaks on strings, `url()` and comments). Copy copies the formatted text. Shiki's per-line `display: block` is kept; line numbers are not shown (Streamdown draws them with Tailwind classes the kit does not ship), as before.
- **Mermaid viewer (default of `loadRichMarkdown`)**: `loadMermaidViewer(options?)` in `@jlrozano/aitaskagent-chat/mermaid` returns a Streamdown custom renderer for the `mermaid` language (`plugins.renderers`; it wins over `plugins.mermaid`), or `null` if `react-super-mermaid` or Mermaid is missing. It is built on [react-super-mermaid](https://github.com/markku636/react-super-mermaid) (MIT; peers `mermaid` MIT and `svg-pan-zoom` BSD-2-Clause, no runtime dependencies of its own): its `colorful` and `sketch` (Excalidraw) themes, svg-pan-zoom with pinch, in-diagram search, `%% @tip` hover tips and SVG/PNG export. The three packages are loaded with deferred `import()` (in KitsDemo the library is a separate ~374 kB / 115 kB gzip chunk, mermaid its own chunks); without `svg-pan-zoom` the diagram is shown fitted but without zoom. Mermaid comes from the `mermaid` package or, if it is not installed, from the one `@streamdown/mermaid` brings. The library's CDN loading is never used. What the kit adds around it (`src/MermaidViewer.tsx`):
  - **Fit on load**: the inline frame gets the height of the diagram fitted to the width (never above 100 %), capped at `maxHeight` (default min(560 px, 70 % of the window), never below 200 px); above the cap the fit reduces it further, so the whole diagram is visible, never clipped. It refits when the width or the theme changes, unless the user zoomed or dragged (then the view is kept).
  - **Toolbar in the kit's language** (labels `mermaid*` in `labels.ts`; the library's own toolbar has fixed Chinese texts, so it is used with `toolbar={false}` and driven through its ref and the svg-pan-zoom instance): −, percentage (of the real size), +, Fit, 100 % · search · theme selector · show/hide source · copy source · download SVG/PNG · fullscreen.
  - **Wheel (decision)**: inline, the plain wheel scrolls the chat thread (the kit rule) and Ctrl/Cmd + wheel zooms at the pointer (a trackpad pinch arrives that way); in fullscreen there is no thread below, so the plain wheel zooms. Drag with mouse or finger pans; two-finger pinch zooms; double click fits. Keyboard with the frame focused: arrows pan (Shift: longer), + / − zoom, 0 fits, 1 is 100 %.
  - **Fullscreen** in the kit's accessible modal (focus trap, Esc closes and returns the focus), with the same controls; not the library's fullscreen.
  - **Themes**: `colorful` (default), `clean` (corporate: Mermaid's `base` theme with `themeVariables` from `--atc-mermaid-bg|node|border|text|line|accent|cluster|note`, `--atc-accent` and `--atc-mermaid-font`/`--atc-font`), `colorful-sketch` («Colorful + sketch», second in the selector), `sketch`, `auto` (Mermaid `default`/`dark` following the chat's light/dark mode, as the old `mermaidTheme: "auto"`), `default`, `neutral`, `forest`, `dark`, `base`. The chat's dark mode (deduced from the inherited text color) is passed to the library, so `colorful`/`sketch` follow it too. A theme change re-renders keeping the zoom and position. `sketch` downloads the Virgil font from jsDelivr unless `fontUrl` is given (if it fails, a system cursive is used).
  - **`colorful-sketch`**: the library's `sketch` alone does not keep the colors (it is Mermaid's `look: "handDrawn"` over the `default` theme; its `sketchifyDiagram` only touches sequence diagrams), and `colorful` + `sketchifyDiagram` would leave flowcharts and states without the hand-drawn look. So the kit asks the library for `sketch` and, on every render (inline and full screen), runs `colorizeDiagram` (edges, labels, sequences) plus its own `paintRoughNodes` (`src/mermaidColorSketch.ts`): hand-drawn nodes live in `g.rough-node` with the fill drawn as a thick stroke, which `colorizeDiagram` does not see. Nodes get the Excalidraw palette the library uses for sequence actors; nodes styled by the author (`classDef` class or `style` with another color) are left alone. In dark mode their labels get a halo in the node color. PNG: the library re-renders without HTML labels and applies only its own theme's post-process, so for this theme the kit repeats that path (`renderDiagram` with `htmlLabels: false` and strict, the extra pass, `rasterizeToBlob`); SVG comes from the live DOM and already has it. Without those library utilities (a custom `loadEngine`), the theme falls back to plain `sketch`.
  - **Options** (`MarkdownOptions.mermaidViewer`, all optional): `themes` (offered, in order), `defaultTheme` (initial; default `mermaidTheme` and then `colorful`; changing it applies to open viewers), `theme` (fixed by the host: wins and hides the selector), `persistKey` (localStorage key; the choice is shared among viewers with the same key), `toolbar` (`false` or `{ zoom, theme, pattern, search, source, copy, download, fullscreen }`), `maxHeight`, `tips` (hover tips, default on: plain text), `checks` (`%% @check` cards, **default off**: the library renders their links without filtering the scheme and with Chinese texts), `fontUrl`, `onThemeChange`, `defaultPattern` / `pattern` / `onPatternChange` (frame background `none` | `dots` | `grid`), `exportOptions` (`{ transparent, scale, background }` for the PNG).
  - **Frame background**: **plain by default** (`none`; in a chat the dot/grid pattern is noise behind the diagram). A selector next to the theme offers Plain / Dots / Grid, saved in `<persistKey>.pattern` and shared by the viewers with the same key. It is a screen aid only: neither the SVG nor the PNG ever include it (the library draws it as CSS on the canvas), with any choice.
  - **PNG options**: the arrow next to **PNG** opens a small menu with **Transparent background** and **Scale** 1x/2x/4x, saved in `<persistKey>.png` and shared. Default: opaque (the theme background) at 2x, because a transparent PNG of a dark-mode diagram has light text that disappears on a light page; with dark mode and transparency on, the menu says so. `exportOptions` sets the initial values (`transparent`, `scale`) and the fill colour (`background`). Both the library's PNG path and the kit's own path for `colorful-sketch` honour them (verified: corner pixel alpha 0).
  - **Security and streaming**: the library defaults to `securityLevel: "loose"`; the kit passes `securityLevel: "strict"` in `mermaidConfig` (applied last by the library) **and** wraps Mermaid so every `initialize` gets `strict` and runs queued right before its `render` (`initialize` is global: two diagrams with different themes would otherwise mix). While the fence is unclosed the viewer shows a placeholder (no render, no error); syntax errors show the usual `MermaidError` (label `mermaidError` + source, no retry button), not the library's overlay.
  - `loadRichMarkdown({ viewer: false })` keeps Streamdown's block; a host renderer for `mermaid` in `markdown.plugins.renderers` comes first and wins. Lower level: `importMermaidViewerEngine()`, `createMermaidRenderer(engine, options)`, `MermaidViewer`, `strictMermaid`. Tests: `tests/mermaid-viewer.test.tsx` (component with the library simulated), `tests/mermaid-viewport.test.ts` (pure functions), `tests/rich.test.ts`.
- **Security** (the text comes from a model): raw HTML is shown as text, not interpreted; sanitizing is Streamdown's `rehype-sanitize` (GitHub schema) **without `img`** unless `imagePrefixes` is set (then only an image whose same-origin path starts with one of those prefixes is drawn; any other shows its alt text and is never requested); `javascript:`/`data:` never reach the DOM; http(s)/mailto links with `rel="noopener noreferrer nofollow"`; Mermaid with `securityLevel: "strict"` forced. Your `rehypePlugins` run **after** sanitizing (they do not replace it, unlike passing them straight to Streamdown) and are responsible for what they generate. Tests: `tests/markdown.test.tsx`.
- Styles: Streamdown uses Tailwind classes the kit does not include; `chat.css` gives minimal styles with the `--atc-*` variables (`--atc-fg`, `--atc-border`, `--atc-bg-code`, `--atc-link`, `--atc-error`). Streamdown's own copy/download controls are disabled (the buttons of code blocks and diagrams are the kit's). Visual hierarchy of a turn: the assistant's answer has no box and normal contrast (`--atc-bg-assistant`, default transparent, and `--atc-message-padding` bring a box back; `--atc-answer-line-height`, default 1.6); the reasoning has a coloured side rule and a muted italic text (`--atc-thinking-accent`, `--atc-thinking-fg`); the steps panel is a technical strip with its own faint background (`--atc-bg-steps`, `--atc-steps-border`, `--atc-steps-fg`); the usage line is a small footer under a thin line (`--atc-meta-border`, `--atc-meta-fg`); two assistant turns in a row are split by a line in the gap between them, outside their boxes (`--atc-turn-divider`; a box from `--atc-bg-assistant` keeps its corners) and turns are `--atc-turn-gap` apart (default 14px).
- `renderMarkdown(md, { components?, rehypePlugins? }): string` is **re-exported** with its usual signature: sanitized, synchronous HTML with the same pipeline as the `text` renderer (Streamdown with `react-dom/server`; no Mermaid, no images, raw HTML as text). `marked`/`dompurify` are no longer used. Test: `tests/agents.test.tsx`.

## Excalidraw diagrams

An assistant message can carry a diagram as an [Excalidraw](https://excalidraw.com) scene and the chat draws it. No peers and no configuration: it is on by default (`MarkdownOptions.excalidraw: false` turns it off and the block stays as code).

- **Block convention** (the one the demo skill `excalidraw-diagrams` uses):

  ````
  ```excalidraw title=flujo-de-alta.excalidraw
  { "type": "excalidraw", "version": 2, "elements": [ ... ] }
  ```
  ````

  `title=` in the fence info string is the file name used by the download (quote it if it has spaces: `title="mi flujo.excalidraw"`); it is sanitized (no path separators or reserved characters) and `.excalidraw` is added if missing. Without it: `diagram.excalidraw`. A ```` ```json ```` block whose content is a scene (`"type": "excalidraw"`) is drawn too, with the default name.
- **Actions**: copy JSON, download `.excalidraw`, view/hide JSON, and fullscreen in the kit's modal (wheel zooms at the pointer, drag pans, `+` `-` `0` keys, buttons for zoom, Fit and 100 %).
- **Streaming and errors**: while the fence is open, or if the JSON is not a valid scene (broken, other JSON, no positioned elements, more than 3000 elements), the normal code block is shown: no flicker and no console errors. A scene with only images or frames, which the kit does not draw, shows an empty canvas. A scene with `isDeleted` elements ignores them.
- **Rendering (decision)**: the kit draws the scene itself as SVG (rectangle, ellipse, diamond, arrow, line, free draw and text, including text inside shapes and arrow heads), `src/excalidrawRender.tsx`, without innerHTML (everything from the model goes through React attributes; colors are checked so a `url(...)` never reaches the DOM). The official `@excalidraw/excalidraw` was discarded: 47 MB unpacked, a React/DOM editor with fonts loaded from a CDN, and `exportToSvg` lives inside it (the lighter `@excalidraw/utils` is 96 MB unpacked); as an optional peer it would force every host to install an editor to read a chat. Limitations of our renderer: clean stroke (`roughness` is ignored, no hand-drawn jitter), hatch fills are approximated with a lighter solid, no images or frames, text is not measured (wrapped inside shapes with an estimate of the character width), fonts are system fallbacks of the Excalidraw families (Virgil/Excalifont/Nunito if the host loads them).
- **Weight**: the main bundle only carries the scene reader and the block frame (+6.0 kB, +1.5 kB gzip in `dist/index.js`); the drawing is a separate chunk (`excalidrawRender-*.js`, 12.3 kB / 4.4 kB gzip) loaded with `import()` the first time a diagram appears.
- **Dark mode**: deduced from the inherited text color, like Mermaid; the drawing is inverted the way Excalidraw does it (`invert(93%) hue-rotate(180deg)`).
- Labels: `excalidraw*` in `labels.ts` (the zoom buttons of fullscreen reuse `mermaidZoomIn`, `mermaidZoomOut`, `mermaidZoomLevel`, `mermaidFit` and `mermaidActualSize`). Tests: `tests/excalidraw.test.tsx`.

## Other options

- `ToolPart.input` is kept (`tool.started.input`) and the chip shows the arguments truncated (`.atc-tool-args`, full text in `title`).
- `UseChatOptions.options` is forwarded in `MessageRequest.options` and `AnswerRequest.options` (`send` and `answer`).
- `noticeRenderers` (`ChatView`/`MessageList`): `{ [code]: Renderer<NoticePart> }`; a notice whose `code` is not there uses `renderers.notice`. The `phase` code is not offered to them: it is drawn as a step node.
- `react`/`react-dom` stay as peers and out of the bundle; `streamdown`, a dependency, is left out of it too.
- Consuming it as source: in the host's vitest/Vite, `streamdown` must resolve to the same copy of React (for example with `resolve.dedupe` and `test.server.deps.inline: [/streamdown/]`).

## Development and tests

From `Web/chat` in a clone of the [repository](https://github.com/jlrozano/AITaskAgent) (the mock, the tests and the scripts are not in the package):

```bash
npm run mock        # simulated server with one script per case (mock-server/); scripts are picked by a keyword of the message
npm run typecheck
npm test            # vitest: reducer, renderers and schema conformance (Ajv)
npm run build
```

`tests/conformance.test.ts` validates with Ajv every event of the simulated server and every body the client sends against `schema/chat-protocol.schema.json`. The mock's keywords are Spanish words (`texto`, `razonamiento`, `herramientas`, `agentes`, `lineal`, `entrada`, `informe`, `propuesta`, `pregunta`, `aprobacion`, …), as listed at the top of `mock-server/scripts.ts`.
