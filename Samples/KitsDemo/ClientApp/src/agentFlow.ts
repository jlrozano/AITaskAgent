// Pure state of the "Agentes" tab: the events of the session stream (GET /api/agents/sessions/{sid}/events) are reduced into
// (a) the thread, kept in the chat kit's own ChatState through its `chatReducer`, and (b) the flow panel (flows, processes,
// questions, tokens). Nothing here knows about React, fetch or EventSource: replaying the same events gives the same state,
// which is what makes a page reload in the middle of a flow harmless.
import { chatReducer, initialState as emptyChat, type ChatAction, type ChatMessage, type ChatState, type ServerEvent } from "@jlrozano/aitaskagent-chat";
// The texts this reducer writes into the thread (a closed question, the end of a flow) go in the language of the page at
// that moment; a later change of language does not rewrite them.
import { t, type Key } from "./i18n/index.ts";

// ---------------------------------------------------------------- contract (Samples/KitsDemo/README.md, «Pestaña Agentes»)

export interface AgentInfo { name: string; description: string }
export interface FlowOptionsEcho { wakePolicy: string; resultDelivery: string; maxConcurrentAgents: number; questionTimeoutSeconds: number; /** The rest deadline that applies to the flow. */ idleTimeoutSeconds?: number; /** How long the coordinator may run in one go before it closes the flow keeping its state. */ coordinatorTimeoutSeconds?: number }
/** Why a flow went to rest: it only waited for the user, or the coordinator's own time was up (then there may be no open question). */
export type FlowRestReason = "idle" | "timeout";
export type ProcessState = "running" | "queued" | "waitingUser" | "waitingCoordinator" | "completed" | "failed" | "cancelled";
export type QuestionTarget = "user" | "coordinator";
export type FlowEndReason = "completed" | "error" | "cancelled";
/** Where an agent comes from: the fixed catalog, created in this conversation, or kept in the library. */
export type AgentOrigin = "catalog" | "conversation" | "library";
/** An entry of the `/` space (GET /api/agents/slash, `command.unknown`, the data of `/help`), described in Spanish by the server. */
export interface SlashEntryInfo { kind: "command" | "skill" | "agent"; name: string; description: string; usage?: string | null; /** For agents: "catalog" | "library" | "conversation". */ group?: string | null }
/** An agent of the catalog in the data of `/agents`. */
export interface CatalogAgentInfo { name: string; description: string; tool: string }
/** The data of `/agents` (`agents.list`): the catalog, this conversation and the library (null: the flow has no library). */
export interface AgentListing { catalog: CatalogAgentInfo[]; conversation: CreatedAgentInfo[]; library: CreatedAgentInfo[] | null }
/** An agent beyond the catalog, as GET /state lists it (`createdAgents`) or `agent.created` announces it. */
export interface CreatedAgentInfo {
  name: string;
  description: string;
  origin: AgentOrigin;
  provider: string;
  model: string;
  /** The profile it names (then provider and model are empty), or absent when it names a provider and a model. */
  profile?: string | null;
  tools: string[];
  skills: string[];
  createdAt?: string;
  /** Why it cannot be launched now (its model or a tool is no longer allowed); null or absent when it can. */
  unavailable?: string | null;
  /** Only from `agent.created` (GET /state does not carry it). */
  systemPrompt?: string | null;
}

/**
 * A step of a plan of the principal (`run_plan`), as `plan.started` and a proposed plan carry it: an agent step (with the
 * process it runs as), or a block of steps in sequence (`steps`) or at the same time (`branches`).
 */
export interface PlanStepInfo { type: "AgentStep" | "GroupStep" | "ParallelStep"; id: string; agent?: string; task?: string; processId?: string; steps?: PlanStepInfo[]; branches?: PlanStepInfo[] }
/** A plan: its process, its title, the workflow it comes from (if any) and its tree of steps. */
export interface PlanInfo { processId: string; title: string; workflow?: string | null; root: PlanStepInfo }

/** LLM/tool traffic of the principal or of a subagent: chat-protocol/1 shapes without `turnId`/`seq`. */
export type InnerEvent =
  | { type: "text.delta"; text: string }
  | { type: "thinking.delta"; text: string }
  | { type: "tool.started"; callId: string; name: string; where?: "server" | "browser"; input?: unknown }
  | { type: "tool.completed"; callId: string; name: string; ok: boolean; elapsedMs?: number; summary?: string; output?: unknown; outputTruncated?: true; errorCode?: string }
  | { type: "usage"; provider?: string; model?: string; inputTokens: number; outputTokens: number };

interface Envelope { seq: number; ts: string; flowId: string }
/**
 * A text or reasoning delta the server joined with the next ones of its stream (log compaction): its `text` is all of them
 * and `to` is the `seq` of the last one. A delta of that stream at or below `to` is already in it.
 */
export interface Merged { to: number; count: number }

export type FlowEvent =
  | (Envelope & { type: "flow.started"; simulated: boolean; provider: string | null; model: string | null; profile: string | null; agents: AgentInfo[]; options: FlowOptionsEcho; /** Agent creation is on in this flow. */ creation?: boolean; /** The name of the agent creator, when there is one (it is not in `agents`). */ creator?: string | null })
  | (Envelope & { type: "user.message"; text: string; /** `resumed`: it woke up a flow at rest. */ delivery: "started" | "posted" | "resumed"; /** This message answers that question of the principal. */ questionId?: string })
  | (Envelope & { type: "principal.started"; activation: number })
  | (Envelope & { type: "principal.event"; activation: number; event: InnerEvent; merged?: Merged })
  | (Envelope & { type: "principal.completed"; activation: number; ok: boolean; error?: string; /** The activation ended asking the user. */ questionId?: string })
  | (Envelope & { type: "principal.question"; activation: number; questionId: string; question: string; /** 0 to 4 alternatives; free text is always valid. */ options: string[]; /** The plan it proposes (`run_plan` waiting for the user); absent or null otherwise. */ plan?: PlanInfo | null })
  | (Envelope & { type: "principal.question_timed_out"; questionId: string })
  | (Envelope & { type: "agent.started"; processId: string; agent: string; task: string; activation: number; origin?: AgentOrigin; /** The command of the user that launched it (`/create-agent`); null when the principal did. */ commandId?: string | null; /** The command `/name encargo` with which the user launched this agent directly; it reports to the principal as usual. */ launchCommandId?: string | null; /** A step of that plan (`p-N.M` of plan `p-N`); null otherwise. */ planId?: string | null; /** Its step id in the plan. */ planStep?: string | null })
  /** A plan of the principal started (the user confirmed it, or it needed no confirmation): its process is `processId`, agent `plan`. */
  | (Envelope & { type: "plan.started"; processId: string; title: string; workflow?: string | null; confirmed: boolean; plan: PlanInfo })
  | (Envelope & { type: "agent.event"; processId: string | null; agent: string; event: InnerEvent; merged?: Merged })
  | (Envelope & { type: "agent.question"; processId: string; agent: string; questionId: string; question: string; target: QuestionTarget; /** Alternatives offered (absent or empty: an open question); free text is always valid. */ options?: string[] })
  | (Envelope & { type: "user.answer"; processId: string; questionId: string; text: string })
  | (Envelope & { type: "agent.answered"; processId: string; agent: string; questionId: string; target: QuestionTarget })
  | (Envelope & { type: "agent.question_timed_out"; processId: string; agent: string; questionId: string; timeoutSeconds: number })
  | (Envelope & { type: "agent.completed"; processId: string; agent: string; status: "completed" | "failed" | "cancelled"; durationMs: number; error?: string })
  | (Envelope & { type: "flow.completed"; reason: FlowEndReason; error?: string })
  /** A command of the user (`/name args`) started; it runs aside, the principal does not see it. */
  | (Envelope & { type: "command.started"; commandId: string; command: string; arguments: string })
  /**
   * Its outcome: `code` (AgentCommandCodes of the package) with the values of its sentence in `args` and its structured
   * result in `data` (the entries of `/help`, the listing of `/agents`, the agent of `/create-agent`…). `message` is the
   * package's English text, for a code the client does not know; for `/create-agent`, the creator's answer.
   */
  | (Envelope & { type: "command.completed"; commandId: string; command: string; status: "succeeded" | "failed"; code: string; args: Record<string, string>; data: unknown; message: string | null; processId: string | null })
  /** `/name` that is neither a command nor a skill: nothing ran (`code` is `command.unknown`). */
  | (Envelope & { type: "command.unknown"; name: string; code: string; args: Record<string, string>; message: string | null; entries: SlashEntryInfo[] })
  /** Skills the user called with `/name` for that activation of the principal. */
  | (Envelope & { type: "skill.activated"; skills: string[]; activation: number | null })
  /** An agent created by the creator or kept in the library by `/save-agent` (`commandId` says which command, if any). */
  | (Envelope & { type: "agent.created"; agent: string; description: string; origin: AgentOrigin; provider: string; model: string; profile?: string | null; tools: string[]; skills: string[]; systemPrompt: string | null; processId: string | null; commandId: string | null })
  /** The flow saved its state and its run ended, the flow did not (`reason` absent = "idle"). Nothing of it arrives until `flow.resumed`. */
  | (Envelope & { type: "flow.hibernated"; reason?: FlowRestReason })
  | (Envelope & { type: "flow.resumed" })
  /** A file `create_download` stored for this session: the principal (`processId` null) or an agent created it. */
  | (Envelope & { type: "file.created"; fileId: string; name: string; size: number; url: string; processId?: string | null })
  | { type: "log.truncated"; seq: number; ts: string; firstSeq: number; reason: "trimmed" | "ahead" };

