import { Suspense, createContext, lazy, useCallback, useContext, useEffect, useMemo, useRef, useState } from "react";
import { ChatView, MessageList, createRenderers, defaultRenderers, type ActivityItem, type ActivityStatus, type Labels, type MarkdownOptions, type NoticePart, type NoticeRenderers, type QuestionPart, type Renderer, type RendererContext, type RendererProps, type SlashEntry, type UseChat } from "@jlrozano/aitaskagent-chat";
import { loadRichMarkdown } from "@jlrozano/aitaskagent-chat/rich";
import { CARD, groupByPlan, stateLabel, isPrincipalQuestionCallId, parseCard, planRows, type AgentInfo, type AgentListing, type AgentOrigin, type CommandCard, type CreatedAgentInfo, type CreatedCard, type FlowView, type PlanCard, type PlanInfo, type PlanStepInfo, type PrincipalQuestionView, type ProcessState, type ProcessView, type QuestionView, type SkillCard, type SlashEntryInfo, type UnknownCard } from "./agentFlow.ts";
import { useAgentFlow, type ConnectionState, type FlowAlert } from "./useAgentFlow.ts";
import { IconClose, IconPlus, IconStop } from "./icons.tsx";
import { Workbench } from "./Workbench.tsx";
import { FileNotice, FilesContext, FilesList, deleteSessionFiles, useSessionFileLinks, useSessionFiles } from "./downloads.tsx";
import { formatDuration, formatNumber, type Key, type Translate } from "./i18n/index.ts";
import { useT } from "./i18n/react.tsx";
import { chatLabelsFor } from "./i18n/kitLabels.ts";
import { getJson } from "./api.ts";

// ---------------------------------------------------------------- plan graph (loaded on demand)

/** @xyflow/react and dagre come in their own chunk, the first time a plan is drawn. */
const PlanGraph = lazy(() => import("./planGraph/PlanGraph.tsx"));

/** The process selected from a graph: the side panel shows it (unfolded, scrolled to it and highlighted). */
interface ProcessFocus { selected: string | null; select: (processId: string) => void }
const ProcessFocusContext = createContext<ProcessFocus>({ selected: null, select: () => {} });

/** The plan each open question of the coordinator proposes, by the `callId` of its card. */
const QuestionPlansContext = createContext<Record<string, PlanInfo>>({});

/** The graph of a plan with the live state of its processes; a click on a step selects its process in the side panel. */
function PlanGraphView({ root, flow, over, label }: { root: PlanStepInfo; flow: FlowView | undefined; over: boolean; label: string }) {
  const focus = useContext(ProcessFocusContext);
  const { t } = useT();
  const processes = flow?.processes;
  const states = useMemo(() => Object.fromEntries((processes ?? []).filter((p) => p.processId !== null).map((p) => [p.processId!, p.state] as const)), [processes]);
  return (
    <Suspense fallback={<p className="kd-graph__loading kd-muted">{t("agents.graph.loading")}</p>}>
      <PlanGraph root={root} states={states} over={over} label={label} onSelectProcess={flow ? focus.select : undefined} selectedProcessId={focus.selected} />
    </Suspense>
  );
}

// ---------------------------------------------------------------- session id

/** The last session used in this browser: where a new tab starts. */
const SID_KEY = "kitsdemo.agents.sid";
/** The session of this tab (sessionStorage): a reload keeps it, and another tab never changes it. */
const TAB_SID_KEY = "kitsdemo.agents.tabSid";
/** The server only takes these (README, «Pestaña Agentes»); anything else answers 400 on every route of the session. */
const SID_PATTERN = /^[A-Za-z0-9._-]{1,80}$/;
const validSid = (x: string | null): x is string => x !== null && SID_PATTERN.test(x);

/**
 * `?sid=` of the URL (it opens that session in this tab and is not taken as the browser's last one: a shared link does not
 * move the other tabs), then the session this tab already had, then the last one of the browser, then a new one.
 */
function initialSid(): string {
  const fromUrl = new URLSearchParams(window.location.search).get("sid");
  if (validSid(fromUrl)) {
    sessionStorage.setItem(TAB_SID_KEY, fromUrl);
    return fromUrl;
  }
  const tab = sessionStorage.getItem(TAB_SID_KEY);
  const saved = localStorage.getItem(SID_KEY);
  const sid = validSid(tab) ? tab : validSid(saved) ? saved : crypto.randomUUID();
  sessionStorage.setItem(TAB_SID_KEY, sid);
  localStorage.setItem(SID_KEY, sid);
  return sid;
}

/**
 * A new session for this tab: the others keep theirs (they read their own sessionStorage on reload). A `?sid=` of the URL
 * named the session that was left, so it goes, and a reload stays in the new one.
 */
function freshSid(): string {
  const sid = crypto.randomUUID();
  sessionStorage.setItem(TAB_SID_KEY, sid);
  localStorage.setItem(SID_KEY, sid);
  const url = new URL(window.location.href);
  if (url.searchParams.has("sid")) {
    url.searchParams.delete("sid");
    window.history.replaceState(null, "", url);
  }
  return sid;
}

// ---------------------------------------------------------------- options of the next flow

interface AgentOptions {
  simulated: boolean;
  /** "" = the default profile of the saved configuration. */
  profile: string;
  wakePolicy: string;
  resultDelivery: string;
  maxConcurrentAgents: number;
  /** 0 = no time limit. */
  questionTimeoutSeconds: number;
  /** Seconds a flow may spend only waiting for the user before it goes to rest; 0 = the server's configuration. */
  idleTimeoutSeconds: number;
  /** Seconds the coordinator may run in one go before it closes the flow keeping its state; 0 = the one the server computes. */
  coordinatorTimeoutSeconds: number;
  /** View only, never sent: the strip of active subagents between the thread and the message box. */
  showActivity: boolean;
  /** Agent creation in the next flow (the agent creator, `launch_agent`, `/create-agent` and the other agent commands). */
  creation: boolean;
}

const OPTIONS_KEY = "kitsdemo.agents.options";
const baseOptions: AgentOptions = { simulated: true, profile: "", wakePolicy: "EachCompletion", resultDelivery: "Reference", maxConcurrentAgents: 4, questionTimeoutSeconds: 0, idleTimeoutSeconds: 0, coordinatorTimeoutSeconds: 0, showActivity: true, creation: true };

/** Only what the user changed is saved: the rest follows the defaults of the server catalog. */
function loadOptions(): Partial<AgentOptions> {
  try {
    const x = JSON.parse(localStorage.getItem(OPTIONS_KEY) ?? "{}") as Record<string, unknown>;
    return {
      ...(typeof x.simulated === "boolean" ? { simulated: x.simulated } : {}),
      // "role" is the name saved before profiles.
      ...(typeof x.profile === "string" ? { profile: x.profile } : typeof x.role === "string" ? { profile: x.role } : {}),
      ...(typeof x.wakePolicy === "string" ? { wakePolicy: x.wakePolicy } : {}),
      ...(typeof x.resultDelivery === "string" ? { resultDelivery: x.resultDelivery } : {}),
      ...(typeof x.maxConcurrentAgents === "number" ? { maxConcurrentAgents: x.maxConcurrentAgents } : {}),
      ...(typeof x.questionTimeoutSeconds === "number" ? { questionTimeoutSeconds: x.questionTimeoutSeconds } : {}),
      ...(typeof x.idleTimeoutSeconds === "number" ? { idleTimeoutSeconds: x.idleTimeoutSeconds } : {}),
      ...(typeof x.coordinatorTimeoutSeconds === "number" ? { coordinatorTimeoutSeconds: x.coordinatorTimeoutSeconds } : {}),
      ...(typeof x.showActivity === "boolean" ? { showActivity: x.showActivity } : {}),
      ...(typeof x.creation === "boolean" ? { creation: x.creation } : {}),
    };
  } catch {
    return {};
  }
}

interface AgentsCatalog {
  agents: AgentInfo[];
  defaults: { wakePolicy: string; resultDelivery: string; maxConcurrentAgents: number; maxTotalAgents: number; maxPrincipalActivations: number };
  /** Agent creation is allowed by the server's configuration (`KitsDemo:Agents:Creation:Enabled`). */
  creationAvailable?: boolean;
}
/** GET /api/chat/models: the profiles of the saved configuration (the same catalog the chat tab uses). */
interface ModelCatalog {
  defaultProfile: string;
  profiles: { name: string; provider: string; model: string }[];
}

// ---------------------------------------------------------------- formats

