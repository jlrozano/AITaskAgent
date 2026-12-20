// The pure state of the "Agentes" tab (src/agentFlow.ts): replays, joined deltas, commands by code and a restarted server.
// Synthetic events with the shapes of the server's contract (Samples/KitsDemo/README.md, «Pestaña Agentes»).
import { test } from "node:test";
import assert from "node:assert/strict";
import { CARD, agentFlowReducer, groupByPlan, initialAgentFlow, parseCard, planRows, type AgentFlowState, type CommandCard, type FileCard, type FlowEvent, FLOW_EVENT_TYPES, principalQuestionCallId, type PlanCard, type PlanStepInfo, type UnknownCard } from "../src/agentFlow.ts";

const sid = "s";
const F = "f1";
const ts = "2026-12-19T10:00:00.000Z";

type Fields = Record<string, unknown>;
const ev = (seq: number, type: string, fields: Fields = {}): FlowEvent => ({ seq, ts, flowId: F, type, ...fields }) as FlowEvent;
const run = (events: FlowEvent[], start: AgentFlowState = initialAgentFlow(sid)) => events.reduce((s, event) => agentFlowReducer(s, { type: "sse", sid, event }), start);

/** What the user sees: the thread (roles, states, parts with their text) and the processes. */
const view = (s: AgentFlowState) => ({
  thread: s.chat.messages.map((m) => ({ id: m.id, status: m.status, parts: m.parts.map((p) => [p.type, "text" in p ? p.text : "name" in p ? p.name : "message" in p ? p.message : ""]) })),
  processes: s.flows.flatMap((f) => f.processes.map((p) => ({ id: p.processId, state: p.state, out: p.output.parts.map((x) => [x.type, "text" in x ? x.text : ""]) }))),
});
const textOf = (s: AgentFlowState, id: string) =>
  s.chat.messages.find((m) => m.id === id)?.parts.filter((p) => p.type === "text").map((p) => ("text" in p ? p.text : "")).join("") ?? "";

/** The text of the first notice of the thread with that code (the cards of this tab are notices with JSON). */
function noticeOf(s: AgentFlowState, code: string): string | undefined {
  for (const m of s.chat.messages) for (const x of m.parts) if (x.type === "notice" && x.code === code) return x.message;
  return undefined;
}

const p = (seq: number, text: string, kind = "text.delta", extra: Fields = {}) => ev(seq, "principal.event", { activation: 1, event: { type: kind, text }, ...extra });
const a = (seq: number, text: string, extra: Fields = {}) => ev(seq, "agent.event", { agent: "writer", processId: "p-1", event: { type: "text.delta", text }, ...extra });

/** A flow as a connected client receives it: every delta on its own. */
const live: FlowEvent[] = [
  ev(1, "flow.started", { simulated: true, provider: null, model: null, profile: null, agents: [], options: { wakePolicy: "EachCompletion", resultDelivery: "Reference", maxConcurrentAgents: 4, questionTimeoutSeconds: 0 } }),
  ev(2, "user.message", { text: "hola", delivery: "started" }),
  ev(3, "principal.started", { activation: 1 }),
  p(4, "pien", "thinking.delta"),
  p(5, "so", "thinking.delta"),
  p(6, "Hola, "),
  ev(7, "agent.started", { processId: "p-1", agent: "writer", task: "escribe", activation: 1 }),
  p(8, "lanzo "),
  a(9, "Soy "),
  p(10, "al escritor."),
  a(11, "el escritor."),
  ev(12, "principal.completed", { activation: 1, ok: true }),
  ev(13, "agent.completed", { processId: "p-1", agent: "writer", status: "completed", durationMs: 5 }),
  ev(14, "flow.completed", { reason: "completed" }),
];

/** The same flow read from the start after the server joined the deltas (each run at the seq of its first delta). */
const joined: FlowEvent[] = [
  live[0]!, live[1]!, live[2]!,
  p(4, "pienso", "thinking.delta", { merged: { to: 5, count: 2 } }),
  p(6, "Hola, lanzo al escritor.", "text.delta", { merged: { to: 10, count: 3 } }),
  live[6]!,
  a(9, "Soy el escritor.", { merged: { to: 11, count: 2 } }),
  live[11]!, live[12]!, live[13]!,
];