/** Every SSE event name of the contract: an EventSource only delivers named events to listeners of that name. */
export const FLOW_EVENT_TYPES = [
  "flow.started", "user.message", "principal.started", "principal.event", "principal.question", "principal.question_timed_out", "principal.completed", "agent.started", "agent.event",
  "agent.question", "user.answer", "agent.answered", "agent.question_timed_out", "agent.completed", "flow.completed", "flow.hibernated", "flow.resumed", "log.truncated",
  "command.started", "command.completed", "command.unknown", "skill.activated", "agent.created", "plan.started",
  "file.created",
] as const;

const KNOWN: ReadonlySet<string> = new Set(FLOW_EVENT_TYPES);

/** The `data:` of an SSE event as a contract event; null when it is not one (unknown type, broken JSON). */
export function parseFlowEvent(data: string): FlowEvent | null {
  try {
    const x = JSON.parse(data) as { type?: unknown; seq?: unknown };
    return typeof x === "object" && x !== null && typeof x.type === "string" && KNOWN.has(x.type) && typeof x.seq === "number" ? (x as FlowEvent) : null;
  } catch {
    return null;
  }
}

/** GET /state: the package snapshot in camelCase (the agent is `agentName` here, `agent` in the events). */
export interface ServerSnapshot {
  flowId: string;
  principalActivations: number;
  processes: { processId: string; agentName: string; task: string; state: ProcessState; activations: number; startedAt: string | null; endedAt: string | null; error: string | null }[];
  pendingQuestions: { flowId: string; processId: string; agentName: string; questionId: string; target: QuestionTarget; question: string; options?: string[]; askedAt: string }[];
}
export interface ServerState {
  sessionId: string;
  running: boolean;
  /** With `hibernated`, the flow at rest. */
  flowId: string | null;
  lastSeq: number;
  /** Of the flow in flight or, with `hibernated`, of the moment it went to rest. */
  snapshot: ServerSnapshot | null;
  /** There is a flow at rest (`running` is false then): it is not over, the next message or answer resumes it. */
  hibernated?: boolean;
  /** The open question of the principal, also with its flow over (`undefined`: a server that does not report it). */
  principalQuestion?: { flowId: string; questionId: string; question: string; options: string[]; askedAt: string; /** The plan it proposes (`run_plan`), as `principal.question` carries it. */ plan?: PlanInfo | null } | null;
  /** The agents of this conversation and of the library (`undefined`: a server without agent creation). */
  createdAgents?: CreatedAgentInfo[];
}

// ---------------------------------------------------------------- view state

export interface QuestionView {
  questionId: string;
  /** `callId` of the question card of the thread (also for coordinator questions, which have no card). */
  callId: string;
  question: string;
  target: QuestionTarget;
  /** `closed`: it stopped waiting without an answer (its process or its flow ended, or the server no longer lists it). */
  status: "pending" | "answered" | "timedOut" | "closed";
  askedSeq: number;
  /** Activations of the process when it asked: a later `agent.started` means it already went on. */
  atActivation: number;
}

/** The last question the principal asked the user (`ask_user`): a session has one open at most, and the next user message answers it. */
export interface PrincipalQuestionView {
  questionId: string;
  /** `callId` of its card of the thread. */
  callId: string;
  question: string;
  /** `closed`: the server no longer holds it open and its answer was never seen. */
  status: "pending" | "answered" | "timedOut" | "closed";
  askedSeq: number;
}

export interface ProcessView {
  key: string;
  /** null: traffic the server could not attribute to one process (several running at once of the same agent). */
  processId: string | null;
  agent: string;
  task?: string;
  state: ProcessState | null;
  activations: number;
  startedAt?: number;
  lastAt: number;
  endedAt?: number;
  durationMs?: number;
  error?: string;
  /** The server never closed it: the state was set when its flow ended. */
  inferredEnd?: boolean;
  questions: QuestionView[];
  /** Its live output (text, reasoning, tools) as one message of the chat kit, so the kit's own renderers draw it. */
  output: ChatMessage;
  tokensIn: number;
  tokensOut: number;
  /** Absent: an agent of the catalog (or a server that does not say). */
  origin?: AgentOrigin;
  /** Launched by a command of the user (`/create-agent`), not by the principal. */
  commandId?: string;
  /** With `commandId`: what the user wrote (`/create-agent …`), which says more than the task the coordinator built from it. */
  request?: string;
  /** Launched directly by the user with `/name encargo` (the id of that command); it reports to the principal, not to the thread. */
  launchCommandId?: string;
  /** A step of that plan (`p-N` of `p-N.M`). */
  planId?: string;
  /** Its step id in the plan. */
  planStep?: string;
  /** The process is a plan (agent `plan`): its tree of steps. */
  plan?: PlanInfo;
}

export interface FlowView {
  flowId: string;
  /** `flow.started` was seen (false: the log was trimmed and only later events arrived). */
  known: boolean;
  simulated: boolean;
  provider: string | null;
  model: string | null;
  profile: string | null;
  options: FlowOptionsEcho | null;
  agents: AgentInfo[];
  /** Agent creation is on in this flow. */
  creation: boolean;
  /** The agent creator's name, when the flow has one. */
  creator: string | null;
  startedAt: number;
  lastAt: number;
  endedAt?: number;
  running: boolean;
  /** At rest: neither running nor over. Thread, processes and open questions stay as they are until it is resumed or cancelled. */
  hibernated: boolean;
  /** Why it is at rest; null when it is not, or when only GET /state said so (it does not carry the reason). */
  restReason: FlowRestReason | null;
  reason?: FlowEndReason;
  error?: string;
  /** Highest activation of the principal seen. */
  activations: number;
  /** The activation in progress (between `principal.started` and `principal.completed`); null while the principal sleeps. */
  activeActivation: number | null;
  tokensIn: number;
  tokensOut: number;
  modelCalls: number;
  processes: ProcessView[];
  /** `usage` of each activation of the principal, held until it ends: the thread shows one line at the end of its message. */
  pendingUsage: Record<number, Extract<InnerEvent, { type: "usage" }>[]>;
}