/** Numbers and times in the language of the page (the components that call these re-render when it changes). */
const nf = { format: (n: number) => formatNumber(n) };
const duration = (ms: number): string => formatDuration(ms);

/** A clock that only ticks while something is running. */
function useNow(active: boolean): number {
  const [now, setNow] = useState(() => Date.now());
  useEffect(() => {
    if (!active) return undefined;
    setNow(Date.now());
    const timer = window.setInterval(() => setNow(Date.now()), 500);
    return () => window.clearInterval(timer);
  }, [active]);
  return now;
}

// ---------------------------------------------------------------- active subagents

/** By process id (p-1, p-2…), whatever the order their first events arrived in; unattributed traffic goes last. */
const byProcessId = (processes: ProcessView[]) => [...processes].sort((a, b) => (a.processId === null ? 1 : b.processId === null ? -1 : a.processId.localeCompare(b.processId, undefined, { numeric: true })));

/** The states that are still alive; completed, failed and cancelled ones leave the strip. */
const ACTIVITY_STATUS: Partial<Record<ProcessState, ActivityStatus>> = { running: "running", queued: "queued", waitingCoordinator: "waiting", waitingUser: "attention" };

/**
 * The live processes of a flow that is running or at rest, as the kit's activity strip wants them. `skewMs` (server minus
 * local) puts the server's start times on the local clock; at rest nothing runs, so each clock stays where the flow stopped.
 */
function activityOf(flow: FlowView | undefined, skewMs: number, t: Translate): ActivityItem[] {
  if (!flow || (!flow.running && !flow.hibernated)) return [];
  return byProcessId(flow.processes).flatMap((p): ActivityItem[] => {
    const status = p.state !== null ? ACTIVITY_STATUS[p.state] : undefined;
    if (status === undefined || p.processId === null || p.state === null) return [];
    // Waiting: what it asked says more than its task.
    const target = status === "attention" ? "user" : status === "waiting" ? "coordinator" : null;
    const asked = target ? p.questions.findLast((q) => q.status === "pending" && q.target === target)?.question : undefined;
    const detail = asked || p.task;
    const time = p.startedAt === undefined ? {} : flow.hibernated ? { elapsedMs: Math.max(0, flow.lastAt - p.startedAt) } : { startedAt: p.startedAt - skewMs };
    const kind = agentKind(p, flow.creator, t);
    const shown = (kind ? `${kind} · ` : "") + (asked ? asked : (p.request ?? detail ?? ""));
    const tooltip = [`${p.agent} · ${p.processId} · ${stateLabel(p.state)}${kind ? ` · ${kind}` : ""}`, p.request ? t("agents.byYou", { request: p.request }) : p.task ? t("agents.task", { task: p.task }) : "", asked ? t("agents.question", { question: asked }) : ""].filter(Boolean).join("\n");
    return [{ id: p.key, title: p.agent, tag: p.processId, status, ...(shown ? { detail: shown } : {}), ...time, tooltip }];
  });
}

/** Short origin of an agent beyond the catalog, or of the agent creator; undefined for the catalog's own agents. */
const ORIGIN_SHORT: Record<AgentOrigin, Key> = { catalog: "origin.short.catalog", conversation: "origin.short.conversation", library: "origin.short.library" };
const ORIGIN_LONG: Record<AgentOrigin, Key> = { catalog: "origin.long.catalog", conversation: "origin.long.conversation", library: "origin.long.library" };
function agentKind(p: ProcessView, creator: string | null, t: Translate): string | undefined {
  if (creator !== null && p.agent === creator) return t("origin.creator");
  return p.origin && p.origin !== "catalog" ? t(ORIGIN_SHORT[p.origin]) : undefined;
}

// ---------------------------------------------------------------- thread


const KitQuestion = defaultRenderers.question as Renderer<QuestionPart>;

/** `callId` of the cards whose answer is on its way (`useAgentFlow().sending`): a renderer only gets the kit's own context. */
const SendingContext = createContext<ReadonlySet<string>>(new Set());

/**
 * The kit's question card with a line that says who asks: a subagent (`header` carries "agent · processId") or the
 * coordinator. While its answer is on its way the whole card is disabled (the kit only disables it with its own `busy`).
 */
function AgentQuestion(props: RendererProps<QuestionPart>) {
  const { callId, header: who } = props.part.question;
  const open = props.part.answered === undefined;
  const principal = isPrincipalQuestionCallId(callId);
  const sending = useContext(SendingContext).has(callId);
  const plan = useContext(QuestionPlansContext)[callId];
  const { t, rich } = useT();
  return (
    <div className="kd-agent-question" data-open={open} data-from={principal ? "principal" : "agent"}>
      {principal ? (
        <p className="kd-agent-question__who">{rich("agents.q.fromCoordinator", { who: <strong>{t("agents.q.coordinator")}</strong> })}{open ? t("agents.q.coordinatorWaits") : ""}</p>
      ) : who ? (
        <p className="kd-agent-question__who">{rich("agents.q.fromAgent", { who: <strong>{who}</strong> })}{open ? (props.part.question.options?.length ? t("agents.q.agentWaitsOptions") : t("agents.q.agentWaits")) : ""}</p>
      ) : null}
      {/* A plan proposed for confirmation: its graph before the options, while the question is open. */}
      {open && plan && (
        <details className="kd-plan__graph" open>
          <summary>{rich("agents.plan.proposedGraph", { id: <code>{plan.processId}</code> })}{plan.workflow ? <> · {rich("agents.plan.workflowInline", { workflow: <code>{plan.workflow}</code> })}</> : null}</summary>
          {/* Nothing of it runs yet: every step is pending and none has a process to show in the panel. */}
          <PlanGraphView root={plan.root} flow={undefined} over={false} label={t("agents.plan.proposedGraphAria", { id: plan.processId, title: plan.title })} />
        </details>
      )}
      <fieldset className="kd-agent-question__body" disabled={sending} aria-busy={sending}>
        <KitQuestion {...props} />
      </fieldset>
    </div>
  );
}

const renderers = createRenderers(defaultRenderers, { question: AgentQuestion });

/** What the cards of commands need beyond their own part: the mode of the next flow. */
interface AgentsUi { simulated: boolean }
const UiContext = createContext<AgentsUi>({ simulated: true });

/** The state a finished process had, as `process.finished` says it (`Completed`, `Failed`, `Cancelled`). */
const finished = (status: string | undefined) => {
  if (!status) return "?";
  const state = (status.charAt(0).toLowerCase() + status.slice(1)) as ProcessState;
  return state in STATE_KEYS ? stateLabel(state) : status;
};
const STATE_KEYS: Record<ProcessState, true> = { running: true, queued: true, waitingUser: true, waitingCoordinator: true, completed: true, failed: true, cancelled: true };

/**
 * The outcome of a command in the language of the demo, written from its `code` and `args` (AgentCommandCodes of the
 * package). Null for a code this page does not know: then its English `message` is shown as it comes. `help`,
 * `agents.list` and the codes of `/create-agent` are drawn from their `data` instead (see CommandNotice).
 */
function commandSentence(card: CommandCard, t: Translate): string | null {
  const a = card.args ?? {};
  const name = a.name ?? "?";
  const processId = a.processId ?? "?";
  const reason = a.reason ?? t("cmd.reason.default");
  switch (card.code) {
    case "library.removed": return t("cmd.library.removed", { name });
    case "library.notFound": return t("cmd.library.notFound", { name });
    case "library.exists": return t("cmd.library.exists", { name, bare: a.name ?? "" });
    case "library.saved": return t("cmd.library.saved", { name });
    case "library.rejected": return t("cmd.library.rejected", { name, reason });
    case "library.missing": return t("cmd.library.missing");
    case "conversation.notFound": return t("cmd.conversation.notFound", { name });
    case "creator.missing": return t("cmd.creator.missing");
    case "creator.limit": return t("cmd.creator.limit", { limit: a.limit ?? "?" });
    case "agent.launched": return t(a.status === "queued" ? "cmd.agent.launchedQueued" : "cmd.agent.launched", { name, processId });
    case "agent.unavailable": return t("cmd.agent.unavailable", { name, reason });
    case "command.notUserInvocable": return t(a.kind === "skill" ? "cmd.notUserInvocable.skill" : a.kind === "agent" ? "cmd.notUserInvocable.agent" : "cmd.notUserInvocable.command", { name });
    case "process.cancelled": return t("cmd.process.cancelled", { processId });
    case "process.notFound": return t("cmd.process.notFound", { processId });
    case "process.finished": return t("cmd.process.finished", { processId, state: finished(a.status) });
    case "command.usage": return t("cmd.usage", { usage: a.usage ?? `/${card.command}` });
    case "command.cancelled": return t("cmd.cancelled");
    case "command.closing": return t("cmd.closing");
    case "command.failed": return card.message ? t("cmd.failed.with", { message: card.message }) : t("cmd.failed");
    case "command.succeeded": return card.message || t("cmd.succeeded");
    default: return null;
  }
}