test("a replay of what was already applied changes nothing", () => {
  const once = run(live);
  assert.deepEqual(view(run([...live.slice(0, 9), ...live.slice(3), ...live])), view(once));
});

test("a reload in the middle, then the rest, is the same as reading it all at once", () => {
  assert.deepEqual(view(run(live.slice(8), run(live.slice(0, 8)))), view(run(live)));
});

test("the joined deltas of a reload draw the same thread and processes as the live ones", () => {
  const s = run(joined);
  assert.equal(textOf(s, `a|${F}|1`), "Hola, lanzo al escritor.");
  assert.deepEqual(view(s), view(run(live)));
  assert.equal(s.streams[`${F}|p|1`], 10);
  assert.equal(s.streams[`${F}|a|writer|p-1`], 11);
});

test("a client that comes back inside a joined run gets the rest of it once, and drops a part it already has", () => {
  // It had read up to seq 8 live ("Hola, " and "lanzo "), then reconnected with Last-Event-ID 8.
  const before = run(live.slice(0, 8));
  const rest: FlowEvent[] = [a(9, "Soy el escritor.", { merged: { to: 11, count: 2 } }), p(10, "al escritor.", "text.delta", { merged: { to: 10, count: 1 } }), ...live.slice(11)];
  assert.deepEqual(view(run(rest, before)), view(run(live)));

  // One that had the whole joined event already (seq 6, up to 10) and gets a part of it again: dropped.
  const whole = run(joined.slice(0, 6));
  const again = run([p(8, "lanzo al escritor.", "text.delta", { merged: { to: 10, count: 2 } })], { ...whole, lastSeq: 7 });
  assert.equal(textOf(again, `a|${F}|1`), "Hola, lanzo al escritor.");
});

test("command.completed keeps code, args and data on its card, and a removal by code takes the agent off the list", () => {
  const listing = { catalog: [{ name: "researcher", description: "Investiga", tool: "agent_researcher" }], conversation: [], library: null };
  let s = run([
    ev(1, "command.started", { commandId: "c-1", command: "agents", arguments: "" }),
    ev(2, "command.completed", { commandId: "c-1", command: "agents", status: "succeeded", code: "agents.list", args: {}, data: listing, message: "Agents of the catalog: …", processId: null }),
  ]);
  const card = parseCard<CommandCard>(noticeOf(s, CARD.command) ?? "")!;
  assert.equal(card.code, "agents.list");
  assert.deepEqual(card.data, listing);

  s = { ...s, createdAgents: [{ name: "dibujante", description: "", origin: "library", provider: "simulated", model: "script", tools: [], skills: [] }] };
  s = run([
    ev(3, "command.started", { commandId: "c-2", command: "delete-agent", arguments: "otro-texto" }),
    ev(4, "command.completed", { commandId: "c-2", command: "delete-agent", status: "succeeded", code: "library.removed", args: { name: "dibujante" }, data: null, message: "Agent 'dibujante' removed from the library.", processId: null }),
  ], s);
  assert.equal(s.createdAgents.length, 0);
});

test("command.unknown keeps its code and args for the card", () => {
  const s = run([ev(1, "command.unknown", { name: "foo", code: "command.unknown", args: { name: "foo" }, message: "'/foo' is not a command.", entries: [{ kind: "command", name: "help", description: "Lista" }] })]);
  const card = parseCard<UnknownCard>(noticeOf(s, CARD.unknown) ?? "")!;
  assert.deepEqual([card.code, card.args?.name, card.entries.length], ["command.unknown", "foo", 1]);
});

test("a process launched by a command shows what the user wrote, not the task the coordinator built", () => {
  const s = run([
    ev(1, "command.started", { commandId: "c-1", command: "create-agent", arguments: "un dibujante" }),
    ev(2, "agent.started", { processId: "p-1", agent: "creator", task: "[A request of the user, sent with /create-agent]\nun dibujante", activation: 1, commandId: "c-1" }),
  ]);
  assert.equal(s.flows[0]!.processes[0]!.request, "/create-agent un dibujante");
});