export interface AgentFlowState {
  sid: string;
  /** Last `seq` applied: anything at or below it is a duplicate. */
  lastSeq: number;
  /** The thread, in the chat kit's own state. `busy` is always false here: the box stays enabled while a flow runs. */
  chat: ChatState;
  flows: FlowView[];
  /** Last `log.truncated` seen. */
  truncated: { firstSeq: number; reason: "trimmed" | "ahead" } | null;
  /**
   * Per stream of deltas (an activation of the principal, a process of an agent), the highest `seq` (or `merged.to`) whose
   * text is applied: a delta at or below it is already shown (it comes again inside a joined event after a reconnection).
   */
  streams: Record<string, number>;
  /** A GET /state answer waiting for the stream to reach its `lastSeq`. */
  check: ServerState | null;
  /** Answers this page sent and the server accepted, by `callId` (`agent.answered` does not carry the text). */
  answers: Record<string, string>;
  /** It outlives its flow: a cancellation does not answer it, only the next user message does. */
  principalQuestion: PrincipalQuestionView | null;
  /** The agents beyond the catalog: from GET /state, and from `agent.created` as they appear. */
  createdAgents: CreatedAgentInfo[];
  /** The plan each question of the principal proposed (`run_plan` waiting for the user), by the `callId` of its card. */
  questionPlans: Record<string, PlanInfo>;
}

export type AgentFlowAction =
  | { type: "reset"; sid: string }
  | { type: "sse"; sid: string; event: FlowEvent }
  | { type: "server.state"; sid: string; state: ServerState }
  | { type: "answer.accepted"; sid: string; callId: string; text: string }
  | { type: "answer.rejected"; sid: string; callId: string };

export function initialAgentFlow(sid: string): AgentFlowState {
  return { sid, lastSeq: 0, chat: emptyChat, flows: [], truncated: null, streams: {}, check: null, answers: {}, principalQuestion: null, createdAgents: [], questionPlans: {} };
}

// ---------------------------------------------------------------- ids

/** `callId` of a question card: flow, process and question, so the answer can be posted from the card alone. */
export function questionCallId(flowId: string, processId: string, questionId: string): string {
  return [flowId, processId, questionId].map(encodeURIComponent).join("|");
}
export function parseQuestionCallId(callId: string): { flowId: string; processId: string; questionId: string } | null {
  const p = callId.split("|");
  if (p.length !== 3) return null;
  try {
    return { flowId: decodeURIComponent(p[0]!), processId: decodeURIComponent(p[1]!), questionId: decodeURIComponent(p[2]!) };
  } catch {
    return null;
  }
}
/** `callId` of the card of a question of the principal: two fields, so it is never taken for one of a process (three). */
export function principalQuestionCallId(questionId: string): string {
  return `pq|${encodeURIComponent(questionId)}`;
}
export function isPrincipalQuestionCallId(callId: string): boolean {
  return callId.startsWith("pq|") && callId.split("|").length === 2;
}
const principalMessageId = (flowId: string, activation: number) => `a|${flowId}|${activation}`;
const questionPartId = (callId: string) => `question-${callId}`;

// ---------------------------------------------------------------- thread (chat kit)

/** The kit's reducer raises `busy` on `assistant.begin`; this tab owns it and keeps it down. */
function chat(c: ChatState, a: ChatAction): ChatState {
  const next = chatReducer(c, a);
  return next.busy ? { ...next, busy: false } : next;
}
const hasMessage = (c: ChatState, id: string) => c.messages.some((m) => m.id === id);
const ensureAssistant = (c: ChatState, id: string) => (hasMessage(c, id) ? c : chat(c, { type: "assistant.begin", id }));
/** Feeds one chat-protocol event to the message `id` with a synthetic envelope. */
function feed(c: ChatState, id: string, seq: number, event: Record<string, unknown>): ChatState {
  return chat(c, { type: "event", messageId: id, event: { ...event, turnId: id, seq } as unknown as ServerEvent });
}
/** A one-part assistant message (notice or error) that is already closed. */
function addClosed(c: ChatState, id: string, seq: number, event: Record<string, unknown>): ChatState {
  if (hasMessage(c, id)) return c;
  return feed(feed(ensureAssistant(c, id), id, seq, event), id, seq, { type: "done", reason: "completed" });
}
const hasQuestionCard = (c: ChatState, callId: string) => c.messages.some((m) => m.parts.some((p) => p.id === questionPartId(callId)));
function answeredText(c: ChatState, callId: string): string | undefined {
  const id = questionPartId(callId);
  for (const m of c.messages) for (const p of m.parts) if (p.id === id && p.type === "question") return p.answered;
  return undefined;
}
/** Marks the card of `callId` as answered; with `overwrite` false an answer already shown stays. */
function markAnswered(c: ChatState, callId: string, text: string, overwrite: boolean): ChatState {
  if (!overwrite && answeredText(c, callId) !== undefined) return c;
  return chat(c, { type: "question.answered", partId: questionPartId(callId), answer: text });
}

const PRINCIPAL_FAILED = "principal.failed";
const isPrincipalFailure = (p: ChatMessage["parts"][number]) => p.type === "error" && p.code === PRINCIPAL_FAILED;

/** JSON that arrives serialized inside a string is shown as JSON by the tool inspector. */
function normalize(e: InnerEvent): InnerEvent {
  if (e.type !== "tool.completed" || typeof e.output !== "string") return e;
  const t = e.output.trimStart();
  if (!t.startsWith("{") && !t.startsWith("[")) return e;
  try {
    return { ...e, output: JSON.parse(e.output) as unknown };
  } catch {
    return e;
  }
}

// ---------------------------------------------------------------- commands, skills and created agents in the thread

/** Codes of the notices this tab draws itself (`noticeRenderers`): their `message` is the JSON of the card. */
export const CARD = { command: "kd.command", agent: "kd.agent", unknown: "kd.unknown", skill: "kd.skill", plan: "kd.plan", file: "kd.file" } as const;

/** An agent created (or kept in the library) as its card shows it. */
export interface CreatedCard { agent: string; description: string; origin: AgentOrigin; provider: string; model: string; profile?: string | null; tools: string[]; skills: string[]; systemPrompt?: string | null }
/** A command of the user and, once it ended, its answer; `/create-agent` and `/save-agent` also carry the agent. */
export interface CommandCard { commandId: string; command: string; arguments: string; status: "running" | "succeeded" | "failed"; code?: string; args?: Record<string, string>; data?: unknown; message?: string | null; processId?: string | null; /** The last agent the command created (kept for older cards). */ created?: CreatedCard; /** Every agent the command created, in order (`/create-agent` of several). */ createdAll?: CreatedCard[] }
export interface UnknownCard { name: string; code?: string; args?: Record<string, string>; message?: string | null; entries: SlashEntryInfo[] }
export interface SkillCard { skills: string[] }
/** A plan of the principal in the thread; the state of each step comes from the processes of its flow. */
export interface PlanCard { flowId: string; processId: string; title: string; workflow?: string | null; confirmed: boolean; root: PlanStepInfo }

