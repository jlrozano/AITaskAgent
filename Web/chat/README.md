# @aitaskagent/chat

Reusable React 19 chat that consumes the `chat-protocol/1` protocol (SSE). It is a generic AITaskAgent component: it knows nothing about any particular host; the only thing it needs from one is the `HostAdapter`. Private package (`private: true`, MIT license): for now it is only consumed from this repository and is not published to npm.

- Protocol contract: `schema/chat-protocol.schema.json`.
- Entry point: `src/index.ts`. Styles: `@aitaskagent/chat/chat.css`.
- Runtime dependencies: `react`/`react-dom` 19 (peer) and `streamdown` 2.7.0 (safe Markdown). `@streamdown/mermaid` 1.0.3 is an **optional** peer (diagrams).

## What is in it

| Piece | File | Purpose |
|---|---|---|
| `ChatClient` | `src/client.ts` | POST `{baseUrl}/messages` (SSE), `{baseUrl}/cancel`, and resumption with `GET {baseUrl}/turns/{turnId}/events` and `Last-Event-ID`. |
| `chatReducer`, `ChatState` | `src/state.ts` | Pure state: messages made of parts (`text`, `thinking`, `tool`, `toolGroup`, `attachments`, `proposal`, `question`, `notice`, `error`, `usage`). |
| `useChat` | `src/useChat.ts` | Hook that joins client, reducer and host (option `transformEvent`): `send`, `setTransformEvent`, `answer`, `retry`, `canRetry`, `cancel`, `applyProposal`, `discardProposal`, `reset`. |
| `ChatView`, `MessageList` | `src/components/` | Full view (list, text box, Send/Stop) or the list alone. |
| `createRenderers`, `defaultRenderers` | `src/registry.ts`, `src/renderers/` | One renderer per part type; they can be replaced or extended. |
| `defaultLabels` | `src/labels.ts` | Interface texts (Spanish by default); override them with `labels`. |
| `applyTransform`, `TransformEvent` | `src/transform.ts` | The `transformEvent` pre-hook (see below). |
| `HostAdapter` | `src/host.ts` | The contract with the application that hosts the chat. |

## Minimal integration