test("a creation of several agents keeps every created agent on the command's card, in order", () => {
  const created = (seq: number, agent: string) => ev(seq, "agent.created", { agent, description: `El ${agent}.`, origin: "library", provider: "simulated", model: "script", tools: [], skills: [], systemPrompt: null, processId: "p-1", commandId: "c-1" });
  const s = run([
    ev(1, "command.started", { commandId: "c-1", command: "create-agent", arguments: "dos agentes: un redactor y un editor" }),
    created(2, "redactor"),
    created(3, "editor"),
    ev(4, "command.completed", { commandId: "c-1", command: "create-agent", status: "succeeded", code: "creator.created", args: { name: "redactor", names: "redactor, editor", count: "2", processId: "p-1" }, data: [], message: "He creado 2 agentes", processId: "p-1" }),
  ]);
  const card = parseCard<CommandCard>(noticeOf(s, CARD.command)!)!;
  assert.deepEqual(card.createdAll?.map((c) => c.agent), ["redactor", "editor"]);
  assert.equal(card.created?.agent, "editor");
  assert.equal(card.args?.names, "redactor, editor");
  assert.deepEqual(s.createdAgents.map((x) => x.name), ["redactor", "editor"]);
});

test("a process the user launched with /name carries that command and is not one of a command that answers the thread", () => {
  const s = run([
    ev(1, "command.started", { commandId: "c-2", command: "redactor", arguments: "un aviso" }),
    ev(2, "command.completed", { commandId: "c-2", command: "redactor", status: "succeeded", code: "agent.launched", args: { name: "redactor", processId: "p-3", status: "running" }, data: null, message: "Agent 'redactor' launched as process p-3.", processId: "p-3" }),
    ev(3, "agent.started", { processId: "p-3", agent: "redactor", task: "un aviso", activation: 1, origin: "library", commandId: null, launchCommandId: "c-2" }),
  ]);
  const proc = s.flows[0]!.processes.find((x) => x.processId === "p-3")!;
  assert.deepEqual([proc.launchCommandId, proc.commandId, proc.task], ["c-2", undefined, "un aviso"]);
  assert.equal(parseCard<CommandCard>(noticeOf(s, CARD.command)!)!.code, "agent.launched");
});

test("a restarted server (log.truncated ahead) wipes the thread but keeps the agents of the library until GET /state", () => {
  const agents = [{ name: "dibujante", description: "", origin: "library" as const, provider: "simulated", model: "script", tools: [], skills: [] }];
  const before = { ...run(live), createdAgents: agents };
  const s = agentFlowReducer(before, { type: "sse", sid, event: { type: "log.truncated", seq: 0, ts, firstSeq: 1, reason: "ahead" } });
  assert.deepEqual([s.chat.messages.length, s.flows.length, s.lastSeq, s.truncated?.reason, Object.keys(s.streams).length], [0, 0, 0, "ahead", 0]);
  assert.deepEqual(s.createdAgents, agents);
  // The new log of the server, from seq 1, is applied.
  assert.equal(run(live.slice(0, 3), s).lastSeq, 3);
});

// ---------------------------------------------------------------- plans (run_plan)

const planRoot: PlanStepInfo = {
  type: "GroupStep", id: "plan", steps: [
    { type: "ParallelStep", id: "parallel-1", branches: [
      { type: "AgentStep", id: "researcher", agent: "researcher", task: "pros", processId: "p-1.1" },
      { type: "AgentStep", id: "researcher-2", agent: "researcher", task: "contras", processId: "p-1.2" },
    ] },
    { type: "AgentStep", id: "writer", agent: "writer", task: "informe", processId: "p-1.3" },
    { type: "AgentStep", id: "reviewer", agent: "reviewer", task: "revisa", processId: "p-1.4" },
  ],
};

test("the agent steps of a plan are numbered as the confirmation question numbers them", () => {
  assert.deepEqual(planRows(planRoot).map((r) => [r.number, r.agent, r.parallel, r.processId]), [
    ["1a", "researcher", true, "p-1.1"],
    ["1b", "researcher", true, "p-1.2"],
    ["2", "writer", false, "p-1.3"],
    ["3", "reviewer", false, "p-1.4"],
  ]);
});