/** A file of `create_download` in the thread (`kd.file`; the chat tab's server sends the same fields in its `notice`). */
export interface FileCard { fileId: string; name: string; size: number; url: string; processId?: string | null }

/** One agent step of a plan as its card lists it: its number in the plan (1, 2, 1a, 1b, 1a.1…), its depth and whether it runs in parallel. */
export interface PlanRow { number: string; depth: number; parallel: boolean; agent: string; task: string; processId: string | null; stepId: string }

/** The agent steps of a plan in order, numbered as the confirmation question numbers them (AgentSession.Outline). */
export function planRows(root: PlanStepInfo): PlanRow[] {
  const rows: PlanRow[] = [];
  const walk = (step: PlanStepInfo, number: string, depth: number, parallel: boolean) => {
    if (step.type === "AgentStep") {
      rows.push({ number, depth, parallel, agent: step.agent ?? "?", task: step.task ?? "", processId: step.processId ?? null, stepId: step.id });
      return;
    }
    const children = (step.type === "ParallelStep" ? step.branches : step.steps) ?? [];
    children.forEach((child, i) => {
      if (step.type === "ParallelStep") walk(child, `${number || "1"}${i < 26 ? String.fromCharCode(97 + i) : `-${i + 1}`}`, depth + 1, true);
      else walk(child, number ? `${number}.${i + 1}` : String(i + 1), number ? depth + 1 : depth, false);
    });
  };
  walk(root, "", 0, false);
  return rows;
}

/**
 * The processes of a flow as the panel shows them: those of the principal in order, each plan followed by its steps (in
 * plan order) indented under it. A step whose plan is not known (trimmed log) stays at the top level.
 */
export function groupByPlan(processes: ProcessView[]): { process: ProcessView; steps: ProcessView[] }[] {
  const plans = new Set(processes.filter((p) => p.processId !== null && p.agent === "plan").map((p) => p.processId));
  const top = processes.filter((p) => !(p.planId && plans.has(p.planId)));
  return top.map((process) => {
    if (process.processId === null || !plans.has(process.processId)) return { process, steps: [] };
    const order = process.plan ? planRows(process.plan.root).map((r) => r.processId) : [];
    const rank = (p: ProcessView) => {
      const i = order.indexOf(p.processId);
      return i >= 0 ? i : order.length;
    };
    const steps = processes.filter((p) => p.planId === process.processId).sort((a, b) => rank(a) - rank(b) || (a.processId ?? "").localeCompare(b.processId ?? "", undefined, { numeric: true }));
    return { process, steps };
  });
}

const commandMessageId = (flowId: string, commandId: string) => `cmd|${flowId}|${commandId}`;

/** The card of a notice of this tab, or null when the text is not one. */
export function parseCard<T>(message: string): T | null {
  try {
    const x = JSON.parse(message) as unknown;
    return typeof x === "object" && x !== null ? (x as T) : null;
  } catch {
    return null;
  }
}

function cardOf<T>(c: ChatState, id: string, code: string): T | undefined {
  const part = c.messages.find((m) => m.id === id)?.parts.find((p) => p.type === "notice" && p.code === code);
  return part && part.type === "notice" ? (parseCard<T>(part.message) ?? undefined) : undefined;
}

/** The one-notice message `id` with this card: created closed the first time, its card replaced afterwards. */
function putCard(c: ChatState, id: string, seq: number, code: string, card: object): ChatState {
  const message = JSON.stringify(card);
  if (!hasMessage(c, id)) return addClosed(c, id, seq, { type: "notice", code, message });
  return { ...c, messages: c.messages.map((m) => (m.id === id ? { ...m, parts: m.parts.map((p) => (p.type === "notice" && p.code === code ? { ...p, message } : p)) } : m)) };
}

/** The list of GET /state, keeping the system prompts only `agent.created` brought. */
function withServerAgents(s: AgentFlowState, agents: CreatedAgentInfo[] | undefined): AgentFlowState {
  if (!agents) return s;
  const prompts = new Map(s.createdAgents.map((a) => [`${a.origin}|${a.name}`, a.systemPrompt]));
  return { ...s, createdAgents: agents.map((a) => ({ ...a, systemPrompt: a.systemPrompt ?? prompts.get(`${a.origin}|${a.name}`) ?? null })) };
}

// ---------------------------------------------------------------- flows and processes

const TERMINAL: ReadonlySet<string> = new Set(["completed", "failed", "cancelled"]);
const isTerminal = (s: ProcessState | null) => s !== null && TERMINAL.has(s);

function newFlow(flowId: string, at: number): FlowView {
  return { flowId, known: false, simulated: false, provider: null, model: null, profile: null, options: null, agents: [], creation: false, creator: null, startedAt: at, lastAt: at, running: true, hibernated: false, restReason: null, activations: 0, activeActivation: null, tokensIn: 0, tokensOut: 0, modelCalls: 0, processes: [], pendingUsage: {} };
}

function upFlow(s: AgentFlowState, flowId: string, at: number, f: (x: FlowView) => FlowView): AgentFlowState {
  const i = s.flows.findIndex((x) => x.flowId === flowId);
  const base = i >= 0 ? s.flows[i]! : newFlow(flowId, at);
  const next = f(at > base.lastAt ? { ...base, lastAt: at } : base);
  return { ...s, flows: i >= 0 ? s.flows.map((x, k) => (k === i ? next : x)) : [...s.flows, next] };
}

const processKey = (flowId: string, processId: string | null, agent: string) => (processId !== null ? `${flowId}|${processId}` : `${flowId}|?|${agent}`);

/** Upsert: any event of a process may be the first one seen (events of different actors arrive in no fixed order). */
function upProcess(flow: FlowView, processId: string | null, agent: string, at: number, f: (p: ProcessView) => ProcessView): FlowView {
  const key = processKey(flow.flowId, processId, agent);
  const i = flow.processes.findIndex((p) => p.key === key);
  const base: ProcessView = i >= 0 ? flow.processes[i]! : { key, processId, agent, state: processId !== null ? "running" : null, activations: 0, lastAt: at, questions: [], output: { id: key, role: "assistant", status: "streaming", parts: [] }, tokensIn: 0, tokensOut: 0 };
  const next = f(at > base.lastAt ? { ...base, lastAt: at } : base);
  return { ...flow, processes: i >= 0 ? flow.processes.map((p, k) => (k === i ? next : p)) : [...flow.processes, next] };
}

function feedOutput(m: ChatMessage, seq: number, event: Record<string, unknown>): ChatMessage {
  return chatReducer({ messages: [m], busy: false }, { type: "event", messageId: m.id, event: { ...event, turnId: m.id, seq } as unknown as ServerEvent }).messages[0]!;
}

const hasPending = (p: ProcessView, fromActivation = 0) => p.questions.some((q) => q.status === "pending" && q.atActivation >= fromActivation);
const waitingState = (target: QuestionTarget): ProcessState => (target === "user" ? "waitingUser" : "waitingCoordinator");

/** State of a process after one of its questions stops waiting (answered or timed out). */
function afterQuestion(p: ProcessView, q: QuestionView | undefined): ProcessState | null {
  if (isTerminal(p.state) || p.state === null) return p.state;
  const open = p.questions.find((x) => x.status === "pending" && x.questionId !== q?.questionId);
  if (open) return waitingState(open.target);
  // The process goes on in a new activation: until its `agent.started` arrives it waits for a worker slot.
  return q !== undefined && p.activations > q.atActivation ? "running" : "queued";
}