```tsx
import { ChatClient, ChatView, useChat, type HostAdapter } from "@aitaskagent/chat";
import "@aitaskagent/chat/chat.css";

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

`applyProposal` returns `{ outcome: "applied" | "conflict" | "failed", message? }`; the chat shows it, and the host decides how to tell the server the result.

## Protocol rules worth following

- One turn at a time. If the model asks a question (`question`), the turn closes; the answer is a new message (`answer` with the question's `callId`). An answer to a question that is no longer pending gets `409 assistant.noPendingQuestion`; to "Retry" after a failure, use `retry` (it resends the text as a normal message). `useChat` ignores a `send`/`answer`/`retry` while another turn is in flight (also while the host is being read) and never rejects: if the host (`readDocument`/`readContext`) or the client throws, the turn closes with a retryable `client.failed` error. `reset()` empties the conversation and cuts the turn in progress (`client.abort()`); the events of a turn always go to their own message, never to another one.
- **Forms (additive).** A `question` can be a form: items with an `id`, options with an opaque `value` defined by the server (the kit never interprets it), `needsText` (choosing the option requires the item's free text), `confirm` (an explicit confirmation the kit asks before sending, for irreversible actions), `disabled` (a reason why it cannot be chosen now), and per item `description`, `allowText`/`textLabel` and `answered` (already answered: read-only). With `final: true` the form lives inside a final reply: the turn ends with `done` reason `completed` and the form can be answered later and by parts (`partial` allows the same in a HITL request). The kit sends every answer in one `answer` with `items` (`id`, `values`, `text`, `confirmed`) plus the classic `answers` for servers that do not know `items`. What is marked is kept per `callId` (memory and `sessionStorage`), so redrawing the chat or reloading the page does not lose it; the kit never polls. A question that is not in the hook's live state (a form of an earlier turn that the host passes in `ChatView.messages`) is answered with `chat.answerPart(part, …)`; `ChatView` finds it by itself. The mock answers the keyword `formulario` with an example.
- Cancelling is `POST …/cancel`: closing the SSE connection does not cancel the turn (the server keeps it so it can be resumed). `ChatClient` is free as soon as it receives `done` (it does not wait for the server to close the connection) and, if the stream breaks, resumes up to 5 times in a row with exponential backoff (300 ms, doubling, capped at 5 s; `maxReconnects`/`reconnectDelayMs`); a stretch that brings new events resets the count.
- The proposal arrives as a full document (`proposal.document`) plus `changes[]` to display it; the server works on its own copy and the host locks editing during the turn.
- The host is the one that creates the server session, and the one that switches sessions if the context changes (for example another data connection: 409 `assistant.connectionChanged`).
- The error's "Retry": `ChatView` wires it by itself with `chat.retry(messageId)` / `chat.canRetry(messageId)` from `useChat`. `canRetry` is true only if the message is the **last** one of the conversation, carries a `retryable` error and no turn is in progress; `retry` resends the text of the user message that caused it (or, if the failed turn was the answer to a question, that answer —the `summary` of `answer`— as a normal message) as a **new turn** (document and context are read again from the host; `sessionId`, `task` and `options` are the hook's) **without duplicating the user's message**: the failed turn stays in the thread and the new answer is added after it. The kit does not model attachments in `send`, so they are not resent. After the click, focus moves to "Stop". Whoever uses `MessageList` alone must put `retryTurn`/`canRetry` in the `RendererContext` (for example `chat.retry` / `chat.canRetry`); without them the button does not appear. `ChatView` accepts `retryTurn`/`canRetry` props that replace the hook's (the host wins).

## Timeline and tool inspector

Additive fields of `chat-protocol/1` that the reducer keeps:

- `tool.completed.output` (JSON, or a string if it was not JSON) and `outputTruncated: true` (the server cuts at 16384 characters) go to `ToolPart.output` / `ToolPart.outputTruncated`. `tool.started.stepId` / `tool.completed.stepId` go to `ToolPart.stepId`.
- `step.started` (`stepId`, `name`, `label?`, `kind: llm|tool|step`, `attempt >= 1`, `detail?`) and `step.completed` (`stepId`, `ok`, `elapsedMs?`, `errorCode?`, `summary?` and, only for `llm`, `model?`, `inputTokens?`, `outputTokens?`, `costUsd?`) create and close the `agent` part (`AgentPart`: `id` = `stepId`, `status: running|ok|error`, `attempt`, `detail`, `elapsedMs`, `summary`, `errorCode`, `model`, `inputTokens`, `outputTokens`, `costUsd`). A retry (same `stepId`, higher `attempt`) reopens the node. When `done` arrives, the steps and tools still running become `error`.
- **Timeline** (`MessageList` + `toolGroup`): with any step (`step.*`) in the turn, a collapsible panel appears (open while running, collapsed when finished; if the user touches it, the user decides) with an ordered list of nodes, **also with a single node**. Tools with the `stepId` of a node hang from it (collapsible inside the node); the rest are drawn on their own. Without `step.*` or `stepId` everything renders as before (flat "N steps" panel). `ToolGroupPart` carries `entries` and `agentHeaders` for whoever replaces the renderer.
- **No class vocabulary**: the interface does not print "Agent", "Tool" or "Step" as a label. Each node is titled with its own description (`display`, see below; fallback `label ?? name`). Two distinct SVG icons remain as a visual aid (sparkle = workflow step, `kind: llm|step`; wrench = tool call, `kind: tool` and the tools), with `role="img"` and a neutral accessible name that can be overridden: `labels.iconStep` and `labels.iconCall`. `classAgent`, `classStep`, `classTool`, `countAgent(s)`, `countStep(s)` and `countTool(s)` are still accepted in `labels` (they compile) but **are not rendered**.
- **Node**: status icon (running with a spinning arc, still with `prefers-reduced-motion`; ok; error), type icon, title (`display`; while running the one from `*.started`, when finished the one from `*.completed`, which replaces it; without `display`, `label ?? name`), "attempt n", duration (live timer while running), `detail` in grey below (also while running), the **model, tokens and cost chip** on the node that carries them (`step.completed.model|inputTokens|outputTokens|costUsd`) and the result (`summary`) when finished. If every `llm` step carries tokens, the turn's separate `usage` line is not repeated; if any does not, it is kept.
- **Panel header** (no class words): while running, "Running: <title of the current node>" (the active tool wins over the step); when finished, "Completed · N actions · duration" (N = visible nodes, steps and tools; duration = sum of the top-level nodes; zeros are omitted) and, with failures, "· n with error". Labels `done`, `countAction`, `countActions`, `nowRunning` (all overridable; `toolsToggle` is `@deprecated` and unused).
- **Linear sequence inside the step box**: after its header and `detail`, each step draws, in order of arrival, the reasoning (dimmed; open if short, collapsed if longer than 280 characters), the tool rows (with the eye button if `toolInspector`) and the model's text (markdown); the `summary` closes the box. There is no collapsible "Calls" block. Text/reasoning events carry no `stepId`: a step owns the `thinking`/`text`/`tool` parts that come after it and before its close, and the reducer records that close in the optional field `AgentPart.endIndex` (`parts.length` at `step.completed`, or when the turn closes with the step still open); while running it absorbs everything, with nested steps the last opened one wins, and tools with a known `stepId` stay in their box even if they arrive after the close. Without `endIndex` a finished step owns only its tools. Text after the last close is shown as a message under the panel; if any step carries text, the panel does not collapse when finished. `showThinking`/`showToolCalls` apply inside the box. Mock: keyword `lineal`.
- **Legacy `phase` notice**: a `notice` with `code: "phase"` is drawn as an already finished node, with its name without underscores, instead of a raw line. The right thing is to emit `step.*` with `kind: "step"`.
- `agent` renderer (`AgentPart`, a step node; receives `part.tools`) registered in `defaultRenderers`; replace it with `createRenderers(defaultRenderers, { agent: Mine })`. `MessageList` puts the registry in use in `RendererContext.renderers` so that `toolGroup` finds it.
- **`toolInspector`** (boolean, default `false`) on `ChatView`, `MessageList` and `RendererContext`. When on, the tool row shows only status, title (its `display` if any, otherwise label/name), duration (and `errorCode` if it failed), with no inline arguments and no `summary` (the summary is only seen in the modal); the name is a link-styled button and there is also an icon-only button, and both open the same modal. It is **opt-in per project**: without it the row stays as always (arguments and summary). The icon button (`labels.toolInspect`, as `aria-label` and `title`) opens a modal (`role="dialog"`, `aria-modal`, focus trap, Esc and a click on the backdrop close it, focus is returned, vertical scroll) with the "Input" and "Output" sections. Own JSON viewer (no dependencies): collapsible objects and arrays, scalars colored with the variables `--atc-json-key|str|num|bool|null|punct` and `--atc-modal-bg|fg|border` (light by default; dark with `prefers-color-scheme` or `data-theme="dark"` on the document), long strings wrapped, copy button, plain text if it is not JSON. Output in progress: "running…"; failed tool: summary and error code; `outputTruncated`: a notice. The modal is mounted in `document.body` (portal). When off, the behaviour is the previous one. New labels, all overridable: `attempt`, `toolInspect`, `toolInspectorTitle`, `toolTechName`, `toolDisplayStart`, `toolDisplayEnd`, `toolInput`, `toolOutput`, `toolNoInput`, `toolNoOutput`, `toolOutputPending`, `toolOutputTruncated`, `toolFailed`, `copy`, `copied`, `close`, `jsonExpand`, `jsonCollapse`, `jsonKeys`, `jsonItems`.
- **`step.input`** (additive): event carrying what an `llm` step sends to the model (`input: { system?, user?, model?, tools? }`, plus `inputTruncated` if the server cut the texts). The reducer stores it in `AgentPart.input` / `AgentPart.inputTruncated` (a `step.input` without a previous `step.started` creates the agent). With `toolInspector` (and, if `feedbackLevel` is used, only at `detailed`: it is the heaviest and most sensitive), the header of an `llm` step that has `input` shows an eye button (`labels.stepInspect`) that opens a "Model input" modal with model, tools, system instructions and message (text viewer with copy; `stepInputTruncated` notice if it arrived cut). It may contain the client's data (real prompts): the server decides whether to emit it. New labels, overridable: `stepInspect`, `stepInspectorTitle`, `stepInputModel`, `stepInputSystem`, `stepInputUser`, `stepInputTools`, `stepInputTruncated`. Mock: keyword `entrada`.
- With `display`, the link and the row carry the `display` text; the technical name stays in the row's `title` and, in the modal, in a "Technical name" section next to the start and end `display` ("At start" / "At end"), above Input and Output.

```tsx
<ChatView chat={chat} toolInspector />
```

The modal's "Output" only appears if the server emits `tool.completed.output`; without it, the modal says "No output". A running tool without input still opens the modal, saying it is running.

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
| `minimal` | only the step row and its result |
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
2. **Model role.** An `LlmRole` (provider, model, system prompt, inference), built by hand or declared in `AITaskAgent:LlmProviders`.
3. **Tools.** Each tool must emit `ToolStartedEvent`/`ToolCompletedEvent`: tools that derive from `LlmTool` do it for you (an `ITool` written from scratch has to send them itself, as the MCP tool wrapper does).
4. **Flow.** An LLM step with tools and limits (a `BaseLlmStep` subclass in code, or `YamlLlmStep`, YAML tag `LlmStep`). `BaseLlmStep` sends the user's text as a literal `Prompt` (it does not render templates; `TemplateLlmStep` and `YamlLlmStep` do).
5. **Protocol mapping.** A mapper assigns each event a `type`, `turnId` and an increasing `seq`. Guaranteed order: `turn.start`, a mix of `text.delta`, `thinking.delta`, `step.*`, `tool.*`, `usage`, `notice`, and a close `(question?, proposal?, done)` or `(error, done)`.
6. **Endpoints.** `POST …/messages` (SSE), `POST …/cancel` and `GET …/turns/{turnId}/events` (resumption with `Last-Event-ID`, with a buffer of events with `seq`).

Real events are validated against `schema/chat-protocol.schema.json`.

## Customizing

```tsx
import { createRenderers, defaultRenderers } from "@aitaskagent/chat";