/** The kind of a `/` entry as the demo names it. */
const KIND_LABELS: Record<string, Key> = { command: "kind.command", skill: "kind.skill", agent: "kind.agent" };
const kindLabel = (kind: string, t: Translate) => (KIND_LABELS[kind] ? t(KIND_LABELS[kind]!) : kind);

const isEntries = (x: unknown): x is SlashEntryInfo[] => Array.isArray(x) && x.every((e) => typeof e === "object" && e !== null && typeof (e as SlashEntryInfo).name === "string");
const isListing = (x: unknown): x is AgentListing => typeof x === "object" && x !== null && Array.isArray((x as AgentListing).catalog) && Array.isArray((x as AgentListing).conversation);

/** `/help`: the entries of the flow that ran it, as its `data` brings them (described in Spanish by the server). */
function HelpList({ entries }: { entries: SlashEntryInfo[] }) {
  const { t } = useT();
  return (
    <dl className="kd-help">
      {entries.map((e) => (
        <div key={`${e.kind}:${e.name}`} className="kd-help__row">
          <dt><code>{e.usage ?? `/${e.name}`}</code> <span className="kd-kind" data-kind={e.kind}>{kindLabel(e.kind, t)}</span></dt>
          <dd>{e.description}</dd>
        </div>
      ))}
    </dl>
  );
}

const modelOf = (a: Pick<CreatedAgentInfo, "provider" | "model" | "profile">, t: Translate) => (a.provider === "simulated" ? t("agents.model.simulated") : a.profile && !a.provider ? t("agents.model.profile", { profile: a.profile }) : `${a.provider}/${a.model}`);

/** `/agents`: the catalog, this conversation and the library, from its `data`. */
function AgentsListing({ listing }: { listing: AgentListing }) {
  const { t } = useT();
  const sections: { title: string; items: { name: string; model?: string; description: string; unavailable?: string | null }[] | null }[] = [
    { title: t("agents.list.catalog"), items: listing.catalog.map((a) => ({ name: a.name, description: a.description })) },
    { title: t("agents.list.conversation"), items: listing.conversation.map((a) => ({ name: a.name, model: modelOf(a, t), description: a.description, unavailable: a.unavailable })) },
    { title: t("agents.list.library"), items: listing.library?.map((a) => ({ name: a.name, model: modelOf(a, t), description: a.description, unavailable: a.unavailable })) ?? null },
  ];
  return (
    <>
      {sections.map((section) => (
        <div key={section.title} className="kd-agents-list">
          <p className="kd-agents-list__title">{section.title}</p>
          {section.items === null ? <p className="kd-muted kd-cmd__text">{t("agents.list.noLibrary")}</p> : section.items.length === 0 ? <p className="kd-muted kd-cmd__text">{t("agents.list.none")}</p> : (
            <ul>
              {section.items.map((a) => (
                <li key={a.name}>
                  <code>{a.name}</code>{a.model ? <span className="kd-muted"> · {a.model}</span> : null} — {a.description}
                  {a.unavailable ? <span className="kd-error"> {t("agents.list.unavailable", { reason: a.unavailable })}</span> : null}
                </li>
              ))}
            </ul>
          )}
        </div>
      ))}
    </>
  );
}

const Chips = ({ items, empty }: { items: string[]; empty: string }) => (items.length === 0 ? <span className="kd-muted">{empty}</span> : <span className="kd-chips">{items.map((x) => <code key={x} className="kd-chip">{x}</code>)}</span>);

/** The card of an agent just created or kept in the library: what it is, what it got and its instructions (what it did not get, the creator says in its answer). */
function CreatedAgentCard({ created }: { created: CreatedCard }) {
  const { simulated } = useContext(UiContext);
  const { t, rich } = useT();
  const scripted = created.provider === "simulated";
  const prompt = created.systemPrompt?.trim();
  return (
    <article className="kd-agent-card" aria-label={t("agents.card.aria", { name: created.agent })}>
      <header className="kd-agent-card__head">
        <strong className="kd-agent-card__name">{created.agent}</strong>
        <span className="kd-origin" data-origin={created.origin}>{t(created.origin === "library" ? "agents.card.inLibrary" : "agents.card.inConversation")}</span>
      </header>
      <p className="kd-agent-card__desc">{created.description}</p>
      <dl className="kd-facts">
        <dt>{t("agents.card.model")}</dt>
        <dd>{scripted ? t("agents.card.scripted") : modelOf(created, t)}</dd>
        <dt>{t("agents.card.tools")}</dt>
        <dd><Chips items={created.tools} empty={t("agents.none.f")} /></dd>
        <dt>{t("agents.card.skills")}</dt>
        <dd><Chips items={created.skills} empty={t("agents.none.f")} /></dd>
      </dl>
      {scripted !== simulated && (
        <p className="kd-agent-card__note">{t(scripted ? "agents.card.onlySimulated" : "agents.card.onlyReal")}</p>
      )}
      {prompt && (
        <details className="kd-agent-card__prompt">
          <summary>{t("agents.card.instructions")} <span className="kd-muted">· {prompt.split("\n")[0]!.slice(0, 80)}{prompt.length > 80 ? "…" : ""}</span></summary>
          <pre>{prompt}</pre>
        </details>
      )}
      <p className="kd-agent-card__hint">{rich("agents.card.hint", { command: <code>/{created.agent} {t("agents.card.taskPlaceholder")}</code>, name: created.agent })}</p>
    </article>
  );
}

const COMMAND_STATUS: Record<CommandCard["status"], { label: Key; state: string }> = { running: { label: "cmd.status.running", state: "running" }, succeeded: { label: "cmd.status.succeeded", state: "completed" }, failed: { label: "cmd.status.failed", state: "failed" } };

/** A command of the user in the thread: its line, its state and, when it ended, its outcome drawn from its code and data. */
function CommandNotice({ part }: RendererProps<NoticePart>) {
  const card = parseCard<CommandCard>(part.message);
  const { t, rich } = useT();
  if (!card) return null;
  const status = COMMAND_STATUS[card.status];
  const message = card.message ?? "";
  const creating = card.code === "creator.created" || card.code === "creator.notCreated" || (card.status === "running" && card.command === "create-agent");
  // Every agent the command created; the names of its result when the cards did not arrive (a log trimmed before them).
  const createdAll = card.createdAll ?? (card.created ? [card.created] : []);
  const createdNames = createdAll.length > 0 ? createdAll.map((c) => c.agent) : (card.args?.names ?? card.args?.name ?? "").split(", ").filter((n) => n !== "");
  let body: React.ReactNode = null;
  if (card.status === "running") {
    body = <p className="kd-cmd__text kd-muted">{card.command === "create-agent" ? t("cmd.creating") : t("cmd.running")}</p>;
  } else if (card.code === "help" && isEntries(card.data)) {
    body = <HelpList entries={card.data} />;
  } else if (card.code === "agents.list" && isListing(card.data)) {
    body = <AgentsListing listing={card.data} />;
  } else if (!creating) {
    // A code this page does not know: the package's own text, as it comes.
    const text = commandSentence(card, t) ?? message;
    if (text) body = <p className="kd-cmd__text" data-code={card.code}>{text}</p>;
  }
  return (
    <div className="kd-cmd" data-status={card.status} data-code={card.code} role="group" aria-label={t("cmd.aria", { command: card.command })}>
      <p className="kd-cmd__head">
        <span className="kd-cmd__label">{t("cmd.label")}</span> <code>/{card.command}</code>
        {card.arguments ? <span className="kd-cmd__args" title={card.arguments}>{card.arguments}</span> : null}
        <span className="kd-badge" data-state={status.state}>{t(status.label)}</span>
      </p>
      {body}
      {card.code === "creator.created" && createdNames.length > 1 && (
        <p className="kd-cmd__text" data-code={card.code}>{rich("cmd.createdMany", { count: createdNames.length, names: createdNames.map((n, i) => <span key={n}>{i > 0 ? ", " : ""}<code>{n}</code></span>), usage: <code>{t("cmd.createdMany.usage")}</code> })}</p>
      )}
      {createdAll.map((c) => <CreatedAgentCard key={c.agent} created={c} />)}
      {card.code === "creator.notCreated" && <p className="kd-agent-card__warn" role="note"><strong>{t("cmd.notCreated")}</strong> {message}</p>}
      {card.code === "creator.created" && message && (
        <details className="kd-cmd__answer">
          <summary>{t("cmd.creatorAnswer")}</summary>
          <p className="kd-cmd__text">{message}</p>
        </details>
      )}
    </div>
  );
}