test("plan.started gives the plan's process its tree and the thread a plan card; its steps are grouped under it in plan order", () => {
  const plan = { processId: "p-1", title: "Pros y contras", workflow: null, root: planRoot };
  const s = run([
    ev(1, "agent.started", { processId: "p-1", agent: "plan", task: "Pros y contras", activation: 1 }),
    ev(2, "plan.started", { processId: "p-1", title: "Pros y contras", workflow: null, confirmed: true, plan }),
    ev(3, "agent.started", { processId: "p-1.2", agent: "researcher", task: "contras", activation: 1, planId: "p-1", planStep: "researcher-2" }),
    ev(4, "agent.started", { processId: "p-1.1", agent: "researcher", task: "[Brief of the plan]\nx\n\n[Your step]\npros", activation: 1, planId: "p-1", planStep: "researcher" }),
    ev(5, "agent.started", { processId: "p-2", agent: "writer", task: "otra cosa", activation: 1 }),
  ]);
  const card = parseCard<PlanCard>(noticeOf(s, CARD.plan) ?? "");
  assert.equal(card?.processId, "p-1");
  assert.equal(card?.confirmed, true);
  assert.equal(card?.root.steps?.length, 3);

  const processes = s.flows[0]!.processes;
  assert.equal(processes.find((x) => x.processId === "p-1")?.plan?.title, "Pros y contras");
  assert.equal(processes.find((x) => x.processId === "p-1.1")?.planId, "p-1");
  // A step shows the task the plan gives it, not the one composed with the brief.
  assert.equal(processes.find((x) => x.processId === "p-1.1")?.task, "pros");
  const grouped = groupByPlan(processes);
  assert.deepEqual(grouped.map((g) => [g.process.processId, g.steps.map((x) => x.processId)]), [
    ["p-1", ["p-1.1", "p-1.2"]],
    ["p-2", []],
  ]);
});

test("a step whose plan is not known stays at the top level", () => {
  const s = run([ev(1, "agent.started", { processId: "p-3.1", agent: "writer", task: "x", activation: 1, planId: "p-3", planStep: "writer" })]);
  assert.deepEqual(groupByPlan(s.flows[0]!.processes).map((g) => g.process.processId), ["p-3.1"]);
});

// ---------------------------------------------------------------- a proposed plan and the files of create_download

test("a question of the principal that proposes a plan keeps it by the callId of its card; one without a plan keeps nothing", () => {
  const plan = { processId: "p-2", title: "Pros y contras", workflow: "reviewed-note", root: planRoot };
  const s = run([
    ev(1, "principal.started", { activation: 1 }),
    ev(2, "principal.question", { activation: 1, questionId: "q-1", question: "¿Lo ejecuto?", options: ["Ejecutar", "Cambiar"], plan }),
  ]);
  assert.deepEqual(s.questionPlans[principalQuestionCallId("q-1")], plan);
  const t = run([ev(1, "principal.started", { activation: 1 }), ev(2, "principal.question", { activation: 1, questionId: "q-2", question: "¿Formal?", options: [] })]);
  assert.deepEqual(t.questionPlans, {});
});

test("file.created puts a file card in the thread once, with what the download needs", () => {
  const e = ev(1, "file.created", { fileId: "a".repeat(32), name: "nota.md", size: 1234, url: `/api/files/${"a".repeat(32)}/nota.md`, processId: null });
  const s = run([e, e]);
  const card = parseCard<FileCard>(noticeOf(s, CARD.file) ?? "");
  assert.deepEqual(card, { fileId: "a".repeat(32), name: "nota.md", size: 1234, url: `/api/files/${"a".repeat(32)}/nota.md`, processId: null });
  assert.equal(s.chat.messages.filter((m) => m.parts.some((p) => p.type === "notice" && p.code === CARD.file)).length, 1);
  assert.ok((FLOW_EVENT_TYPES as readonly string[]).includes("file.created"));
});
