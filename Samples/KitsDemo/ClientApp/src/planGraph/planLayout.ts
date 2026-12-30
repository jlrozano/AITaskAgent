// The read-only graph of a plan of the coordinator (`run_plan`) or of a YAML workflow run from the folder (same tree): the
// minimum of the designer's canvas (Samples/WorkflowDesignerWeb/ClientApp/src/domain/layout.ts and features/canvas/),
// adapted to the plan's tree. Pure (no React): sizes, containers that wrap their children and dagre positions, plus the
// state of each node from the processes of the plan. Only the lazy graph chunk imports it (dagre stays out of the main
// bundle). A shared `@jlrozano/aitaskagent-workflow-view` kit is planned after 0.1.0; until then this is a copy, not a dependency.
import { Graph, layout as dagreLayout } from "@dagrejs/dagre";
import type { PlanStepInfo, ProcessState } from "../agentFlow.ts";
import { t, type Key } from "../i18n/index.ts";

export const PLAN_GRAPH_METRICS = {
  /** Agent step: a square tile (the arrows join the middle of its left and right sides) with the agent name and the
   *  process id under it. The node is as wide as those labels and as tall as the tile plus their two lines. */
  tileSize: 48,
  stepWidth: 84,
  stepHeight: 74,
  /** Header of a container (kind, id and state). */
  headerHeight: 20,
  padding: 6,
  minContainerWidth: 156,
  emptyWidth: 84,
  emptyHeight: 24,
  nodeSep: 8,
  rankSep: 28,
} as const;

/** Where the arrows meet a node, from its top: the centre of an agent step's tile, the middle of a container. */
export const anchorY = (kind: PlanNodeKind, height: number): number => (kind === "agent" ? PLAN_GRAPH_METRICS.tileSize / 2 : height / 2);

/** `sequence`: a GroupStep (its children one after the other); `parallel`: a ParallelStep (its branches at the same time). */
export type PlanNodeKind = "agent" | "sequence" | "parallel";

/** What a node shows. `skipped`: the plan is over and the step never ran; `partial`: a block of the finished plan that ran only in part. */
export type PlanNodeStatus = "pending" | "queued" | "running" | "waiting" | "completed" | "failed" | "cancelled" | "skipped" | "partial";

/** The text of each state (i18n keys): see `planStatusLabel`. */
export const PLAN_STATUS_LABELS: Record<PlanNodeStatus, Key> = {
  pending: "plan.status.pending",
  queued: "plan.status.queued",
  running: "plan.status.running",
  waiting: "plan.status.waiting",
  completed: "plan.status.completed",
  failed: "plan.status.failed",
  cancelled: "plan.status.cancelled",
  skipped: "plan.status.skipped",
  partial: "plan.status.partial",
};

/** The state as the node names it, in the language of the page. */
export const planStatusLabel = (status: PlanNodeStatus): string => t(PLAN_STATUS_LABELS[status]);

export interface PlanGraphNode {
  /** `n0`, `n0.1`…: the path of the step in the tree (the plan's own ids are not guaranteed unique across blocks). */
  id: string;
  kind: PlanNodeKind;
  step: PlanStepInfo;
  /** The container it lives in; its position is relative to it (as xyflow wants it). */
  parentId?: string;
  x: number;
  y: number;
  width: number;
  height: number;
}

export interface PlanGraphEdge {
  id: string;
  source: string;
  target: string;
}

export interface PlanGraphLayout {
  /** Parents always before their children. */
  nodes: PlanGraphNode[];
  edges: PlanGraphEdge[];
  width: number;
  height: number;
}

export const kindOf = (step: PlanStepInfo): PlanNodeKind => (step.type === "AgentStep" ? "agent" : step.type === "ParallelStep" ? "parallel" : "sequence");
export const childrenOf = (step: PlanStepInfo): PlanStepInfo[] => (step.type === "ParallelStep" ? (step.branches ?? step.steps ?? []) : (step.steps ?? step.branches ?? []));

interface Box {
  id: string;
  step: PlanStepInfo;
  kind: PlanNodeKind;
  x: number;
  y: number;
  width: number;
  height: number;
  children: Box[];
}

/** Places sibling boxes with dagre, left to right; a sequence chains them, parallel branches share a rank (stacked). */
function place(boxes: Box[], sequential: boolean, origin: { x: number; y: number }): void {
  if (boxes.length === 0) return;
  const g = new Graph();
  g.setGraph({ rankdir: "LR", nodesep: PLAN_GRAPH_METRICS.nodeSep, ranksep: PLAN_GRAPH_METRICS.rankSep, marginx: 0, marginy: 0 });
  g.setDefaultEdgeLabel(() => ({}));
  for (const b of boxes) g.setNode(b.id, { width: b.width, height: b.height });
  if (sequential) boxes.slice(1).forEach((b, i) => g.setEdge(boxes[i]!.id, b.id));
  dagreLayout(g);
  const raw = boxes.map((b) => {
    const n = g.node(b.id) as { x: number; y: number };
    // In a sequence the arrows join the boxes at their anchors (a tile's centre is above its node's middle): each anchor goes
    // on dagre's centre line, so the arrows run straight. Parallel branches have no arrows between them: centred.
    return { b, x: n.x - b.width / 2, y: n.y - (sequential ? anchorY(b.kind, b.height) : b.height / 2) };
  });
  const minX = Math.min(...raw.map((r) => r.x));
  const minY = Math.min(...raw.map((r) => r.y));
  for (const r of raw) {
    r.b.x = r.x - minX + origin.x;
    r.b.y = r.y - minY + origin.y;
  }
}