interface Asked { flowId: string; processId: string; agent: string; questionId: string; question: string; options: string[]; target: QuestionTarget; at: number; seq: number }

/** The alternatives of a question as the server sent them (absent: none). */
const optionsOf = (x: unknown): string[] => (Array.isArray(x) ? x.filter((o): o is string => typeof o === "string") : []);
/** The kit's question card, of the coordinator or of a subagent: buttons when it brings alternatives (free text is always valid), a text area otherwise. */
const questionCard = (callId: string, question: string, options: string[], header?: string) => ({ type: "question" as const, callId, kind: options.length > 0 ? ("choice" as const) : ("clarification" as const), question, ...(options.length > 0 ? { options } : {}), ...(header !== undefined ? { header } : {}) });

/** A question of a subagent: the process waits and, when it is for the user, the thread gets an answerable card of the kit. */
function addQuestion(s: AgentFlowState, a: Asked): AgentFlowState {
  const callId = questionCallId(a.flowId, a.processId, a.questionId);
  let status = "pending" as QuestionView["status"];
  let next = upFlow(s, a.flowId, a.at, (flow) =>
    upProcess(flow, a.processId, a.agent, a.at, (p) => {
      const old = p.questions.find((q) => q.questionId === a.questionId);
      // Known already (its `agent.answered` came first): only the text was missing.
      if (old) {
        status = old.status;
        return { ...p, questions: p.questions.map((q) => (q === old ? { ...q, question: a.question } : q)) };
      }
      if (isTerminal(p.state)) status = "closed";
      const q: QuestionView = { questionId: a.questionId, callId, question: a.question, target: a.target, status, askedSeq: a.seq, atActivation: p.activations };
      return { ...p, state: isTerminal(p.state) ? p.state : waitingState(a.target), questions: [...p.questions, q] };
    }),
  );
  if (a.target !== "user") return next;
  const id = `q|${callId}`;
  if (!hasMessage(next.chat, id)) {
    let c = ensureAssistant(next.chat, id);
    c = feed(c, id, a.seq, questionCard(callId, a.question, a.options, `${a.agent} · ${a.processId}`));
    c = feed(c, id, a.seq, { type: "done", reason: "question" });
    next = { ...next, chat: c };
  }
  if (status !== "pending") next = { ...next, chat: markAnswered(next.chat, callId, next.answers[callId] ?? t("flow.q.noLongerWaiting"), false) };
  return next;
}


/** Closes every pending question that `pick` selects: in the panel and, for the user ones, on its card. */
function closeQuestions(s: AgentFlowState, pick: (flow: FlowView, p: ProcessView, q: QuestionView) => boolean, text: string): AgentFlowState {
  const closed: QuestionView[] = [];
  const flows = s.flows.map((flow) => {
    let touched = false;
    const processes = flow.processes.map((p) => {
      if (!p.questions.some((q) => q.status === "pending" && pick(flow, p, q))) return p;
      touched = true;
      const questions = p.questions.map((q) => {
        if (q.status !== "pending" || !pick(flow, p, q)) return q;
        closed.push(q);
        return { ...q, status: "closed" as const };
      });
      const open = questions.find((q) => q.status === "pending");
      return { ...p, questions, state: isTerminal(p.state) || p.state === null ? p.state : open ? waitingState(open.target) : p.state };
    });
    return touched ? { ...flow, processes } : flow;
  });
  if (closed.length === 0) return s;
  let c = s.chat;
  for (const q of closed) if (q.target === "user") c = markAnswered(c, q.callId, text, false);
  return { ...s, flows, chat: c };
}

// ---------------------------------------------------------------- question of the principal


interface PrincipalAsked { questionId: string; question: string; options: string[]; /** The plan it proposes, if any. */ plan?: PlanInfo | null | undefined; seq: number; /** The message that gets the card. */ messageId: string; /** The message is only the card (the turn that asked was never seen). */ alone: boolean }

/** A question of the principal: its card goes in the turn that asked, after what it wrote, and takes the place of an earlier one still open. */
function askPrincipal(s: AgentFlowState, a: PrincipalAsked): AgentFlowState {
  // Known already (GET /state brought it before its event): its card is there.
  if (s.principalQuestion?.questionId === a.questionId) return s;
  const callId = principalQuestionCallId(a.questionId);
  let c = s.chat;
  if (s.principalQuestion?.status === "pending") c = markAnswered(c, s.principalQuestion.callId, t("flow.q.replaced"), false);
  c = feed(ensureAssistant(c, a.messageId), a.messageId, a.seq, questionCard(callId, a.question, a.options));
  if (a.alone) c = feed(c, a.messageId, a.seq, { type: "done", reason: "question" });
  const questionPlans = a.plan ? { ...s.questionPlans, [callId]: a.plan } : s.questionPlans;
  return { ...s, chat: c, questionPlans, principalQuestion: { questionId: a.questionId, callId, question: a.question, status: "pending", askedSeq: a.seq } };
}

/**
 * The open question of the principal against GET /state: one the stream never delivered (its event is older than what the
 * log keeps) gets its card, and one the server no longer holds open is closed. Anything asked after the snapshot is left alone.
 */
function contrastPrincipalQuestion(s: AgentFlowState, check: ServerState): AgentFlowState {
  const open = check.principalQuestion;
  const mine = s.principalQuestion;
  if (open === undefined || (mine !== null && mine.askedSeq > check.lastSeq)) return s;
  if (open === null) {
    if (mine?.status !== "pending") return s;
    return { ...s, chat: markAnswered(s.chat, mine.callId, t("flow.q.noLongerWaitingServer"), false), principalQuestion: { ...mine, status: "closed" } };
  }
  return askPrincipal(s, { questionId: open.questionId, question: open.question, options: optionsOf(open.options), plan: open.plan, seq: check.lastSeq, messageId: `q|${principalQuestionCallId(open.questionId)}`, alone: true });
}

// ---------------------------------------------------------------- deltas joined by the server

const isDelta = (e: InnerEvent) => e.type === "text.delta" || e.type === "thinking.delta";
/** The stream of a delta, as the server names it (an activation of the principal, a process of an agent). */
export const principalStream = (flowId: string, activation: number) => `${flowId}|p|${activation}`;
export const agentStream = (flowId: string, agent: string, processId: string | null) => `${flowId}|a|${agent}|${processId ?? ""}`;

/**
 * The client's one rule for joined deltas: per stream, a delta at or below the highest `seq` (or `merged.to`) already
 * applied is dropped. Returns the new map, or null when the delta is a repeat.
 */
function takeDelta(streams: Record<string, number>, stream: string, seq: number, merged: Merged | undefined): Record<string, number> | null {
  const applied = streams[stream];
  if (applied !== undefined && seq <= applied) return null;
  return { ...streams, [stream]: Math.max(seq, merged?.to ?? seq) };
}

// ---------------------------------------------------------------- events