const renderers = createRenderers({ ...defaultRenderers, proposal: MyProposal }); // key = Part.type (plus `toolGroup`)
<ChatView chat={chat} renderers={renderers} labels={{ /* your own texts */ }} />
```

## `ChatView` slots (all optional)

`ChatView` can be completed without replacing it: `header` (content above the list: title, actions, notices), `messages` (messages drawn instead of `chat.state.messages`, for example a saved conversation plus those of the live turn), `emptyState` (replaces the `labels.empty` text when there are no messages), `toolbar` (between the list and the box), `composer` (a node or a function `({ send, cancel, busy, labels }) => node` that replaces the text box: attachments, character counter…) and `className` (added to `atc-chat`). Without any of them, the view is the usual one. Also `retryTurn`/`canRetry`, `feedbackLevel`, `toolInspector`, `showThinking`, `showToolCalls`, `markdown`, `noticeRenderers`, `renderers` and `labels` as described above.

## Zoomable viewers inside the chat (wheel, drag, touch)

A single rule: **the wheel scrolls the thread; zooming with the wheel needs Ctrl/Cmd** (a trackpad pinch arrives as Ctrl+wheel); dragging moves the drawing only when zoom is applied (the drawing overflows its frame); a vertical touch gesture scrolls the thread. Streamdown captures the wheel of the Mermaid block with `preventDefault`, always starts dragging, and sets `touch-action: none` inline; `TextPart` installs `useViewerGuards` (`src/viewerGuards.ts`) on the markdown container: capture-phase listeners that stop those events before they reach the block (`wheel` without Ctrl/Cmd, `pointerdown` without zoom) without cancelling the browser's scroll, and `chat.css` overrides `touch-action` and shows the "hand" cursor only when there is something to move. Tested with jsdom (`tests/viewer-guards.test.tsx`). Limitation: there are no +/− buttons or double click in the Mermaid block (Streamdown draws them with Tailwind classes the kit does not ship; the chat disables them with `controls={false}`).

## Markdown and Mermaid

The assistant's text is drawn with [Streamdown](https://github.com/vercel/streamdown) (no renderer of its own): it tolerates unclosed blocks while text is arriving and receives `isAnimating` (turn in progress and last part of the message). The host adds its own pieces **without replacing** the `text` renderer:

```tsx
import { loadMermaidPlugin } from "@aitaskagent/chat/mermaid"; // optional: requires installing @streamdown/mermaid
const [mermaid, setMermaid] = useState<DiagramPlugin | null>(null);
useEffect(() => { void loadMermaidPlugin().then(setMermaid); }, []);   // null if the package is not there
<ChatView chat={chat} markdown={{ plugins: mermaid ? { mermaid } : undefined, components: { /* a, code… */ }, rehypePlugins: [myCitation] }} />
```

- `markdown` (`MarkdownOptions`) also goes in `RendererContext.markdown` if `MessageList` is used directly. Fields: `plugins` (`mermaid`, `code`, `math`, `cjk`, `renderers`), `components`, `rehypePlugins` and `mermaidTheme` (`auto` by default: derived from the text color the chat inherits).
- **Optional Mermaid**: `@streamdown/mermaid` is `peerDependenciesMeta.optional`; `index.ts` does not import it (only `@aitaskagent/chat/mermaid` does, with a deferred `import()`). Without the plugin, a ```mermaid block stays a code block. Invalid diagram: a code block with the message (label `mermaidError`) and the source; never an empty gap. Unclosed block while streaming: not drawn until it closes.
- **Security** (the text comes from a model): raw HTML is shown as text, not interpreted; sanitizing is Streamdown's `rehype-sanitize` (GitHub schema) **without `img`**; `javascript:`/`data:` never reach the DOM; http(s)/mailto links with `rel="noopener noreferrer nofollow"`; Mermaid with `securityLevel: "strict"` forced. Your `rehypePlugins` run **after** sanitizing (they do not replace it, unlike passing them straight to Streamdown) and are responsible for what they generate. Tests: `tests/markdown.test.tsx`.
- Styles: Streamdown uses Tailwind classes the kit does not include; `chat.css` gives minimal styles with the `--atc-*` variables (`--atc-fg`, `--atc-border`, `--atc-bg-code`, `--atc-link`, `--atc-error`). Copy/download controls are disabled.
- `renderMarkdown(md, { components?, rehypePlugins? }): string` is **re-exported** with its usual signature: sanitized, synchronous HTML with the same pipeline as the `text` renderer (Streamdown with `react-dom/server`; no Mermaid, no images, raw HTML as text). `marked`/`dompurify` are no longer used. Test: `tests/agents.test.tsx`.