/** An agent the coordinator created by itself (it launched the creator): it lasts the conversation. */
function CreatedNotice({ part }: RendererProps<NoticePart>) {
  const card = parseCard<CreatedCard>(part.message);
  const { t } = useT();
  if (!card) return null;
  return (
    <div className="kd-cmd" data-status="succeeded" role="group" aria-label={t("created.aria", { name: card.agent })}>
      <p className="kd-cmd__head"><span className="kd-cmd__label">{t("created.label")}</span></p>
      <CreatedAgentCard created={card} />
    </div>
  );
}

/** `/name` that is neither a command nor a skill: nothing ran. */
function UnknownNotice({ part }: RendererProps<NoticePart>) {
  const card = parseCard<UnknownCard>(part.message);
  const { t, rich } = useT();
  if (!card) return null;
  // By its code; a server that sends another one gets its own text.
  const suggestion = card.args?.suggestion;
  const sentence = card.code === undefined || card.code === "command.unknown" ? t("unknown.sentence", { name: card.args?.name ?? card.name }) : (card.message ?? `/${card.name}`);
  return (
    <div className="kd-cmd" data-status="failed" role="group" aria-label={t("unknown.aria", { name: card.name })}>
      <p className="kd-cmd__head">
        <code>/{card.name}</code> <span className="kd-badge" data-state="failed">{t("unknown.badge")}</span>
      </p>
      <p className="kd-cmd__text" data-code={card.code}>{sentence}{suggestion ? <> {rich("unknown.suggestion", { command: <code className="kd-suggestion">/{suggestion}</code> })}</> : null}{card.entries.length > 0 ? ` ${t("unknown.youCanUse")}` : null}</p>
      {card.entries.length > 0 && (
        <span className="kd-chips">
          {card.entries.map((e) => <code key={`${e.kind}:${e.name}`} className="kd-chip" data-kind={e.kind} title={e.description}>/{e.name}</code>)}
        </span>
      )}
    </div>
  );
}

/** A skill the user called with `/name`: a discreet line before the answer that follows it. */
function SkillNotice({ part }: RendererProps<NoticePart>) {
  const card = parseCard<SkillCard>(part.message);
  const { rich } = useT();
  if (!card || card.skills.length === 0) return null;
  return (
    <p className="kd-skill-note" role="note">
      <span className="kd-skill-note__mark" aria-hidden="true" />{rich("skill.note", { count: card.skills.length, skills: <strong>{card.skills.join(", ")}</strong> })}
    </p>
  );
}

/** The flows of the session, for the cards of the thread that follow live state (a plan's steps): a renderer only gets its own part. */
const FlowsContext = createContext<FlowView[]>([]);

const FINAL_STATES: ReadonlySet<ProcessState> = new Set<ProcessState>(["completed", "failed", "cancelled"]);

/** A plan of the coordinator (`run_plan`): its steps in order, each with the state of its process as the stream brings it. */
function PlanNotice({ part }: RendererProps<NoticePart>) {
  const card = parseCard<PlanCard>(part.message);
  const flows = useContext(FlowsContext);
  const flow = card ? flows.find((f) => f.flowId === card.flowId) : undefined;
  const byId = new Map((flow?.processes ?? []).filter((p) => p.processId !== null).map((p) => [p.processId!, p] as const));
  const plan = card ? byId.get(card.processId) : undefined;
  const state: ProcessState = plan?.state ?? "running";
  const over = FINAL_STATES.has(state);
  // The graph is expanded while the plan runs (and stays so when it ends); a plan drawn already over starts folded.
  const [graphOpen, setGraphOpen] = useState(!over);
  const { t, rich } = useT();
  if (!card) return null;
  const rows = planRows(card.root);
  return (
    <div className="kd-cmd kd-plan" data-status={state} role="group" aria-label={t("plan.aria", { id: card.processId, title: card.title })}>
      <p className="kd-cmd__head">
        <span className="kd-cmd__label">{t("plan.label")}</span> <code>{card.processId}</code> <strong className="kd-plan__title">{card.title}</strong>
        <span className="kd-badge" data-state={state}>{stateLabel(state)}</span>
      </p>
      <p className="kd-plan__note kd-muted">
        {card.workflow ? <>{rich("plan.workflow", { workflow: <code>{card.workflow}</code> })} </> : null}
        {card.confirmed ? `${t("plan.confirmed")} ` : null}{t("plan.note")}
      </p>
      <details className="kd-plan__graph" open={graphOpen} onToggle={(e) => setGraphOpen(e.currentTarget.open)}>
        <summary>{t(over ? "plan.graph" : "plan.graphLive")}</summary>
        {graphOpen && <PlanGraphView root={card.root} flow={flow} over={over} label={t("plan.graphAria", { id: card.processId, title: card.title })} />}
      </details>
      <ol className="kd-plan__steps">
        {rows.map((r) => {
          const step = r.processId ? byId.get(r.processId) : undefined;
          const st = step?.state ?? null;
          return (
            <li key={r.stepId} className="kd-plan__step" data-state={st ?? (over ? "skipped" : "pending")} data-parallel={r.parallel} style={{ paddingInlineStart: `${r.depth * 1.5}rem` }}>
              <span className="kd-plan__num">{r.number}</span>
              <strong className="kd-plan__agent">{r.agent}</strong>
              {r.parallel && <span className="kd-plan__par">{t("plan.parallel")}</span>}
              <span className="kd-plan__task" title={r.task}>{r.task}</span>
              {r.processId && <code className="kd-plan__pid">{r.processId}</code>}
              <span className="kd-badge" data-state={st ?? "idle"}>{st ? stateLabel(st) : t(over ? "plan.status.skipped" : "plan.status.pending")}</span>
            </li>
          );
        })}
      </ol>
      {plan?.error && <p className="kd-proc__error kd-error">{plan.error}</p>}
    </div>
  );
}

const noticeRenderers: NoticeRenderers = { [CARD.command]: CommandNotice, [CARD.agent]: CreatedNotice, [CARD.unknown]: UnknownNotice, [CARD.skill]: SkillNotice, [CARD.plan]: PlanNotice, [CARD.file]: FileNotice };

const noop = () => {};