function applyEvent(s: AgentFlowState, e: FlowEvent): AgentFlowState {
  if (e.type === "log.truncated") {
    // `ahead`: the server restarted and knows nothing of what is painted. Everything goes and the stream goes on from `firstSeq`;
    // the agents of the library live outside the log, so they stay until GET /state (read again after this event) says otherwise.
    if (e.reason === "ahead") return { ...initialAgentFlow(s.sid), lastSeq: e.firstSeq - 1, truncated: { firstSeq: e.firstSeq, reason: e.reason }, createdAgents: s.createdAgents };
    if (e.firstSeq - 1 <= s.lastSeq) return s;
    const text = t("flow.log.trimmed", { seq: e.firstSeq });
    return { ...s, lastSeq: e.firstSeq - 1, truncated: { firstSeq: e.firstSeq, reason: e.reason }, chat: addClosed(s.chat, `trunc|${e.firstSeq}`, e.seq, { type: "notice", code: "log.truncated", message: text }) };
  }
  if (e.seq <= s.lastSeq) return s;
  const parsed = Date.parse(e.ts);
  const at = Number.isNaN(parsed) ? (s.flows.at(-1)?.lastAt ?? 0) : parsed;
  const next = { ...s, lastSeq: e.seq };
  const { flowId, seq } = e;

  switch (e.type) {
    case "flow.started":
      return upFlow(next, flowId, at, (flow) => ({ ...flow, known: true, running: flow.reason === undefined, startedAt: at, simulated: e.simulated, provider: e.provider, model: e.model, profile: e.profile, options: e.options ?? null, agents: e.agents ?? [], creation: e.creation === true, creator: e.creator ?? null }));

    case "user.message": {
      const withFlow = upFlow(next, flowId, at, (flow) => flow);
      if (e.questionId === undefined) return { ...withFlow, chat: chat(withFlow.chat, { type: "user", id: `u${seq}`, text: e.text }) };
      // It answers the question of the principal: the text goes on its card, which is where the thread shows it (no bubble
      // of its own, that would repeat it right below). With no card to put it on (the question is older than what the log
      // keeps) it is a message like any other.
      const callId = principalQuestionCallId(e.questionId);
      const asked = withFlow.principalQuestion;
      const principalQuestion: PrincipalQuestionView = asked?.questionId === e.questionId ? { ...asked, status: "answered" } : asked?.status === "pending" ? asked : { questionId: e.questionId, callId, question: "", status: "answered", askedSeq: seq };
      return { ...withFlow, principalQuestion, chat: hasQuestionCard(withFlow.chat, callId) ? markAnswered(withFlow.chat, callId, e.text, true) : chat(withFlow.chat, { type: "user", id: `u${seq}`, text: e.text }) };
    }

    case "principal.started":
      // No message yet: an activation with nothing to show must not leave an empty bubble.
      return upFlow(next, flowId, at, (flow) => ({ ...flow, activations: Math.max(flow.activations, e.activation), activeActivation: e.activation }));

    case "principal.event": {
      const inner = normalize(e.event);
      let streams = next.streams;
      if (isDelta(inner)) {
        const taken = takeDelta(streams, principalStream(flowId, e.activation), seq, e.merged);
        if (taken === null) return next;
        streams = taken;
      }
      const withFlow = upFlow({ ...next, streams }, flowId, at, (flow) => {
        const seen = { ...flow, activations: Math.max(flow.activations, e.activation) };
        if (inner.type !== "usage") return seen;
        return { ...seen, tokensIn: flow.tokensIn + inner.inputTokens, tokensOut: flow.tokensOut + inner.outputTokens, modelCalls: flow.modelCalls + 1, pendingUsage: { ...flow.pendingUsage, [e.activation]: [...(flow.pendingUsage[e.activation] ?? []), inner] } };
      });
      if (inner.type === "usage") return withFlow;
      const id = principalMessageId(flowId, e.activation);
      return { ...withFlow, chat: feed(ensureAssistant(withFlow.chat, id), id, seq, inner) };
    }

    case "principal.question": {
      // The text of the question only travels here (never as `text.delta`), so the turn that asks shows it once, and an
      // activation that only asks has this card as its content.
      const withFlow = upFlow(next, flowId, at, (flow) => ({ ...flow, activations: Math.max(flow.activations, e.activation) }));
      return askPrincipal(withFlow, { questionId: e.questionId, question: e.question, options: optionsOf(e.options), plan: e.plan, seq, messageId: principalMessageId(flowId, e.activation), alone: false });
    }

    case "principal.question_timed_out": {
      const withFlow = upFlow(next, flowId, at, (flow) => flow);
      const callId = principalQuestionCallId(e.questionId);
      const asked = withFlow.principalQuestion;
      // Another question already took its place: only the card of the one that timed out is touched.
      const principalQuestion: PrincipalQuestionView = asked?.questionId === e.questionId ? { ...asked, status: "timedOut" } : asked?.status === "pending" ? asked : { questionId: e.questionId, callId, question: "", status: "timedOut", askedSeq: seq };
      return { ...withFlow, principalQuestion, chat: markAnswered(withFlow.chat, callId, t("flow.q.timedOut"), false) };
    }

    case "principal.completed": {
      const id = principalMessageId(flowId, e.activation);
      let usage: InnerEvent[] = [];
      const withFlow = upFlow(next, flowId, at, (flow) => {
        usage = flow.pendingUsage[e.activation] ?? [];
        const { [e.activation]: _flushed, ...rest } = flow.pendingUsage;
        return { ...flow, activations: Math.max(flow.activations, e.activation), activeActivation: flow.activeActivation === e.activation ? null : flow.activeActivation, pendingUsage: rest };
      });
      let c = withFlow.chat;
      if (!e.ok) c = feed(ensureAssistant(c, id), id, seq, { type: "error", code: PRINCIPAL_FAILED, message: e.error ?? t("flow.principal.failed") });
      if (!hasMessage(c, id)) return withFlow;
      for (const u of usage) c = feed(c, id, seq, u);
      return { ...withFlow, chat: feed(c, id, seq, { type: "done", reason: e.ok ? "completed" : "error" }) };
    }

    case "agent.started": {
      const command = e.commandId ? cardOf<CommandCard>(next.chat, commandMessageId(flowId, e.commandId), CARD.command) : undefined;
      const request = command?.command ? `/${command.command}${command.arguments ? ` ${command.arguments}` : ""}` : undefined;
      return upFlow(next, flowId, at, (flow) => {
        // A step of a known plan shows its own task (what the plan says), not the one the coordinator composed with the brief.
        const plan = e.planId ? flow.processes.find((x) => x.processId === e.planId)?.plan : undefined;
        const stepTask = plan ? planRows(plan.root).find((r) => r.processId === e.processId)?.task : undefined;
        return upProcess(flow, e.processId, e.agent, at, (p) => ({
          ...p,
          task: stepTask || e.task,
          ...(e.origin && e.origin !== "catalog" ? { origin: e.origin } : {}),
          ...(e.commandId ? { commandId: e.commandId } : {}),
          ...(e.launchCommandId ? { launchCommandId: e.launchCommandId } : {}),
          ...(request ? { request } : {}),
          ...(e.planId ? { planId: e.planId } : {}),
          ...(e.planStep ? { planStep: e.planStep } : {}),
          activations: Math.max(p.activations, e.activation),
          startedAt: p.startedAt === undefined ? at : Math.min(p.startedAt, at),
          // A question asked in this activation (its event came first) keeps the process waiting.
          state: isTerminal(p.state) || hasPending(p, e.activation) ? p.state : "running",
        }));
      });
    }

    case "plan.started": {
      // The plan's own process (its `agent.started` comes first) gets its tree, and the thread a card that follows its steps.
      const withFlow = upFlow(next, flowId, at, (flow) => upProcess(flow, e.processId, "plan", at, (p) => ({ ...p, plan: e.plan, task: p.task ?? e.title })));
      const card: PlanCard = { flowId, processId: e.processId, title: e.title, workflow: e.workflow ?? null, confirmed: e.confirmed, root: e.plan.root };
      return { ...withFlow, chat: putCard(withFlow.chat, `plan|${flowId}|${e.processId}`, seq, CARD.plan, card) };
    }

    case "agent.event": {
      const inner = normalize(e.event);
      let streams = next.streams;
      if (isDelta(inner)) {
        const taken = takeDelta(streams, agentStream(flowId, e.agent, e.processId), seq, e.merged);
        if (taken === null) return next;
        streams = taken;
      }
      return upFlow({ ...next, streams }, flowId, at, (flow) => {
        const usage = inner.type === "usage" ? inner : null;
        const counted = usage ? { ...flow, tokensIn: flow.tokensIn + usage.inputTokens, tokensOut: flow.tokensOut + usage.outputTokens, modelCalls: flow.modelCalls + 1 } : flow;
        return upProcess(counted, e.processId, e.agent, at, (p) => (usage ? { ...p, tokensIn: p.tokensIn + usage.inputTokens, tokensOut: p.tokensOut + usage.outputTokens } : { ...p, output: feedOutput(p.output, seq, inner) }));
      });
    }

    case "agent.question":
      return addQuestion(next, { flowId, processId: e.processId, agent: e.agent, questionId: e.questionId, question: e.question, options: optionsOf(e.options), target: e.target, at, seq });

    case "user.answer": {
      // The answer the server accepted, from the log: a page that did not send it (a reload, another tab) shows its text too.
      const callId = questionCallId(flowId, e.processId, e.questionId);
      return { ...next, answers: { ...next.answers, [callId]: e.text }, chat: markAnswered(next.chat, callId, e.text, true) };
    }

    case "agent.answered":
    case "agent.question_timed_out": {
      const status = e.type === "agent.answered" ? ("answered" as const) : ("timedOut" as const);
      const callId = questionCallId(flowId, e.processId, e.questionId);
      const target: QuestionTarget = e.type === "agent.answered" ? e.target : "user";
      const withFlow = upFlow(next, flowId, at, (flow) =>
        upProcess(flow, e.processId, e.agent, at, (p) => {
          const old = p.questions.find((q) => q.questionId === e.questionId);
          // Unknown question (its `agent.question` is still to come, or was trimmed): remembered as already resolved.
          const questions = old ? p.questions.map((q) => (q === old ? { ...q, status } : q)) : [...p.questions, { questionId: e.questionId, callId, question: "", target, status, askedSeq: seq, atActivation: p.activations }];
          const base = { ...p, questions };
          return { ...base, state: afterQuestion(base, old) };
        }),
      );
      const text = e.type === "agent.answered" ? (withFlow.answers[callId] ?? t("flow.q.answered")) : t("flow.q.agentTimedOut", { seconds: e.timeoutSeconds });
      return { ...withFlow, chat: markAnswered(withFlow.chat, callId, text, false) };
    }

    case "agent.completed": {
      const withFlow = upFlow(next, flowId, at, (flow) =>
        upProcess(flow, e.processId, e.agent, at, (p) => ({
          ...p,
          state: e.status,
          durationMs: e.durationMs,
          endedAt: at,
          ...(e.error ? { error: e.error } : {}),
          output: feedOutput(p.output, seq, { type: "done", reason: e.status === "completed" ? "completed" : e.status === "cancelled" ? "cancelled" : "error" }),
        })),
      );
      const key = processKey(flowId, e.processId, e.agent);
      return closeQuestions(withFlow, (_flow, p) => p.key === key, t("flow.q.processEnded", { state: stateLabel(e.status) }));
    }

    case "command.started": {
      const withFlow = upFlow(next, flowId, at, (flow) => flow);
      const id = commandMessageId(flowId, e.commandId);
      return { ...withFlow, chat: putCard(withFlow.chat, id, seq, CARD.command, { ...cardOf<CommandCard>(withFlow.chat, id, CARD.command), commandId: e.commandId, command: e.command, arguments: e.arguments, status: cardOf<CommandCard>(withFlow.chat, id, CARD.command)?.status ?? "running" }) };
    }

    case "command.completed": {
      const withFlow = upFlow(next, flowId, at, (flow) => flow);
      const id = commandMessageId(flowId, e.commandId);
      const old = cardOf<CommandCard>(withFlow.chat, id, CARD.command);
      const card: CommandCard = { arguments: "", ...old, commandId: e.commandId, command: e.command, status: e.status, code: e.code, args: e.args ?? {}, data: e.data ?? null, message: e.message, processId: e.processId };
      // A removal that worked: the agent leaves the list now (the server's next /state says the same).
      const gone = e.code === "library.removed" ? (e.args?.name ?? null) : null;
      return { ...withFlow, createdAgents: gone ? withFlow.createdAgents.filter((a) => !(a.name === gone && a.origin === "library")) : withFlow.createdAgents, chat: putCard(withFlow.chat, id, seq, CARD.command, card) };
    }

    case "command.unknown": {
      const withFlow = upFlow(next, flowId, at, (flow) => flow);
      return { ...withFlow, chat: putCard(withFlow.chat, `unk|${flowId}|${seq}`, seq, CARD.unknown, { name: e.name, code: e.code, args: e.args ?? {}, message: e.message ?? null, entries: e.entries ?? [] } satisfies UnknownCard) };
    }

    case "skill.activated": {
      const withFlow = upFlow(next, flowId, at, (flow) => flow);
      return { ...withFlow, chat: putCard(withFlow.chat, `skill|${flowId}|${e.activation ?? seq}`, seq, CARD.skill, { skills: e.skills ?? [] } satisfies SkillCard) };
    }

    case "file.created": {
      const withFlow = upFlow(next, flowId, at, (flow) => flow);
      const card: FileCard = { fileId: e.fileId, name: e.name, size: e.size, url: e.url, processId: e.processId ?? null };
      return { ...withFlow, chat: putCard(withFlow.chat, `file|${flowId}|${e.fileId}`, seq, CARD.file, card) };
    }

    case "agent.created": {
      const withFlow = upFlow(next, flowId, at, (flow) => flow);
      const agent: CreatedAgentInfo = { name: e.agent, description: e.description, origin: e.origin, provider: e.provider, model: e.model, profile: e.profile ?? null, tools: e.tools ?? [], skills: e.skills ?? [], createdAt: e.ts, unavailable: null, systemPrompt: e.systemPrompt };
      const createdAgents = [...withFlow.createdAgents.filter((a) => a.name !== e.agent), agent];
      const created: CreatedCard = { agent: e.agent, description: e.description, origin: e.origin, provider: e.provider, model: e.model, profile: e.profile ?? null, tools: agent.tools, skills: agent.skills, systemPrompt: e.systemPrompt };
      // Created by a command of the user: its card goes in the command's own message, with the creator's answer when it arrives.
      if (e.commandId) {
        const id = commandMessageId(flowId, e.commandId);
        const old = cardOf<CommandCard>(withFlow.chat, id, CARD.command);
        // A creator may create several agents: each one is added to the card (the same name again replaces its card).
        const createdAll = [...(old?.createdAll ?? (old?.created ? [old.created] : [])).filter((c) => c.agent !== e.agent), created];
        const card: CommandCard = { command: "", arguments: "", status: "running", ...old, commandId: e.commandId, created, createdAll };
        return { ...withFlow, createdAgents, chat: putCard(withFlow.chat, id, seq, CARD.command, card) };
      }
      return { ...withFlow, createdAgents, chat: putCard(withFlow.chat, `created|${flowId}|${seq}`, seq, CARD.agent, created) };
    }

    case "flow.hibernated":
      // Not an end: nothing is closed. Processes keep their state and the open cards stay open and answerable.
      return upFlow(next, flowId, at, (flow) => ({ ...flow, running: false, hibernated: true, restReason: e.reason === "timeout" ? "timeout" : "idle", activeActivation: null }));

    case "flow.resumed":
      // The same flow goes on: what follows (`user.message` or `user.answer`, then the usual traffic) lands on the same turns and processes.
      return upFlow(next, flowId, at, (flow) => (flow.reason === undefined ? { ...flow, running: true, hibernated: false, restReason: null } : flow));

    case "flow.completed": {
      let withFlow = upFlow(next, flowId, at, (flow) => ({
        ...flow,
        running: false,
        hibernated: false,
        restReason: null,
        reason: e.reason,
        endedAt: at,
        activeActivation: null,
        pendingUsage: {},
        ...(e.error ? { error: e.error } : {}),
        // Nothing else will come from this flow: a process the server never closed must not stay "working" forever.
        processes: flow.processes.map((p) => (isTerminal(p.state) || p.state === null ? (p.output.status === "streaming" ? { ...p, output: feedOutput(p.output, seq, { type: "done", reason: "completed" }) } : p) : { ...p, state: "cancelled" as const, inferredEnd: true, endedAt: at, output: feedOutput(p.output, seq, { type: "done", reason: "cancelled" }) })),
      }));
      withFlow = closeQuestions(withFlow, (flow) => flow.flowId === flowId, t("flow.q.flowEnded"));
      // Activations of the principal that were cut short close with the reason of the flow.
      let c = withFlow.chat;
      let cut = false;
      const prefix = `a|${flowId}|`;
      for (const m of c.messages) {
        if (m.status !== "streaming" || !m.id.startsWith(prefix)) continue;
        cut = true;
        c = feed(c, m.id, seq, { type: "done", reason: e.reason });
      }
      // The activation that a cancellation cuts arrives as a failed one (`ok: false`, "A task was canceled."): in a cancelled
      // flow that is the cancellation itself, not an error to show. Only the last activation can be the one that was cut.
      const lastIndex = e.reason === "cancelled" ? c.messages.findLastIndex((m) => m.id.startsWith(prefix)) : -1;
      const last = lastIndex >= 0 ? c.messages[lastIndex]! : undefined;
      if (last && last.parts.some(isPrincipalFailure)) {
        const parts = last.parts.filter((p) => !isPrincipalFailure(p));
        cut = cut || parts.length > 0;
        c = { ...c, messages: parts.length > 0 ? c.messages.map((m) => (m === last ? { ...m, parts, status: "cancelled" as const } : m)) : c.messages.filter((m) => m !== last) };
      }
      if (e.reason === "error") c = addClosed(c, `end|${flowId}`, seq, { type: "error", code: "flow.error", message: e.error ? t("flow.error.with", { error: e.error }) : t("flow.error") });
      else if (e.reason === "cancelled" && !cut) c = addClosed(c, `end|${flowId}`, seq, { type: "notice", code: "flow.cancelled", message: t("flow.cancelled") });
      return { ...withFlow, chat: c };
    }
  }
}

