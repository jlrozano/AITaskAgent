// The read-only graph of a plan (or of a YAML workflow run from the folder), compact like an ETL canvas: agent steps as small
// square tiles (name and process id under them), sequences and parallel blocks as frames that wrap their children, arrows
// from tile to tile for the order, and the live state of each node on the node itself. Loaded on demand (React.lazy in AgentsDemo.tsx): @xyflow/react and dagre are only downloaded when a plan is shown.
import "@xyflow/react/dist/style.css";
import "./planGraph.css";
import { createContext, memo, useCallback, useContext, useMemo, type KeyboardEvent } from "react";
import { Background, Controls, Handle, MarkerType, Position, ReactFlow, type Edge, type NodeMouseHandler, type NodeProps } from "@xyflow/react";
import type { PlanStepInfo, ProcessState } from "../agentFlow.ts";
import { layoutPlan, planStatusLabel, planStatuses, type PlanNodeStatus } from "./planLayout.ts";
import { useT } from "../i18n/react.tsx";
import { PLAN_STATUS_GLYPHS, agentInitials, buildPlanNodes, type GraphNode } from "./planNodes.ts";

export interface PlanGraphProps {
  /** The tree of the plan (`plan.started` and a proposed plan carry the same one). */
  root: PlanStepInfo;
  /** The state of each process of the plan by its id (absent: it has not started). */
  states: Readonly<Record<string, ProcessState | null>>;
  /** The plan is over: a step that never started is drawn as skipped, not pending. */
  over: boolean;
  /** Clicking (or Enter on) an agent step that has a process. */
  onSelectProcess?: ((processId: string) => void) | undefined;
  /** The process selected in the side panel: its tile is highlighted. */
  selectedProcessId?: string | null | undefined;
  /** Accessible name of the graph. */
  label: string;
  /** Upper bound of the height of the graph area, in px. */
  maxHeight?: number;
}

const SelectContext = createContext<string | null>(null);

function tooltip(step: PlanStepInfo, status: PlanNodeStatus): string {
  return [step.agent ? `${step.agent} · ${step.processId ?? step.id}` : step.id, step.task ?? "", planStatusLabel(status)].filter(Boolean).join("\n");
}

// What is drawn; the bounds the arrows use are the nodes' own `handles` (planNodes.ts), which match these positions: inside an
// agent step's tile they sit at the middle of the tile's sides, in a container at the middle of the frame's.
const Handles = () => (
  <>
    <Handle type="target" position={Position.Left} isConnectable={false} />
    <Handle type="source" position={Position.Right} isConnectable={false} />
  </>
);

/** The state as a dot with its glyph (the label is in the node's tooltip and accessible name). */
const Mark = ({ status }: { status: PlanNodeStatus }) => (
  <span className="kd-gmark" data-status={status} aria-hidden="true">
    {PLAN_STATUS_GLYPHS[status]}
  </span>
);

const StepNode = memo(function StepNode({ data }: NodeProps<GraphNode>) {
  const selected = useContext(SelectContext);
  const isSelected = selected !== null && data.step.processId === selected;
  const name = data.step.agent ?? data.step.id;
  return (
    <div className={["kd-gnode kd-gstep", `kd-gstate--${data.status}`, isSelected && "is-selected", data.clickable && "is-clickable"].filter(Boolean).join(" ")} title={tooltip(data.step, data.status)}>
      <span className="kd-gtile">
        <span className="kd-gtile__face" aria-hidden="true">{agentInitials(name)}</span>
        <Mark status={data.status} />
        <Handles />
      </span>
      <span className="kd-gstep__agent">{name}</span>
      <code className="kd-gstep__pid">{data.step.processId ?? data.step.id}</code>
    </div>
  );
});

const BlockNode = memo(function BlockNode({ data }: NodeProps<GraphNode>) {
  const { t } = useT();
  return (
    <div className={["kd-gnode kd-gblock", `kd-gstate--${data.status}`].join(" ")} data-kind={data.kind} title={tooltip(data.step, data.status)}>
      <Handles />
      <div className="kd-gblock__header">
        <span className="kd-gblock__kind">{t(data.kind === "parallel" ? "plan.block.parallel" : "plan.block.sequence")}</span>
        <span className="kd-gblock__id">{data.step.id}</span>
        <Mark status={data.status} />
      </div>
    </div>
  );
});

const nodeTypes = { step: StepNode, block: BlockNode };
const FIT = { padding: 0.08, maxZoom: 1 } as const;

export default function PlanGraph({ root, states, over, onSelectProcess, selectedProcessId, label, maxHeight = 420 }: PlanGraphProps) {
  // The nodes carry their accessible names and tooltips in the language of the page: a new language draws them again.
  const { lang } = useT();
  const layout = useMemo(() => layoutPlan(root), [root]);
  // The states as a key: a new record with the same states does not draw the nodes again.
  const statesKey = JSON.stringify(states);
  const statuses = useMemo(() => planStatuses(layout, (id) => states[id], over), [layout, statesKey, over]);
  const nodes = useMemo<GraphNode[]>(() => buildPlanNodes(layout, statuses, !!onSelectProcess), [layout, statuses, onSelectProcess, lang]);
  const edges = useMemo<Edge[]>(
    () => layout.edges.map((e) => ({ ...e, type: "smoothstep", className: "kd-gedge", focusable: false, selectable: false, markerEnd: { type: MarkerType.ArrowClosed, width: 12, height: 12, color: "var(--muted)" } })),
    [layout],
  );
  const select = useCallback((node: GraphNode) => {
    if (node.data.clickable && node.data.step.processId) onSelectProcess?.(node.data.step.processId);
  }, [onSelectProcess]);
  const onNodeClick = useCallback<NodeMouseHandler<GraphNode>>((_, node) => select(node), [select]);
  // Keyboard: Enter or Space on a focused agent step selects its process, as a click does.
  const onKeyDown = (e: KeyboardEvent<HTMLDivElement>) => {
    if (e.key !== "Enter" && e.key !== " ") return;
    const id = (e.target as HTMLElement).closest?.(".react-flow__node")?.getAttribute("data-id");
    const node = id ? nodes.find((n) => n.id === id) : undefined;
    if (node) {
      e.preventDefault();
      select(node);
    }
  };
  // The card follows the layout (fit at most at 100 %), never shorter than the zoom buttons need.
  const height = Math.round(Math.min(maxHeight, Math.max(124, layout.height + 44)));
  return (
    <SelectContext.Provider value={selectedProcessId ?? null}>
      <div className="kd-graph" style={{ height }} role="group" aria-label={label} onKeyDown={onKeyDown}>
        <ReactFlow<GraphNode, Edge>
          nodes={nodes}
          edges={edges}
          nodeTypes={nodeTypes}
          onNodeClick={onNodeClick}
          nodesDraggable={false}
          nodesConnectable={false}
          elementsSelectable={false}
          deleteKeyCode={null}
          selectionKeyCode={null}
          multiSelectionKeyCode={null}
          // Inside the thread: the wheel scrolls the thread, not the graph (zoom with the buttons or a pinch).
          zoomOnScroll={false}
          panOnScroll={false}
          preventScrolling={false}
          zoomOnDoubleClick={false}
          colorMode="system"
          fitView
          fitViewOptions={FIT}
          minZoom={0.3}
          maxZoom={1.5}
        >
          <Background gap={16} />
          <Controls showInteractive={false} fitViewOptions={FIT} />
        </ReactFlow>
      </div>
    </SelectContext.Provider>
  );
}