export function AgentsDemo() {
  const { t, lang, rich: richT } = useT();
  const [sid, setSid] = useState(initialSid);
  const [saved, setSaved] = useState<Partial<AgentOptions>>(loadOptions);
  const [catalog, setCatalog] = useState<AgentsCatalog | null>(null);
  const [models, setModels] = useState<ModelCatalog | null>(null);
  const [rich, setRich] = useState<MarkdownOptions>({});

  useEffect(() => {
    void getJson<AgentsCatalog>("/api/agents/catalog").then(setCatalog);
    void getJson<ModelCatalog>("/api/chat/models").then(setModels);
    void loadRichMarkdown().then(setRich);
  }, []);
  useEffect(() => localStorage.setItem(OPTIONS_KEY, JSON.stringify(saved)), [saved]);

  const options = useMemo<AgentOptions>(() => {
    const d = catalog?.defaults;
    return { ...baseOptions, ...(d ? { wakePolicy: d.wakePolicy, resultDelivery: d.resultDelivery, maxConcurrentAgents: d.maxConcurrentAgents } : {}), ...saved };
  }, [catalog, saved]);
  const patch = useCallback((p: Partial<AgentOptions>) => setSaved((s) => ({ ...s, ...p })), []);

  // `options` of POST /messages. The profile only travels in real mode, and only when one was chosen.
  const requestOptions = useMemo<Record<string, unknown>>(
    () => ({
      simulated: options.simulated,
      ...(!options.simulated && options.profile ? { profile: options.profile } : {}),
      wakePolicy: options.wakePolicy,
      resultDelivery: options.resultDelivery,
      maxConcurrentAgents: options.maxConcurrentAgents,
      questionTimeoutSeconds: options.questionTimeoutSeconds,
      idleTimeoutSeconds: options.idleTimeoutSeconds,
      coordinatorTimeoutSeconds: options.coordinatorTimeoutSeconds,
      creation: options.creation,
    }),
    [options],
  );

  // The `/` menu of the box: what a flow started now with these options can call (the commands of agent creation only with it on).
  const creationOn = options.creation && catalog?.creationAvailable !== false;
  const ui = useMemo<AgentsUi>(() => ({ simulated: options.simulated }), [options.simulated]);

  const flow = useAgentFlow({ sid, options: requestOptions });
  const { state, alert } = flow;

  // ... and the agents it can launch with /nombre: those of the catalog, of the library and of this conversation, read again
  // when the agents of the session change (a creation, a removal). The kit gets the raw kind and group and titles the sections itself.
  const agentsKey = state.createdAgents.map((a) => `${a.origin}:${a.name}:${a.unavailable ?? ""}`).join("|");
  const [slash, setSlash] = useState<SlashEntry[]>([]);
  useEffect(() => {
    let live = true;
    void getJson<{ entries: SlashEntry[] }>(`/api/agents/slash?creation=${creationOn}&sid=${encodeURIComponent(sid)}`).then(
      (r) => live && setSlash(r?.entries ?? []),
    );
    return () => {
      live = false;
    };
    // `lang`: the server describes the entries in the language of the request.
  }, [creationOn, sid, agentsKey, lang]);
  const threadRef = useRef<HTMLDivElement>(null);

  // The files of create_download: listed again whenever one more card of a file reaches the thread.
  const fileCards = useMemo(() => state.chat.messages.reduce((n, m) => n + m.parts.filter((p) => p.type === "notice" && p.code === CARD.file).length, 0), [state.chat.messages]);
  const files = useSessionFiles(sid, fileCards);
  // The links the model writes to them get this session's sid when followed.
  useSessionFileLinks(threadRef, sid);

  // A step of a graph selects its process: the panel unfolds, scrolls to it and highlights it.
  const [focused, setFocused] = useState<{ processId: string; at: number } | null>(null);
  const focus = useMemo<{ selected: string | null; select: (processId: string) => void }>(() => ({ selected: focused?.processId ?? null, select: (processId) => setFocused({ processId, at: Date.now() }) }), [focused]);
  const hasThread = state.chat.messages.length > 0;

  // The kit follows the end of the thread by itself, but it was written for one turn per POST. Two things of this mode make it
  // let go, and both are handled here from outside: (1) the list changes height when the line above the box appears or goes, and
  // (2) the user clicks inside the list (answers a card) while content keeps arriving, which the kit reads as "scrolled up".
  const threadAtEnd = useRef(true);
  useEffect(() => {
    const list = threadRef.current?.querySelector(".atc-messages");
    if (!list || typeof ResizeObserver === "undefined") return undefined;
    const onScroll = () => {
      threadAtEnd.current = list.scrollHeight - list.scrollTop - list.clientHeight <= 48;
    };
    list.addEventListener("scroll", onScroll, { passive: true });
    let height = list.clientHeight;
    const observer = new ResizeObserver(() => {
      if (list.clientHeight === height) return;
      height = list.clientHeight;
      if (threadAtEnd.current) list.scrollTop = list.scrollHeight;
    });
    observer.observe(list);
    return () => {
      list.removeEventListener("scroll", onScroll);
      observer.disconnect();
    };
  }, [hasThread]);
  /** Keeps the thread at its end for a moment: after answering a card, like the kit does after sending a message. */
  const pinThreadEnd = useCallback((ms: number) => {
    const until = performance.now() + ms;
    const tick = () => {
      const list = threadRef.current?.querySelector(".atc-messages");
      if (list && list.scrollHeight - list.scrollTop - list.clientHeight > 1) list.scrollTop = list.scrollHeight;
      if (performance.now() < until) requestAnimationFrame(tick);
    };
    requestAnimationFrame(tick);
  }, []);
  // Stable identity (the hook's own `answerPart` is): a new one per event would repaint every message at every token.
  const answerInFlow = flow.chat.answerPart;
  const answerPart = useCallback<UseChat["answerPart"]>(
    async (part, answer, summary) => {
      pinThreadEnd(1200);
      await answerInFlow(part, answer, summary);
    },
    [answerInFlow, pinThreadEnd],
  );
  const chat = useMemo<UseChat>(() => ({ ...flow.chat, answerPart }), [flow.chat, answerPart]);
  const current = state.flows.at(-1);
  const running = current?.running === true;
  // At rest: neither running nor over. It can be written to and its cards answered as usual; either resumes it.
  const resting = current?.hibernated === true;
  const waitingForUser = current ? current.processes.reduce((n, p) => n + p.questions.filter((q) => q.status === "pending" && q.target === "user").length, 0) : 0;
  // The open question of the coordinator, whatever the state of its flow: the next message answers it.
  const asked = state.principalQuestion?.status === "pending" ? state.principalQuestion : null;

  const activity = useMemo(() => (options.showActivity ? activityOf(current, flow.clockSkewMs, t) : undefined), [options.showActivity, current, flow.clockSkewMs, t]);
  const markdown = useMemo<MarkdownOptions>(() => ({ ...rich, mermaidViewer: { toolbar: true, defaultTheme: "colorful", persistKey: "kitsdemo.mermaidTheme" }, prettyJson: true, codeMaxHeight: "24rem" }), [rich]);
  const asking = asked !== null;
  // At rest with no card to answer (the coordinator's time was up): the message is the only thing that resumes the flow.
  const restingAlone = resting && waitingForUser === 0;
  // The kit's strip counts generic items («3 en curso»): here they are subagents.
  // The kit ships Spanish texts: in English its whole set goes first.
  const kitLabels = useMemo<Labels>(() => chatLabelsFor(lang), [lang]);
  const labels = useMemo<Partial<Labels>>(() => ({ ...kitLabels, activityWaiting: t("agents.activity.waiting"), activityCountOne: t("agents.activity.one"), activityCountMany: t("agents.activity.many"), placeholder: t(asking ? "agents.ph.answer" : restingAlone ? "agents.ph.resume" : resting ? "agents.ph.resting" : running ? "agents.ph.running" : "agents.ph.idle") }), [kitLabels, t, asking, restingAlone, resting, running]);

  // The live output of each process is drawn by the kit's own renderers, outside any ChatView.
  const outputCtx = useMemo<RendererContext>(() => ({ labels: kitLabels, busy: false, applyProposal: noop, discardProposal: noop, answerQuestion: noop, markdown, toolInspector: true }), [kitLabels, markdown]);

  const newSession = () => {
    // The flow of the session that is left would go on in the server (waiting for an answer nobody will give), and one at
    // rest would keep its saved state until the session expires: either is cancelled (the request goes to the old sid).
    if (running || resting) void flow.cancelFlow();
    // Its files go with it (they would expire anyway, 24 h after their last use).
    deleteSessionFiles(sid);
    setFocused(null);
    setSid(freshSid());
  };

  const flowActive = running || resting;
  const hint = asking ? (
    <>
      <strong>{resting ? `${t("agents.hint.restingShort")} ` : ""}{t("agents.hint.asking")}</strong> {t(resting ? "agents.hint.askingBodyResting" : "agents.hint.askingBody")}
      {waitingForUser > 0 ? <strong> {t("agents.hint.alsoAgents", { count: waitingForUser })}</strong> : null}
    </>
  ) : restingAlone ? (
    <>
      <strong>{t("agents.hint.resting")}</strong> {t("agents.hint.restingAlone")}
    </>
  ) : resting ? (
    <>
      <strong>{t("agents.hint.resting")}</strong> {t("agents.hint.restingCards", { count: waitingForUser })}
    </>
  ) : running ? (
    <>
      {t("agents.hint.running")}
      {waitingForUser > 0 ? <strong> {t("agents.hint.waitingQuestions", { count: waitingForUser })}</strong> : null}
    </>
  ) : null;
  const bar = (alert || hint || flowActive) && (
    <div className="kd-agents-bar">
      {alert && <AlertLine alert={alert} onRetry={alert.retry ?? (alert.retryText !== undefined ? () => void chat.send(alert.retryText!) : undefined)} onClose={flow.dismissAlert} />}
      {(hint || flowActive) && (
        <div className="kd-flowline" data-state={asking ? "asking" : resting ? "resting" : "running"}>
          <span className="kd-flowline__dot" aria-hidden="true" />
          <p className="kd-agents-hint">{hint}</p>
          {/* The kit's own stop button only shows while its `busy` is up, and here the box must stay usable during a flow: this one stops the flow (and its subagents) the same way. */}
          {flowActive && (
            <button type="button" className="kd-cancel" onClick={() => void flow.cancelFlow()} title={t(resting ? "agents.cancel.restingHint" : "agents.cancel.hint")}>
              <IconStop />{t("agents.cancel")}
            </button>
          )}
        </div>
      )}
    </div>
  );

  const agentNames = (catalog?.agents ?? []).map((a) => a.name);
  const sample = t("agents.sample");
  const createSample = t("agents.createSample");
  const empty = (
    <div className="kd-empty kd-agents-empty">
      <p>{t("agents.empty.intro", { agents: agentNames.length > 0 ? ` (${agentNames.join(", ")})` : "" })}</p>
      <p>
        {richT("agents.empty.try", { sample: <button type="button" className="kd-link" onClick={() => void chat.send(sample)}>{t("agents.quoted", { text: sample })}</button> })}
      </p>
      {slash.length > 0 && (
        <p>
          {richT("agents.empty.slash", { slash: <code>/</code>, usage: <code>{t("agents.empty.usage")}</code> })}
          {creationOn ? <> {richT("agents.empty.create", { sample: <button type="button" className="kd-link" onClick={() => void chat.send(createSample)}>{t("agents.quoted", { text: createSample })}</button> })}</> : null}
        </p>
      )}
    </div>
  );

  return (
    <Workbench
      id="agents"
      title={t("agents.panel")}
      titleExtra={<ConnectionStatus connection={flow.connection} lastSeq={state.lastSeq} />}
      reveal={focused?.at}
      side={<FlowPanel sid={sid} truncated={state.truncated?.reason ?? null} flows={state.flows} createdAgents={state.createdAgents} asked={asked} clockSkewMs={flow.clockSkewMs} outputCtx={outputCtx} options={options} patch={patch} catalog={catalog} models={models} onCancel={() => void flow.cancelFlow()} onNewSession={newSession} onStop={(f, p) => void flow.cancelProcess(f, p)} stopping={flow.stopping} files={files} focused={focused} />}
    >
      <div className="kd-chat" ref={threadRef}>
        <SendingContext.Provider value={flow.sending}>
          <UiContext.Provider value={ui}>
            <FlowsContext.Provider value={state.flows}>
              <QuestionPlansContext.Provider value={state.questionPlans}>
                <ProcessFocusContext.Provider value={focus}>
                  <FilesContext.Provider value={files}>
                    <ChatView chat={chat} renderers={renderers} noticeRenderers={noticeRenderers} markdown={markdown} labels={labels} toolbar={bar || undefined} activity={activity} toolInspector showToolCalls showThinking emptyState={empty} slashEntries={slash} />
                  </FilesContext.Provider>
                </ProcessFocusContext.Provider>
              </QuestionPlansContext.Provider>
            </FlowsContext.Provider>
          </UiContext.Provider>
        </SendingContext.Provider>
      </div>
    </Workbench>
  );
}