/**
 * Contrast with GET /state once the stream has reached its `lastSeq`: the question of the principal first (it belongs to the
 * session, not to the flow in flight), then the ones of the processes: a card the server no longer waits for is closed, a
 * pending question the stream never delivered gets its card and, when both are at the very same `seq`, a flow at rest is
 * marked as such and the states of the processes are taken from the snapshot (the only place where `queued` is a fact and
 * not a deduction).
 */
function reconcile(s: AgentFlowState): AgentFlowState {
  const check = s.check;
  if (!check || s.lastSeq < check.lastSeq) return s;
  let next: AgentFlowState = contrastPrincipalQuestion({ ...s, check: null }, check);
  // Running with no snapshot: the coordinator is not registered yet, so there is nothing to contrast.
  if (check.running && !check.snapshot) return next;
  const pending = check.snapshot?.pendingQuestions ?? [];
  const waiting = new Set(pending.map((q) => questionCallId(q.flowId, q.processId, q.questionId)));
  next = closeQuestions(next, (_flow, _p, q) => q.askedSeq <= check.lastSeq && !waiting.has(q.callId), t("flow.q.noLongerWaitingServer"));
  for (const q of pending) {
    const known = next.flows.some((flow) => flow.flowId === q.flowId && flow.processes.some((p) => p.processId === q.processId && p.questions.some((x) => x.questionId === q.questionId)));
    if (known) continue;
    const asked = Date.parse(q.askedAt);
    next = addQuestion(next, { flowId: q.flowId, processId: q.processId, agent: q.agentName, questionId: q.questionId, question: q.question, options: optionsOf(q.options), target: q.target, at: Number.isNaN(asked) ? 0 : asked, seq: check.lastSeq });
  }
  // At rest according to the server, at the very same `seq`: it is a fact even when `flow.hibernated` is older than what the log keeps.
  if (check.hibernated === true && check.flowId !== null && s.lastSeq === check.lastSeq) next = upFlow(next, check.flowId, 0, (flow) => (flow.reason === undefined ? { ...flow, running: false, hibernated: true, activeActivation: null } : flow));
  const snapshot = check.snapshot;
  if (!snapshot || s.lastSeq !== check.lastSeq || !next.flows.some((flow) => flow.flowId === snapshot.flowId)) return next;
  return upFlow(next, snapshot.flowId, 0, (flow) =>
    snapshot.processes.reduce(
      (acc, sp) =>
        upProcess(acc, sp.processId, sp.agentName, 0, (p) => {
          const started = sp.startedAt ? Date.parse(sp.startedAt) : NaN;
          return { ...p, state: sp.state, task: p.task ?? sp.task, activations: Math.max(p.activations, sp.activations), ...(p.startedAt === undefined && !Number.isNaN(started) ? { startedAt: started } : {}), ...(sp.error && !p.error ? { error: sp.error } : {}) };
        }),
      { ...flow, activations: Math.max(flow.activations, snapshot.principalActivations) },
    ),
  );
}