function measure(step: PlanStepInfo, id: string): Box {
  const { stepWidth, stepHeight, headerHeight, padding, minContainerWidth, emptyWidth, emptyHeight } = PLAN_GRAPH_METRICS;
  const kind = kindOf(step);
  if (kind === "agent") return { id, step, kind, x: 0, y: 0, width: stepWidth, height: stepHeight, children: [] };
  const children = childrenOf(step).map((c, i) => measure(c, `${id}.${i}`));
  const origin = { x: padding, y: headerHeight + padding };
  place(children, kind === "sequence", origin);
  const right = children.length === 0 ? origin.x + emptyWidth : Math.max(...children.map((c) => c.x + c.width));
  const bottom = children.length === 0 ? origin.y + emptyHeight : Math.max(...children.map((c) => c.y + c.height));
  return { id, step, kind, x: 0, y: 0, width: Math.max(minContainerWidth, right + padding), height: bottom + padding, children };
}

/**
 * The layout of a plan. The root is the plan's own sequence (a GroupStep): its children are drawn at the top level, like the
 * designer draws the steps of a workflow; any other root is drawn as one node.
 */
export function layoutPlan(root: PlanStepInfo): PlanGraphLayout {
  const top = root.type === "GroupStep" ? childrenOf(root).map((c, i) => measure(c, `n${i}`)) : [measure(root, "n0")];
  place(top, true, { x: 0, y: 0 });
  const nodes: PlanGraphNode[] = [];
  const edges: PlanGraphEdge[] = [];
  const chain = (boxes: Box[]) => boxes.slice(1).forEach((b, i) => edges.push({ id: `e:${boxes[i]!.id}->${b.id}`, source: boxes[i]!.id, target: b.id }));
  const emit = (box: Box, parentId: string | undefined) => {
    nodes.push({ id: box.id, kind: box.kind, step: box.step, ...(parentId ? { parentId } : {}), x: box.x, y: box.y, width: box.width, height: box.height });
    for (const child of box.children) emit(child, box.id);
    if (box.kind === "sequence") chain(box.children);
  };
  for (const box of top) emit(box, undefined);
  chain(top);
  return {
    nodes,
    edges,
    width: top.length === 0 ? 0 : Math.max(...top.map((b) => b.x + b.width)),
    height: top.length === 0 ? 0 : Math.max(...top.map((b) => b.y + b.height)),
  };
}

/** The state of an agent step from the state of its process; without one, pending (or skipped once the plan is over). */
export function processStatus(state: ProcessState | null | undefined, over: boolean): PlanNodeStatus {
  switch (state) {
    case "running":
      return "running";
    case "queued":
      return "queued";
    case "waitingUser":
    case "waitingCoordinator":
      return "waiting";
    case "completed":
    case "failed":
    case "cancelled":
      return state;
    default:
      return over ? "skipped" : "pending";
  }
}

/** A block from its children: what is alive first (running, then waiting), then what went wrong, then what is done. */
function blockStatus(children: PlanNodeStatus[], over: boolean): PlanNodeStatus {
  if (children.length === 0) return over ? "skipped" : "pending";
  const has = (s: PlanNodeStatus) => children.includes(s);
  if (has("running") || has("queued")) return "running";
  if (has("waiting")) return "waiting";
  if (has("failed")) return "failed";
  if (children.every((s) => s === "completed")) return "completed";
  if (children.every((s) => s === "pending")) return "pending";
  if (children.every((s) => s === "skipped")) return "skipped";
  if (has("cancelled") && !has("pending")) return "cancelled";
  // Part done, part still to come: between two steps of a running plan; a finished plan that stopped half-way.
  return over ? "partial" : "running";
}

/** The status of every node of `layout` (by node id), from the state of each agent step's process. */
export function planStatuses(layout: PlanGraphLayout, stateOf: (processId: string) => ProcessState | null | undefined, over: boolean): Map<string, PlanNodeStatus> {
  const result = new Map<string, PlanNodeStatus>();
  const children = new Map<string, PlanGraphNode[]>();
  for (const n of layout.nodes) if (n.parentId) children.set(n.parentId, [...(children.get(n.parentId) ?? []), n]);
  const visit = (n: PlanGraphNode): PlanNodeStatus => {
    const status = n.kind === "agent" ? processStatus(n.step.processId ? stateOf(n.step.processId) : undefined, over) : blockStatus((children.get(n.id) ?? []).map(visit), over);
    result.set(n.id, status);
    return status;
  };
  for (const n of layout.nodes) if (!n.parentId) visit(n);
  return result;
}