function AlertLine({ alert, onRetry, onClose }: { alert: FlowAlert; onRetry: (() => void) | undefined; onClose: () => void }) {
  const { t } = useT();
  return (
    <p className="kd-agents-alert" role="alert" data-code={alert.code}>
      <span className="kd-agents-alert__text">{alert.message}</span>
      {onRetry && <button type="button" onClick={onRetry}>{t("alert.retry")}</button>}
      <button type="button" aria-label={t("alert.close")} title={t("alert.close")} onClick={onClose}><IconClose /></button>
    </p>
  );
}

// ---------------------------------------------------------------- flow panel

const CONNECTION_LABELS: Record<ConnectionState, Key> = { connecting: "conn.connecting", open: "conn.open", reconnecting: "conn.reconnecting" };
const REASON_LABELS: Record<NonNullable<FlowView["reason"]>, Key> = { completed: "reason.completed", cancelled: "reason.cancelled", error: "reason.error" };

interface FlowPanelProps {
  sid: string;
  truncated: "trimmed" | "ahead" | null;
  flows: FlowView[];
  /** The agents beyond the catalog: of this conversation and of the library. */
  createdAgents: CreatedAgentInfo[];
  /** The open question of the coordinator to the user, if any (it may outlive its flow). */
  asked: PrincipalQuestionView | null;
  clockSkewMs: number;
  outputCtx: RendererContext;
  options: AgentOptions;
  patch: (p: Partial<AgentOptions>) => void;
  catalog: AgentsCatalog | null;
  models: ModelCatalog | null;
  onCancel: () => void;
  onNewSession: () => void;
  /** The stop button of a process of the current flow. */
  onStop: (flowId: string, processId: string) => void;
  /** `flowId|processId` of the processes whose stop is on its way or accepted. */
  stopping: ReadonlySet<string>;
  /** The files of create_download of this session («Ficheros»). */
  files: ReturnType<typeof useSessionFiles>;
  /** The process a graph selected (`at` changes on every click, also on the same one). */
  focused: { processId: string; at: number } | null;
}

const modelText = (flow: FlowView, t: Translate) => (flow.simulated ? t("panel.model.simulated") : !flow.known ? t("panel.model.unknown") : `${flow.provider ?? "?"} / ${flow.model ?? "?"}${flow.profile ? ` · ${t("panel.model.profile", { profile: flow.profile })}` : ""}`);
const tokensText = (tokensIn: number, tokensOut: number, t: Translate) => t("panel.tokens", { in: nf.format(tokensIn), out: nf.format(tokensOut) });
/** A deadline echoed by the flow, in minutes when it is a round number of them. */
const seconds = (n: number) => (n >= 60 && n % 30 === 0 ? `${formatNumber(n / 60, undefined, 1)} min` : `${n} s`);
/** The state line of a flow at rest: why it stopped and what resumes it (`cards`: there is a question card waiting). */
function restText(flow: FlowView, cards: boolean, t: Translate): string {
  if (flow.restReason === "timeout") return t(cards ? "panel.rest.timeoutCards" : "panel.rest.timeout");
  if (flow.restReason === "idle") return t("panel.rest.idle");
  return t(cards ? "panel.rest.otherCards" : "panel.rest.other");
}
const flowElapsed = (flow: FlowView, serverNow: number) => (flow.running ? Math.max(serverNow, flow.lastAt) : (flow.endedAt ?? flow.lastAt)) - flow.startedAt;

function ConnectionStatus({ connection, lastSeq }: { connection: ConnectionState; lastSeq: number }) {
  const { t } = useT();
  return (
    <span className="kd-conn" data-state={connection} role="status" aria-live="polite" title={t("conn.hint")}>
      <span className="kd-dot" aria-hidden="true" /> SSE {t(CONNECTION_LABELS[connection])} · seq {lastSeq}
    </span>
  );
}

