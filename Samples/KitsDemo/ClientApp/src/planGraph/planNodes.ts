// The React Flow nodes of a plan graph (PlanGraph.tsx), apart from the component so they can be tested without a DOM.
import { Position, type Node, type NodeHandle } from "@xyflow/react";
import type { PlanStepInfo } from "../agentFlow.ts";
import { t } from "../i18n/index.ts";
import { PLAN_GRAPH_METRICS, anchorY, planStatusLabel, type PlanGraphLayout, type PlanNodeKind, type PlanNodeStatus } from "./planLayout.ts";

export type GraphData = { kind: PlanNodeKind; step: PlanStepInfo; status: PlanNodeStatus; clickable: boolean };
export type GraphNode = Node<GraphData, "step" | "block">;

/** Side of the square box of a handle, in px: the size React Flow's stylesheet gives `.react-flow__handle`. */
export const HANDLE_SIZE = 6;

/**
 * The two handles of a node, where the rendered `<Handle>`s sit: the target at the middle of the left side, the source at
 * the middle of the right one; of the tile for an agent step (centred at the top of its node, its labels under it), of the
 * frame for a container. x and y are the top-left corner of the handle's box, relative to the node. Declared on every node
 * because the graph builds new node objects whenever a state changes: React Flow takes a new node that has neither `handles`
 * nor `measured` as unmeasured and drops its handle bounds, and a box of fixed size is never measured again, so the arrows to
 * and from it would vanish while the plan runs.
 */
export function nodeHandles(kind: PlanNodeKind, width: number, height: number): NodeHandle[] {
  const side = kind === "agent" ? PLAN_GRAPH_METRICS.tileSize : width;
  const left = (width - side) / 2;
  const y = anchorY(kind, height) - HANDLE_SIZE / 2;
  return [
    { type: "target", position: Position.Left, x: left - HANDLE_SIZE / 2, y, width: HANDLE_SIZE, height: HANDLE_SIZE },
    { type: "source", position: Position.Right, x: left + side - HANDLE_SIZE / 2, y, width: HANDLE_SIZE, height: HANDLE_SIZE },
  ];
}

/** The glyph of each state in the corner of a tile (and in a container's header): the state never depends on colour alone. */
export const PLAN_STATUS_GLYPHS: Record<PlanNodeStatus, string> = {
  pending: "",
  queued: "…",
  running: "▸",
  waiting: "?",
  completed: "✓",
  failed: "✕",
  cancelled: "⊘",
  skipped: "–",
  partial: "◐",
};

/**
 * What a tile shows for an agent: the initials of its first two words (`code-reviewer`: CR); for one word, its first letter
 * and the first consonant after it, so the usual names differ (researcher RS, reviewer RV, writer WR).
 */
export function agentInitials(name: string): string {
  const words = name.replace(/(\p{Ll})(\p{Lu})/gu, "$1 $2").split(/[^\p{L}\p{N}]+/u).filter(Boolean);
  if (words.length === 0) return "?";
  if (words.length > 1) return ([...words[0]!][0]! + [...words[1]!][0]!).toUpperCase();
  const [first, ...rest] = [...words[0]!];
  const next = rest.find((c) => !/[aeiouáéíóúü]/iu.test(c)) ?? rest[0] ?? "";
  return (first! + next).toUpperCase();
}

/** The nodes of `layout` with the state each one shows; agent steps with a process are clickable when `selectable`. */
export function buildPlanNodes(layout: PlanGraphLayout, statuses: ReadonlyMap<string, PlanNodeStatus>, selectable: boolean): GraphNode[] {
  return layout.nodes.map((n) => {
    const clickable = n.kind === "agent" && !!n.step.processId && selectable;
    const status = statuses.get(n.id) ?? "pending";
    return {
      id: n.id,
      type: n.kind === "agent" ? "step" : "block",
      position: { x: n.x, y: n.y },
      width: n.width,
      height: n.height,
      handles: nodeHandles(n.kind, n.width, n.height),
      ...(n.parentId ? { parentId: n.parentId, extent: "parent" as const } : {}),
      draggable: false,
      selectable: false,
      connectable: false,
      focusable: clickable,
      ...(clickable ? { ariaRole: "button" as const } : { ariaRole: "group" as const }),
      ariaLabel: n.kind === "agent" ? `${n.step.agent ?? n.step.id} ${n.step.processId ?? ""}: ${planStatusLabel(status)}` : t(n.kind === "parallel" ? "plan.block.parallelAria" : "plan.block.sequenceAria", { id: n.step.id, status: planStatusLabel(status) }),
      data: { kind: n.kind, step: n.step, status, clickable },
    };
  });
}