## Other options

- `ToolPart.input` is kept (`tool.started.input`) and the chip shows the arguments truncated (`.atc-tool-args`, full text in `title`).
- `UseChatOptions.options` is forwarded in `MessageRequest.options` and `AnswerRequest.options` (`send` and `answer`).
- `noticeRenderers` (`ChatView`/`MessageList`): `{ [code]: Renderer<NoticePart> }`; a notice whose `code` is not there uses `renderers.notice`.
- `react`/`react-dom` stay as peers and out of the bundle (so does `streamdown`).
- Consuming it as source: in the host's vitest/Vite, `streamdown` must resolve to the same copy of React (for example with `resolve.dedupe` and `test.server.deps.inline: [/streamdown/]`).

## Development and tests

```bash
npm run mock        # simulated server with one script per case (mock-server/); scripts are picked by a keyword of the message
npm run typecheck
npm test            # vitest: reducer, renderers and schema conformance (Ajv)
npm run build
```

`tests/conformance.test.ts` validates with Ajv every event of the simulated server and every body the client sends against `schema/chat-protocol.schema.json`. The mock's keywords are Spanish words (`texto`, `razonamiento`, `herramientas`, `agentes`, `lineal`, `entrada`, `informe`, `propuesta`, `pregunta`, `aprobacion`, …), as listed at the top of `mock-server/scripts.ts`.