function FlowPanel({ sid, truncated, flows, createdAgents, asked, clockSkewMs, outputCtx, options, patch, catalog, models, onCancel, onNewSession, onStop, stopping, files, focused }: FlowPanelProps) {
  const { t, rich } = useT();
  const flow = flows.at(-1);
  // The process a graph selected: once the panel is unfolded (next frame), it is scrolled into view.
  useEffect(() => {
    if (!focused) return undefined;
    const frame = requestAnimationFrame(() => document.querySelector(`.kd-proc[data-process-id="${CSS.escape(focused.processId)}"]`)?.scrollIntoView({ block: "center", behavior: "smooth" }));
    return () => cancelAnimationFrame(frame);
  }, [focused]);
  const running = flow?.running === true;
  const resting = flow?.hibernated === true;
  const now = useNow(running) + clockSkewMs;
  // At rest nothing runs: the clocks of the flow and of its processes stay where they were when it went to rest.
  const serverNow = resting && flow ? flow.lastAt : now;
  const earlier = flows.slice(0, -1);
  const processes = flow ? byProcessId(flow.processes) : [];
  return (
    <>
      {truncated && <p className="kd-flow__note">{t(truncated === "ahead" ? "panel.truncated.ahead" : "panel.truncated.trimmed")}</p>}

      <section aria-label={t("panel.state.aria")}>
        <p className="kd-flow__state" role="status">
          <span className="kd-badge" data-state={running ? "running" : resting ? "hibernated" : "idle"}>{t(running ? "panel.badge.running" : resting ? "panel.badge.resting" : "panel.badge.stopped")}</span>{" "}
          {!flow ? t("panel.noFlows") : resting ? restText(flow, asked !== null || flow.processes.some((p) => p.questions.some((q) => q.status === "pending" && q.target === "user")), t) : running ? (flow.activeActivation !== null ? t("panel.principalWorking", { activation: flow.activeActivation }) : flow.activations === 0 && flow.processes.some((p) => p.commandId) ? t("panel.commandRunning") : t("panel.principalSleeping")) : t("panel.lastFlow", { reason: flow.reason ? t(REASON_LABELS[flow.reason]) : t("reason.none") })}
        </p>
        {asked && (
          <p className="kd-flow__asked" role="status" title={asked.question}>
            <span className="kd-badge" data-state="waitingUser">{t("panel.asked.badge")}</span> {asked.question ? t("panel.asked.question", { question: asked.question }) : t("panel.asked")}
          </p>
        )}
        {flow && (
          <dl className="kd-facts">
            <dt>{t("panel.model")}</dt>
            <dd>{modelText(flow, t)}</dd>
            <dt>{t("panel.principal")}</dt>
            <dd>{t("panel.activations", { count: flow.activations })}</dd>
            <dt>{t("panel.time")}</dt>
            <dd>{duration(flowElapsed(flow, serverNow))}</dd>
            <dt>{t("panel.tokensLabel")}</dt>
            <dd title={t("panel.tokens.hint")}>{tokensText(flow.tokensIn, flow.tokensOut, t)} · {t("panel.calls", { count: flow.modelCalls })}</dd>
            {flow.options && (
              <>
                <dt>{t("panel.options")}</dt>
                <dd>{flow.options.wakePolicy} · {flow.options.resultDelivery} · {t("panel.options.max", { n: flow.options.maxConcurrentAgents })} · {flow.options.questionTimeoutSeconds > 0 ? t("panel.options.deadline", { seconds: flow.options.questionTimeoutSeconds }) : t("panel.options.noDeadline")}{flow.options.idleTimeoutSeconds ? ` · ${t("panel.options.idle", { time: seconds(flow.options.idleTimeoutSeconds) })}` : ""}{flow.options.coordinatorTimeoutSeconds ? ` · ${t("panel.options.coordinator", { time: seconds(flow.options.coordinatorTimeoutSeconds) })}` : ""}</dd>
              </>
            )}
            {flow.error && (
              <>
                <dt>{t("panel.error")}</dt>
                <dd className="kd-error">{flow.error}</dd>
              </>
            )}
          </dl>
        )}
        <div className="kd-actions">
          {(running || resting) && <button type="button" onClick={onCancel} title={resting ? t("agents.cancel.restingHint") : undefined}><IconStop />{t("agents.cancel")}</button>}
          <button type="button" onClick={onNewSession} title={t("panel.newSession.hint")}><IconPlus />{t("panel.newSession")}</button>
        </div>
        <p className="kd-flow__note kd-flow__sid">{rich("panel.session", { sid: <code>{sid}</code> })}</p>
      </section>

      {flow && (
        <section aria-label={t("panel.processes.aria")}>
          <h3>{t("panel.processes", { count: flow.processes.filter((p) => p.processId !== null).length })}</h3>
          {processes.length === 0 ? <p className="kd-flow__note">{t("panel.processes.none")}</p> : groupByPlan(processes).map(({ process, steps }) => {
            const card = (p: ProcessView) => <ProcessCard key={p.key} process={p} creator={flow.creator} serverNow={serverNow} ctx={outputCtx} onStop={(running || resting) && p.processId !== null ? () => onStop(flow.flowId, p.processId!) : undefined} stopping={stopping.has(`${flow.flowId}|${p.processId}`)} focused={focused !== null && p.processId === focused.processId ? focused.at : null} />;
            if (!process.plan && steps.length === 0) return card(process);
            // A plan: its card, and the processes of its steps grouped under it (stopping the plan stops all of them).
            return (
              <div key={process.key} className="kd-proc-plan" role="group" aria-label={t("panel.planGroup", { id: process.processId ?? "?" })}>
                {card(process)}
                {steps.length > 0 && <div className="kd-proc-plan__steps">{steps.map(card)}</div>}
              </div>
            );
          })}
        </section>
      )}

      <FilesList files={files} />

      <CreatedAgents agents={createdAgents} />

      <fieldset className="kd-flow__view">
        <legend>{t("panel.view")}</legend>
        <label className="kd-check" title={t("panel.view.activity.hint")}>
          <input type="checkbox" checked={options.showActivity} onChange={(e) => patch({ showActivity: e.target.checked })} /> {t("panel.view.activity")}
        </label>
      </fieldset>

      <OptionsForm options={options} patch={patch} catalog={catalog} models={models} busy={running ? t("panel.badge.running") : resting ? t("panel.badge.resting") : null} />

      {earlier.length > 0 && (
        <details className="kd-flow__earlier">
          <summary>{t("panel.earlier", { count: earlier.length })}</summary>
          <ul>
            {earlier.map((f, i) => (
              <li key={f.flowId}>
                {i + 1}. {f.reason ? t(REASON_LABELS[f.reason]) : t("reason.none")} · {t("panel.earlier.processes", { count: f.processes.filter((p) => p.processId !== null).length })} · {duration(flowElapsed(f, serverNow))} · {tokensText(f.tokensIn, f.tokensOut, t)}
              </li>
            ))}
          </ul>
        </details>
      )}
    </>
  );
}

const QUESTION_STATUS: Record<QuestionView["status"], Key> = { pending: "qstatus.pending", answered: "qstatus.answered", timedOut: "qstatus.timedOut", closed: "qstatus.closed" };

const LIVE: ReadonlySet<ProcessState> = new Set<ProcessState>(["running", "queued", "waitingUser", "waitingCoordinator"]);

/**
 * The stop of a process, with a light confirmation in place: the first click asks, the second stops (Esc or «No» leave it).
 * Once accepted it waits for the end the stream brings (`agent.completed`, cancelled).
 */
function StopButton({ processId, agent, stopping, onStop }: { processId: string; agent: string; stopping: boolean; onStop: () => void }) {
  const [asking, setAsking] = useState(false);
  const { t } = useT();
  if (stopping) return <button type="button" className="kd-stop" disabled aria-live="polite">{t("stop.stopping")}</button>;
  if (!asking) {
    return (
      <button type="button" className="kd-stop" title={t("stop.hint", { processId, agent })} aria-label={t("stop.aria", { processId })} onClick={() => setAsking(true)}>
        <IconStop /> {t("stop.button")}
      </button>
    );
  }
  return (
    <span className="kd-stop-confirm" role="group" aria-label={t("stop.confirm", { processId })} onKeyDown={(e) => e.key === "Escape" && setAsking(false)}>
      {t("stop.confirm", { processId })}{" "}
      <button type="button" className="kd-stop kd-stop--yes" autoFocus onClick={() => { setAsking(false); onStop(); }}>{t("stop.yes")}</button>{" "}
      <button type="button" className="kd-stop" onClick={() => setAsking(false)}>{t("stop.no")}</button>
    </span>
  );
}

