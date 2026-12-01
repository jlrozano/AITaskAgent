// Lienzo de solo lectura (vista previa de una plantilla, RF-20): pinta unos steps con su layout (o el autolayout) sin tocar el
// documento que se está editando. Lleva su propio `WorkflowProvider`: los contenedores se pliegan y despliegan solo aquí.
import '@xyflow/react/dist/style.css';
import './canvas.css';
import { useMemo } from 'react';
import { Background, ConnectionMode, Controls, ReactFlow, ReactFlowProvider } from '@xyflow/react';
import type { WorkflowDocumentDto, WorkflowLayoutDto } from '../../api/types';
import { documentToGraph, emptyLayout } from '../../domain';
import { useTheme } from '../../shared/theme';
import { WorkflowProvider, initialWorkflowState, useCatalog, useWorkflow } from '../../state';
import { toFlowEdges, toFlowNodes, type CanvasEdge, type CanvasNode } from './canvasModel';
import { edgeTypes } from './edges/edgeTypes';
import { nodeTypes } from './nodes/nodeTypes';

export interface ReadOnlyWorkflowCanvasProps {
  document: WorkflowDocumentDto;
  /** Del layout de la plantilla solo se usan los plegados y la dirección: las posiciones se calculan siempre. */
  layout?: Pick<WorkflowLayoutDto, 'collapsed' | 'direction'> | null;
  className?: string;
}

function Preview({ className }: { className?: string }) {
  const { document, layout } = useWorkflow();
  const { byTag, containerSpecs } = useCatalog();
  const { resolved } = useTheme();
  const graph = useMemo(() => documentToGraph(document, layout, { containerSpecs }), [document, layout, containerSpecs]);
  const nodes = useMemo(
    () =>
      toFlowNodes(graph, {
        selection: null,
        selectedEdge: null,
        categoryOf: (tag) => byTag[tag]?.category ?? 'other',
        stepStates: {},
        issues: new Map(),
        drag: null,
        dropTarget: null,
      }),
    [graph, byTag],
  );
  const edges = useMemo(() => toFlowEdges(graph, { selectedEdge: null }), [graph]);
  return (
    <section className={['canvas', 'canvas--preview', className].filter(Boolean).join(' ')} aria-label="Vista previa de la plantilla">
      <ReactFlow<CanvasNode, CanvasEdge>
        nodes={nodes}
        edges={edges}
        nodeTypes={nodeTypes}
        edgeTypes={edgeTypes}
        nodesDraggable={false}
        nodesConnectable={false}
        elementsSelectable={false}
        // Asas solo de tipo source en los cuatro lados: en modo estricto no habría a dónde llegar.
        connectionMode={ConnectionMode.Loose}
        deleteKeyCode={null}
        selectionKeyCode={null}
        multiSelectionKeyCode={null}
        colorMode={resolved}
        fitView
        minZoom={0.2}
        maxZoom={1.5}
      >
        <Background gap={16} />
        <Controls showInteractive={false} />
      </ReactFlow>
    </section>
  );
}

export function ReadOnlyWorkflowCanvas({ document, layout, className }: ReadOnlyWorkflowCanvasProps) {
  const { loading } = useCatalog();
  // Un estado propio por contenido.
  const initial = useMemo(
    () => (loading ? null : initialWorkflowState(document, { ...emptyLayout(), ...(layout?.collapsed ? { collapsed: layout.collapsed } : {}), ...(layout?.direction ? { direction: layout.direction } : {}) })),
    [document, layout, loading],
  );
  if (!initial) return <p className="muted">Cargando…</p>;
  return (
    <WorkflowProvider key={JSON.stringify([document, layout?.collapsed, layout?.direction])} initial={initial}>
      <ReactFlowProvider>
        <Preview className={className} />
      </ReactFlowProvider>
    </WorkflowProvider>
  );
}
