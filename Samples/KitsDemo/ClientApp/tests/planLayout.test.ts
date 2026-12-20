// The graph of a plan (src/planGraph/planLayout.ts): which nodes and arrows a plan tree gives, where the boxes go and the
// state each node shows from the processes of the plan.
import { test } from "node:test";
import assert from "node:assert/strict";
import type { PlanStepInfo, ProcessState } from "../src/agentFlow.ts";
import { PLAN_GRAPH_METRICS, anchorY, layoutPlan, planStatuses, processStatus, type PlanGraphNode } from "../src/planGraph/planLayout.ts";

const agent = (id: string, processId: string): PlanStepInfo => ({ type: "AgentStep", id, agent: id.replace(/-\d+$/, ""), task: id, processId });
const plan: PlanStepInfo = {
  type: "GroupStep", id: "plan", steps: [
    { type: "ParallelStep", id: "parallel-1", branches: [agent("researcher", "p-1.1"), { type: "GroupStep", id: "group-1", steps: [agent("researcher-2", "p-1.2"), agent("reviewer-2", "p-1.3")] }] },
    agent("writer", "p-1.4"),
    agent("reviewer", "p-1.5"),
  ],
};

test("the root sequence is drawn at the top level; blocks wrap their children; arrows follow every sequence and never join parallel branches", () => {
  const g = layoutPlan(plan);
  assert.deepEqual(g.nodes.map((n) => [n.id, n.kind, n.parentId ?? null]), [
    ["n0", "parallel", null], ["n0.0", "agent", "n0"], ["n0.1", "sequence", "n0"], ["n0.1.0", "agent", "n0.1"], ["n0.1.1", "agent", "n0.1"],
    ["n1", "agent", null], ["n2", "agent", null],
  ]);
  assert.deepEqual(g.edges.map((e) => `${e.source}>${e.target}`).sort(), ["n0.1.0>n0.1.1", "n0>n1", "n1>n2"]);
  const at = (id: string) => g.nodes.find((n) => n.id === id)!;
  // Left to right: each step of a sequence after the one before it; the branches of a parallel block one under the other.
  assert.ok(at("n1").x > at("n0").x + at("n0").width - 1);
  assert.ok(at("n2").x > at("n1").x + at("n1").width - 1);
  assert.ok(at("n0.1.1").x > at("n0.1.0").x + at("n0.1.0").width - 1);
  // dagre centres the boxes of one rank: the narrower branch is centred on the wider one, never before the padding.
  assert.ok(Math.min(at("n0.0").x, at("n0.1").x) === PLAN_GRAPH_METRICS.padding);
  assert.notEqual(at("n0.0").y, at("n0.1").y);
  // A block is big enough for what it holds (positions of children are relative to it, below its header).
  for (const block of g.nodes.filter((n) => n.kind !== "agent")) {
    for (const child of g.nodes.filter((n) => n.parentId === block.id)) {
      assert.ok(child.y >= PLAN_GRAPH_METRICS.headerHeight, `${child.id} under the header of ${block.id}`);
      assert.ok(child.x + child.width <= block.width && child.y + child.height <= block.height, `${child.id} inside ${block.id}`);
    }
  }
  assert.ok(g.width >= at("n2").x + at("n2").width && g.height > 0);
});

test("in a sequence the arrows run straight: a block's middle and the next steps' tile centres are on one line", () => {
  const g = layoutPlan(plan);
  const byId = new Map(g.nodes.map((n) => [n.id, n]));
  // Absolute y of where the arrows meet a node (positions of children are relative to their container).
  const top = (n: PlanGraphNode): number => n.y + (n.parentId ? top(byId.get(n.parentId)!) : 0);
  const anchor = (id: string) => top(byId.get(id)!) + anchorY(byId.get(id)!.kind, byId.get(id)!.height);
  assert.ok(Math.abs(anchor("n0") - anchor("n1")) < 0.5 && Math.abs(anchor("n1") - anchor("n2")) < 0.5, "n0 > n1 > n2 on one line");
  assert.ok(Math.abs(anchor("n0.1.0") - anchor("n0.1.1")) < 0.5, "the steps of the inner sequence on one line");
});

test("compact: a four-step plan with a parallel block of two fits in about half the old boxes' size (666 x 216 px)", () => {
  const g = layoutPlan({ type: "GroupStep", id: "plan", steps: [{ type: "ParallelStep", id: "parallel-1", branches: [agent("researcher", "p-1.1"), agent("researcher-2", "p-1.2")] }, agent("writer", "p-1.3"), agent("reviewer", "p-1.4")] });
  assert.ok(g.width <= 666 * 0.6, `width ${g.width}`);
  assert.ok(g.height <= 216, `height ${g.height}`);
});

test("a root that is not a sequence is one node, and an empty block still has a size", () => {
  const g = layoutPlan({ type: "ParallelStep", id: "p", branches: [] });
  assert.deepEqual(g.nodes.map((n) => [n.id, n.kind]), [["n0", "parallel"]]);
  assert.ok(g.nodes[0]!.width >= PLAN_GRAPH_METRICS.minContainerWidth && g.nodes[0]!.height > PLAN_GRAPH_METRICS.headerHeight);
  assert.deepEqual(g.edges, []);
});

test("each agent step shows the state of its process; a block what its children are doing", () => {
  const g = layoutPlan(plan);
  const statuses = (states: Record<string, ProcessState>, over = false) => Object.fromEntries(planStatuses(g, (id) => states[id], over));
  // Running: one branch works, the other waits for the user, nothing after them has started.
  assert.deepEqual(statuses({ "p-1.1": "running", "p-1.2": "waitingUser" }), {
    n0: "running", "n0.0": "running", "n0.1": "waiting", "n0.1.0": "waiting", "n0.1.1": "pending", n1: "pending", n2: "pending",
  });
  // Between two steps of a sequence the block is still going.
  assert.equal(statuses({ "p-1.1": "completed", "p-1.2": "completed" })["n0.1"], "running");
  // All done.
  assert.deepEqual(new Set(Object.values(statuses({ "p-1.1": "completed", "p-1.2": "completed", "p-1.3": "completed", "p-1.4": "completed", "p-1.5": "completed" }, true))), new Set(["completed"]));
  // A failure: the failed step and its blocks say so; what never ran once the plan is over is skipped.
  assert.deepEqual(statuses({ "p-1.1": "completed", "p-1.2": "failed" }, true), {
    n0: "failed", "n0.0": "completed", "n0.1": "failed", "n0.1.0": "failed", "n0.1.1": "skipped", n1: "skipped", n2: "skipped",
  });
  // Stopped half-way by a cancellation.
  assert.equal(statuses({ "p-1.1": "completed", "p-1.2": "cancelled" }, true)["n0"], "cancelled");
});

test("the states of a process map to the six states of the graph (plus queued, skipped)", () => {
  assert.deepEqual(
    (["running", "queued", "waitingUser", "waitingCoordinator", "completed", "failed", "cancelled"] as ProcessState[]).map((s) => processStatus(s, false)),
    ["running", "queued", "waiting", "waiting", "completed", "failed", "cancelled"],
  );
  assert.equal(processStatus(undefined, false), "pending");
  assert.equal(processStatus(null, true), "skipped");
});