function ProcessCard({ process: p, creator, serverNow, ctx, onStop, stopping, focused }: { process: ProcessView; creator: string | null; serverNow: number; ctx: RendererContext; /** Absent: it cannot be stopped (its flow is over). */ onStop?: (() => void) | undefined; stopping: boolean; /** When a graph selected it (a new value on every selection), null otherwise. */ focused?: number | null }) {
  const [open, setOpen] = useState(false);
  const { t } = useT();
  const box = useRef<HTMLDivElement>(null);
  // The open output follows its end while it grows, unless the user scrolled up inside it.
  const stick = useRef(true);
  useEffect(() => {
    const el = box.current;
    if (open && el && stick.current) el.scrollTop = el.scrollHeight;
  }, [open, p.output]);

  const live = p.state !== null && p.endedAt === undefined && p.durationMs === undefined;
  const elapsed = p.durationMs ?? (p.startedAt !== undefined ? (live ? Math.max(serverNow, p.lastAt) : (p.endedAt ?? p.lastAt)) - p.startedAt : undefined);
  const parts = p.output.parts.length;
  const meta = [
    p.state !== null ? t("panel.activations", { count: p.activations }) : undefined,
    elapsed !== undefined ? duration(elapsed) : undefined,
    p.tokensIn + p.tokensOut > 0 ? `${nf.format(p.tokensIn)} + ${nf.format(p.tokensOut)} tokens` : undefined,
  ].filter((x) => x !== undefined);
  const showError = p.error !== undefined && p.error !== p.state;
  return (
    <article key={focused ?? undefined} className="kd-proc" data-state={p.state ?? "unattributed"} data-process-id={p.processId ?? undefined} data-focused={focused ? true : undefined} aria-current={focused ? true : undefined} aria-label={p.processId !== null ? t("proc.aria", { processId: p.processId, agent: p.agent }) : t("proc.unattributedAria", { agent: p.agent })}>
      <header className="kd-proc__head">
        {p.processId !== null ? (
          <>
            <code>{p.processId}</code> <strong>{p.agent}</strong>
            {agentKind(p, creator, t) && <span className="kd-origin" data-origin={creator !== null && p.agent === creator ? "creator" : p.origin}>{agentKind(p, creator, t)}</span>}
            {p.commandId && <span className="kd-origin" data-origin="user" title={t("proc.byCommand.hint")}>{t("proc.byCommand", { command: "/create-agent" })}</span>}
            {p.launchCommandId && <span className="kd-origin" data-origin="user" title={t("proc.byLaunch.hint")}>{t("proc.byCommand", { command: `/${p.agent}` })}</span>}
          </>
        ) : (
          <strong title={t("proc.unattributed.hint")}>{t("proc.unattributed", { agent: p.agent })}</strong>
        )}
        {p.state !== null && <span className="kd-badge" data-state={p.state} title={p.inferredEnd ? t("proc.inferredEnd") : undefined}>{stateLabel(p.state)}{p.inferredEnd ? " *" : ""}</span>}
        {onStop && p.processId !== null && p.state !== null && LIVE.has(p.state) && <StopButton processId={p.processId} agent={p.agent} stopping={stopping} onStop={onStop} />}
      </header>
      {(p.request ?? p.task) && <p className="kd-proc__task" title={p.request ? t("agents.byYou", { request: p.request }) : p.task}>{p.request ?? p.task}</p>}
      {meta.length > 0 && <p className="kd-proc__meta">{meta.join(" · ")}</p>}
      {p.questions.map((q) => (
        <p key={q.questionId} className="kd-proc__question" data-status={q.status}>
          <span className="kd-proc__question-tag">{t(q.target === "user" ? "proc.questionToUser" : "proc.questionToCoordinator")} · {t(QUESTION_STATUS[q.status])}</span>
          {q.question ? ` ${q.question}` : null}
        </p>
      ))}
      {showError && <p className="kd-proc__error kd-error">{p.error}</p>}
      <details className="kd-proc__output" open={open} onToggle={(e) => setOpen(e.currentTarget.open)}>
        <summary>{t(parts === 0 ? "proc.outputEmpty" : "proc.output")}</summary>
        {open && (
          <div
            ref={box}
            className="kd-proc__output-box"
            onScroll={(e) => {
              const el = e.currentTarget;
              stick.current = el.scrollHeight - el.scrollTop - el.clientHeight <= 32;
            }}
          >
            {parts === 0 ? <p className="kd-flow__note">{t("proc.nothingYet")}</p> : <MessageList messages={[p.output]} ctx={ctx} autoScroll={false} />}
          </div>
        )}
      </details>
    </article>
  );
}

function OptionsForm({ options, patch, catalog, models, busy }: { options: AgentOptions; patch: (p: Partial<AgentOptions>) => void; catalog: AgentsCatalog | null; models: ModelCatalog | null; /** The state of the flow these options no longer reach, if there is one. */ busy: string | null }) {
  const { t } = useT();
  const profiles = models?.profiles ?? [];
  const int = (value: string, min: number, max: number): number | null => {
    const n = Number.parseInt(value, 10);
    return Number.isNaN(n) ? null : Math.min(max, Math.max(min, n));
  };
  const d = catalog?.defaults;
  return (
    <fieldset className="kd-flow__options">
      <legend>{t("opt.legend")}</legend>
      <label className="kd-check">
        <input type="checkbox" checked={options.simulated} onChange={(e) => patch({ simulated: e.target.checked })} /> {t("opt.simulated")}
      </label>
      <label className="kd-check" title={t("opt.creation.hint")}>
        <input type="checkbox" checked={options.creation && catalog?.creationAvailable !== false} disabled={catalog?.creationAvailable === false} onChange={(e) => patch({ creation: e.target.checked })} /> {t("opt.creation")}
      </label>
      {catalog?.creationAvailable === false && <p className="kd-flow__note">{t("opt.creation.off")}</p>}
      {!options.simulated && <p className="kd-flow__note kd-flow__warn">{t("opt.realWarning")}</p>}
      <label className="kd-field" title={t("opt.profile.hint")}>
        <span>{t("opt.profile")}</span>
        <select value={options.profile} disabled={options.simulated} onChange={(e) => patch({ profile: e.target.value })}>
          <option value="">{t("opt.profile.default")}{models?.defaultProfile ? ` (${models.defaultProfile})` : ""}</option>
          {options.profile !== "" && !profiles.some((p) => p.name === options.profile) && <option value={options.profile}>{options.profile}</option>}
          {profiles.map((p) => <option key={p.name} value={p.name}>{p.name} — {p.provider} / {p.model}</option>)}
        </select>
      </label>
      <label className="kd-field" title={t("opt.wakePolicy.hint")}>
        <span>wakePolicy</span>
        <select value={options.wakePolicy} onChange={(e) => patch({ wakePolicy: e.target.value })}>
          <option value="EachCompletion">EachCompletion</option>
          <option value="AllCompleted">AllCompleted</option>
        </select>
      </label>
      <label className="kd-field" title={t("opt.resultDelivery.hint")}>
        <span>resultDelivery</span>
        <select value={options.resultDelivery} onChange={(e) => patch({ resultDelivery: e.target.value })}>
          <option value="Reference">Reference</option>
          <option value="Inline">Inline</option>
        </select>
      </label>
      <label className="kd-field" title={t("opt.maxConcurrent.hint")}>
        <span>maxConcurrentAgents</span>
        <input type="number" min={1} max={16} value={options.maxConcurrentAgents} onChange={(e) => { const n = int(e.target.value, 1, 16); if (n !== null) patch({ maxConcurrentAgents: n }); }} />
      </label>
      <label className="kd-field" title={t("opt.questionTimeout.hint")}>
        <span>questionTimeoutSeconds</span>
        <input type="number" min={0} max={86400} value={options.questionTimeoutSeconds} onChange={(e) => { const n = int(e.target.value, 0, 86400); if (n !== null) patch({ questionTimeoutSeconds: n }); }} />
      </label>
      <label className="kd-field" title={t("opt.idleTimeout.hint")}>
        <span>idleTimeoutSeconds</span>
        <input type="number" min={0} max={86400} value={options.idleTimeoutSeconds} onChange={(e) => { const n = int(e.target.value, 0, 86400); if (n !== null) patch({ idleTimeoutSeconds: n }); }} />
      </label>
      <label className="kd-field" title={t("opt.coordinatorTimeout.hint")}>
        <span>coordinatorTimeoutSeconds</span>
        <input type="number" min={0} max={86400} value={options.coordinatorTimeoutSeconds} onChange={(e) => { const n = int(e.target.value, 0, 86400); if (n !== null) patch({ coordinatorTimeoutSeconds: n }); }} />
      </label>
      <p className="kd-flow__note">
        {busy ? `${t("opt.busy", { state: busy })} ` : ""}
        {d ? t("opt.limits", { agents: d.maxTotalAgents, activations: d.maxPrincipalActivations }) : ""}
      </p>
    </fieldset>
  );
}

/** The agents beyond the catalog: created in this conversation or kept in the library, with what makes one unavailable. */
function CreatedAgents({ agents }: { agents: CreatedAgentInfo[] }) {
  const { t, rich } = useT();
  return (
    <section aria-label={t("createdList.aria")}>
      <h3>{t("createdList.heading", { count: agents.length })}</h3>
      {agents.length === 0 ? (
        <p className="kd-flow__note">{rich("createdList.empty", { command: <code>/create-agent …</code> })}</p>
      ) : (
        <ul className="kd-created">
          {agents.map((a) => (
            <li key={`${a.origin}|${a.name}`} className="kd-created__item" data-unavailable={a.unavailable ? "true" : undefined}>
              <div className="kd-created__head">
                <strong>{a.name}</strong>
                <span className="kd-origin" data-origin={a.origin}>{t(ORIGIN_LONG[a.origin])}</span>
              </div>
              <p className="kd-created__desc" title={a.description}>{a.description}</p>
              <p className="kd-proc__meta">
                {modelOf(a, t)} · {t("createdList.tools", { tools: a.tools.length > 0 ? a.tools.join(", ") : t("agents.none.f") })} · {t("createdList.skills", { skills: a.skills.length > 0 ? a.skills.join(", ") : t("agents.none.f") })}
              </p>
              {a.unavailable && <p className="kd-flow__note kd-flow__warn">{t("createdList.unavailable", { reason: a.unavailable })}</p>}
              {a.systemPrompt && (
                <details className="kd-agent-card__prompt">
                  <summary>{t("agents.card.instructions")}</summary>
                  <pre>{a.systemPrompt}</pre>
                </details>
              )}
            </li>
          ))}
        </ul>
      )}
    </section>
  );
}
