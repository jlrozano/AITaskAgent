// Composición del lienzo: estado local de interacción (arrastre, arista seleccionada, destino resaltado), modelo y
// manejadores. No tiene lógica propia: la conversión está en useCanvasModel y las decisiones en los hooks y domain/.
import { useCallback, useRef, useState, type MouseEvent as ReactMouseEvent } from 'react';
import { Background, ConnectionMode, Controls, MiniMap, Panel, ReactFlow, type NodeChange } from '@xyflow/react';
import { useTheme } from '../../shared/theme';
import { useWorkflow } from '../../state';
import { CanvasContextMenu, type ContextMenuState } from './CanvasContextMenu';
import { CanvasNotice } from './CanvasNotice';
import { CanvasToolbar } from './CanvasToolbar';
import { FIT_OPTIONS, type CanvasEdge, type CanvasNode, type DragOverride } from './canvasModel';
import { ConfirmDeleteDialog } from './ConfirmDeleteDialog';
import { edgeTypes } from './edges/edgeTypes';
import { LegacyOrderNotice } from './LegacyOrderNotice';
import { nodeTypes } from './nodes/nodeTypes';
import { useCanvasHandlers } from './useCanvasHandlers';
import { useCanvasModel } from './useCanvasModel';
import { useNodeDrag } from './useNodeDrag';
import { usePaletteDrop } from './usePaletteDrop';

// Más pequeño que el de xyflow (200×150): en una ventana estrecha tapaba un step entero.
const MINIMAP_STYLE = { width: 150, height: 100 } as const;

export function CanvasView({ className }: { className?: string }) {
  const { layout, actions, selectedIds } = useWorkflow();
  const { resolved } = useTheme();
  const [drag, setDrag] = useState<DragOverride | null>(null);
  const [selectedEdge, setSelectedEdge] = useState<string | null>(null);
  const [dropTarget, setDropTarget] = useState<string | null>(null);
  const [minimap, setMinimap] = useState(true);
  const [menu, setMenu] = useState<ContextMenuState | null>(null);
  // La vista guardada solo se aplica al montar (el lienzo se vuelve a montar al cambiar de workflow).
  const initialViewport = useRef(layout.viewport).current;

  const { graph, nodes, edges } = useCanvasModel({ drag, selectedEdge, dropTarget });
  const handlers = useCanvasHandlers(graph, selectedEdge, setSelectedEdge);
  const nodeDrag = useNodeDrag(graph, setDrag);
  const paletteDrop = usePaletteDrop(graph, setDropTarget);

  // Una arista no recibe el foco del teclado al hacer clic (queda en <body>) y Supr no llegaría: el foco pasa a la sección.
  const section = useRef<HTMLElement>(null);
  const onEdgeClick = useCallback(
    (event: ReactMouseEvent, edge: CanvasEdge) => {
      handlers.onEdgeClick(event, edge);
      section.current?.focus({ preventScroll: true });
    },
    [handlers],
  );

  // Clic derecho sobre un step: menú de acciones del step (CanvasContextMenu), con «Guardar como plantilla…». Si no es de lo elegido (rango o conjunto), pasa a ser la selección.
  const onNodeContextMenu = useCallback(
    (event: ReactMouseEvent, node: CanvasNode) => {
      if (node.type === 'lane') return;
      event.preventDefault();
      if (!selectedIds.includes(node.id)) actions.select(node.id);
      setMenu({ x: event.clientX, y: event.clientY, id: node.id });
    },
    [actions, selectedIds],
  );

  const { onSelectChanges } = handlers;
  const { onPositionChanges } = nodeDrag;
  const onNodesChange = useCallback(
    (changes: NodeChange<CanvasNode>[]) => {
      onSelectChanges(changes);
      onPositionChanges(changes);
    },
    [onSelectChanges, onPositionChanges],
  );

  return (
    <section
      ref={section}
      tabIndex={-1}
      className={['canvas', className].filter(Boolean).join(' ')}
      aria-label="Lienzo"
      onKeyDown={handlers.onKeyDown}
      onKeyDownCapture={handlers.onKeyDownCapture}
      onMouseDownCapture={(event) => {
        // Mayús+clic extiende por defecto la selección de TEXTO de la página (lo pintaría de azul bajo la caja de selección).
        if (event.shiftKey) event.preventDefault();
        handlers.trackShift(event);
      }}
      onClickCapture={handlers.trackShift}
      onClick={handlers.releaseShift}
      onDragOver={paletteDrop.onDragOver}
      onDragLeave={paletteDrop.onDragLeave}
      onDrop={paletteDrop.onDrop}
    >
      <ReactFlow<CanvasNode, CanvasEdge>
        nodes={nodes}
        edges={edges}
        nodeTypes={nodeTypes}
        edgeTypes={edgeTypes}
        onNodesChange={onNodesChange}
        onEdgesChange={handlers.onEdgesChange}
        onNodeClick={handlers.onNodeClick}
        onNodeContextMenu={onNodeContextMenu}
        onEdgeClick={onEdgeClick}
        onPaneClick={handlers.onPaneClick}
        onPaneContextMenu={(event) => {
          event.preventDefault();
          setMenu({ x: event.clientX, y: event.clientY, id: null });
        }}
        onSelectionStart={handlers.onSelectionStart}
        onSelectionEnd={handlers.onSelectionEnd}
        onConnect={handlers.onConnect}
        onNodeDragStart={nodeDrag.onNodeDragStart}
        onNodeDragStop={nodeDrag.onNodeDragStop}
        onMoveEnd={(_event, viewport) => actions.setViewport(viewport)}
        {...(initialViewport ? { defaultViewport: initialViewport } : { fitView: true })}
        colorMode={resolved}
        // Asas solo de tipo source en los cuatro lados: en modo estricto no habría a dónde llegar.
        connectionMode={ConnectionMode.Loose}
        deleteKeyCode={null}
        // Mayús+arrastrar en el fondo dibuja la caja de selección (no choca con el pan, que es arrastrar sin tecla). Ctrl/Cmd+clic
        // lo resuelve useCanvasHandlers: xyflow no gestiona la multiselección por su cuenta.
        selectionKeyCode="Shift"
        multiSelectionKeyCode={null}
        fitViewOptions={FIT_OPTIONS}
        minZoom={0.2}
        maxZoom={2}
      >
        <Background gap={16} />
        <Controls showInteractive={false} />
        {minimap && <MiniMap pannable zoomable ariaLabel="Minimapa" style={MINIMAP_STYLE} />}
        <CanvasToolbar minimap={minimap} onToggleMinimap={() => setMinimap((v) => !v)} />
        <CanvasNotice />
        <LegacyOrderNotice />
        {nodes.length === 0 && (
          <Panel position="top-center" className="canvas-empty">
            Arrastra un step desde la paleta o pulsa Intro sobre él para añadirlo.
          </Panel>
        )}
      </ReactFlow>
      {menu && (
        <CanvasContextMenu
          key={`${menu.id}:${menu.x}:${menu.y}`}
          menu={menu}
          graph={graph}
          onClose={() => setMenu(null)}
          onRequestDelete={handlers.requestDelete}
        />
      )}
      <ConfirmDeleteDialog pending={handlers.pendingDelete} onConfirm={handlers.confirmDelete} onCancel={handlers.cancelDelete} />
    </section>
  );
}