export function agentFlowReducer(state: AgentFlowState, action: AgentFlowAction): AgentFlowState {
  if (action.type === "reset") return initialAgentFlow(action.sid);
  // Late answers of a session that was left behind.
  if (action.sid !== state.sid) return state;
  switch (action.type) {
    case "sse":
      return reconcile(applyEvent(state, action.event));
    case "server.state":
      // The agents are not in the log: the list of the server is taken as it comes, whatever the stream has reached.
      return reconcile({ ...withServerAgents(state, action.state.createdAgents), check: action.state });
    case "answer.accepted":
      // The server took it: the card shows the text even if `agent.answered` already marked it without one.
      return { ...state, answers: { ...state.answers, [action.callId]: action.text }, chat: markAnswered(state.chat, action.callId, action.text, true) };
    case "answer.rejected":
      return closeQuestions(state, (_flow, _p, q) => q.callId === action.callId, t("flow.q.noLongerWaitingDot"));
  }
}

// ---------------------------------------------------------------- texts shared with the view

/** The text of each state of a process (i18n keys): see `stateLabel`. */
export const STATE_LABELS: Record<ProcessState, Key> = {
  running: "state.running",
  queued: "state.queued",
  waitingUser: "state.waitingUser",
  waitingCoordinator: "state.waitingCoordinator",
  completed: "state.completed",
  failed: "state.failed",
  cancelled: "state.cancelled",
};

/** The state of a process in the language of the page. */
export const stateLabel = (state: ProcessState): string => t(STATE_LABELS[state]);
