// The React Flow nodes of a plan graph (src/planGraph/planNodes.ts): every node carries its own handle bounds, so the
// arrows survive the new node objects the graph builds on every change of state.
import { test } from "node:test";
import assert from "node:assert/strict";
import type { PlanStepInfo, ProcessState } from "../src/agentFlow.ts";
import { PLAN_GRAPH_METRICS, PLAN_STATUS_LABELS, layoutPlan, planStatuses, type PlanNodeStatus } from "../src/planGraph/planLayout.ts";
import { HANDLE_SIZE, PLAN_STATUS_GLYPHS, agentInitials, buildPlanNodes } from "../src/planGraph/planNodes.ts";
import { setLang } from "../src/i18n/index.ts";

// The accessible names below are asserted in Spanish: the language of the page is pinned.
setLang("es");

const agent = (id: string, processId: string): PlanStepInfo => ({ type: "AgentStep", id, agent: id.replace(/-\d+$/, ""), task: id, processId });
const plan: PlanStepInfo = {
  type: "GroupStep", id: "plan", steps: [
    { type: "ParallelStep", id: "parallel-1", branches: [agent("researcher", "p-1.1"), agent("researcher-2", "p-1.2")] },
    agent("writer", "p-1.3"),
    agent("reviewer", "p-1.4"),
  ],
};

test("an agent step's handles sit at the middle of the left and right sides of its tile; a block's at the middle of its frame's", () => {
  const layout = layoutPlan(plan);
  const nodes = buildPlanNodes(layout, planStatuses(layout, () => undefined, false), true);
  assert.equal(nodes.length, layout.nodes.length);
  const { tileSize } = PLAN_GRAPH_METRICS;
  for (const node of nodes) {
    const target = node.handles?.find((h) => h.type === "target");
    const source = node.handles?.find((h) => h.type === "source");
    assert.ok(target && source, `${node.id} has both handles`);
    assert.equal(target.position, "left");
    assert.equal(source.position, "right");
    assert.equal(source.y, target.y);
    const centreX = (h: { x: number }) => h.x + HANDLE_SIZE / 2;
    const centreY = target.y + HANDLE_SIZE / 2;
    if (node.data.kind === "agent") {
      // The tile is centred at the top of the node; its labels go under it.
      assert.equal(centreX(target), (node.width! - tileSize) / 2, `${node.id} target on the tile's left side`);
      assert.equal(centreX(source), (node.width! + tileSize) / 2, `${node.id} source on the tile's right side`);
      assert.equal(centreY, tileSize / 2);
    } else {
      assert.equal(centreX(target), 0);
      assert.equal(centreX(source), node.width);
      assert.equal(centreY, node.height! / 2);
    }
  }
});

test("the nodes built again after the states change still carry their handles, and only the state differs", () => {
  const layout = layoutPlan(plan);
  const states: Record<string, ProcessState | null>[] = [{}, { "p-1.1": "running", "p-1.2": "running" }, { "p-1.1": "completed", "p-1.2": "completed", "p-1.3": "running" }];
  const builds = states.map((s) => buildPlanNodes(layout, planStatuses(layout, (id) => s[id], false), true));
  for (const nodes of builds) {
    assert.ok(nodes.every((n) => n.handles?.length === 2), "every node keeps its two handles");
    assert.deepEqual(nodes.map((n) => n.handles), builds[0]!.map((n) => n.handles));
  }
  const writer = (i: number) => builds[i]!.find((n) => n.data.step.processId === "p-1.3")!.data.status;
  assert.deepEqual([writer(0), writer(2)], ["pending", "running"]);
});

test("each state has its own glyph on the tile, so failed, cancelled, waiting and skipped differ without colour; only pending has none", () => {
  const statuses = Object.keys(PLAN_STATUS_LABELS) as PlanNodeStatus[];
  const glyphs = statuses.map((s) => PLAN_STATUS_GLYPHS[s]);
  assert.deepEqual(statuses.filter((s) => PLAN_STATUS_GLYPHS[s] === ""), ["pending"]);
  assert.equal(new Set(glyphs).size, statuses.length);
});

test("a tile shows the agent's initials: first letters of two words, or a letter and the next consonant of one word", () => {
  assert.deepEqual(["researcher", "reviewer", "writer", "code-reviewer", "dataLoader", "x", "", "árbitro"].map(agentInitials), ["RS", "RV", "WR", "CR", "DL", "X", "?", "ÁR"]);
});

test("an agent step's node is a square tile plus its labels; a step with a process is a button named by agent, process and state", () => {
  const layout = layoutPlan(plan);
  const nodes = buildPlanNodes(layout, planStatuses(layout, (id) => (id === "p-1.3" ? "waitingUser" : undefined), false), true);
  const writer = nodes.find((n) => n.data.step.processId === "p-1.3")!;
  assert.deepEqual([writer.width, writer.height], [PLAN_GRAPH_METRICS.stepWidth, PLAN_GRAPH_METRICS.stepHeight]);
  assert.ok(PLAN_GRAPH_METRICS.stepWidth >= PLAN_GRAPH_METRICS.tileSize && PLAN_GRAPH_METRICS.stepHeight > PLAN_GRAPH_METRICS.tileSize);
  assert.equal(writer.ariaRole, "button");
  assert.equal(writer.ariaLabel, "writer p-1.3: espera respuesta");
  assert.equal(writer.data.status, "waiting");
});
