// Menú contextual del lienzo (clic derecho). Sobre un step: subir/bajar, mover a…, sacar del contenedor, duplicar, eliminar,
// plegar y seleccionar contenido (contenedores), añadir paso aquí / insertar después, y «Guardar como plantilla…» (RF-23). Sobre el
// fondo: Ordenar, dirección del layout y añadir paso. Es, con el inspector, la forma de cambiar el orden o el contenedor de un step (arrastrar solo cambia su posición). Solo orquesta: la lógica está en domain/stepMenu.ts y cada opción es UNA acción del estado (un
// paso de historial). Se cierra con Escape, con un clic fuera o al elegir.
import { useCallback, useEffect, useLayoutEffect, useRef, useState } from 'react';
import { useReactFlow } from '@xyflow/react';
import {
  isContainerStep,
  layoutDirection,
  locateStep,
  moveByOffset,
  moveDestinations,
  moveOutTarget,
  planDuplicate,
  resolvePaletteDrop,
  resolveSlots,
  slotsOf,
  type SlotRef,
  type WorkflowGraph,
} from '../../domain';
import { useCatalog, useTemplateUi, useWorkflow } from '../../state';
import { FIT_OPTIONS } from './canvasModel';
import { MenuItem, MenuSeparator, StepTypeItems, SubMenu, menuKeyDown } from './contextMenuParts';

export interface ContextMenuState {
  x: number;
  y: number;
  /** Step sobre el que se abrió; `null` = fondo del lienzo. */
  id: string | null;
}

/** Ids que «Guardar como plantilla» recibe: el rango de hermanos si el step es de él; si no, solo ese step. */
export function templateSelection(rangeSelection: readonly string[], id: string): string[] {
  return rangeSelection.length > 1 && rangeSelection.includes(id) ? [...rangeSelection] : [id];
}

export interface CanvasContextMenuProps {
  menu: ContextMenuState;
  /** Grafo dibujado: da la posición de la caja en el destino de un movimiento. */
  graph: WorkflowGraph;
  onClose: () => void;
  /** Pide borrar un step (con la confirmación de los contenedores con hijos). */
  onRequestDelete: (id: string) => void;
}

export function CanvasContextMenu({ menu, graph, onClose, onRequestDelete }: CanvasContextMenuProps) {
  const ref = useRef<HTMLDivElement>(null);
  const closeRef = useRef(onClose);
  closeRef.current = onClose;
  const [offset, setOffset] = useState({ x: 0, y: 0 });
  const close = useCallback(() => closeRef.current(), []);

  useEffect(() => {
    ref.current?.querySelector<HTMLElement>('[role="menuitem"]:not(:disabled)')?.focus();
    const onPointer = (event: PointerEvent) => {
      if (!ref.current?.contains(event.target as Node)) close();
    };
    const onKey = (event: KeyboardEvent) => {
      if (event.key === 'Escape') close();
    };
    window.addEventListener('pointerdown', onPointer);
    window.addEventListener('keydown', onKey);
    return () => {
      window.removeEventListener('pointerdown', onPointer);
      window.removeEventListener('keydown', onKey);
    };
  }, [close, menu.id, menu.x, menu.y]);

  // Un menú largo cerca del borde de la ventana se desplaza para que quepa.
  useLayoutEffect(() => {
    const rect = ref.current?.getBoundingClientRect();
    if (!rect) return;
    setOffset({
      x: Math.min(0, window.innerWidth - rect.right - 4),
      y: Math.min(0, window.innerHeight - rect.bottom - 4),
    });
  }, [menu.id, menu.x, menu.y]);

  return (
    <div
      ref={ref}
      className="canvas-menu"
      role="menu"
      aria-label={menu.id === null ? 'Acciones del lienzo' : `Acciones de ${menu.id}`}
      style={{ left: Math.max(0, menu.x + offset.x), top: Math.max(0, menu.y + offset.y) }}
      onKeyDown={menuKeyDown}
    >
      {menu.id === null ? <PaneItems menu={menu} graph={graph} close={close} /> : <StepItems id={menu.id} close={close} onRequestDelete={onRequestDelete} />}
    </div>
  );
}

function StepItems({ id, close, onRequestDelete }: { id: string; close: () => void; onRequestDelete: (id: string) => void }) {
  const { rangeSelection, selectedIds, document, layout, actions } = useWorkflow();
  const { containerSpecs } = useCatalog();
  const { requestSave } = useTemplateUi();
  const located = locateStep(document, id);
  const ids = templateSelection(rangeSelection, id);
  const run = (action: () => void) => () => {
    action();
    close();
  };
  const saveItem = (
    <MenuItem
      disabled={document.steps.length === 0}
      onClick={run(() => requestSave(ids))}
    >
      {ids.length > 1 ? `Guardar ${ids.length} steps como plantilla…` : 'Guardar como plantilla…'}
    </MenuItem>
  );
  // Con varios steps elegidos las demás acciones serían ambiguas (actuarían solo sobre el pulsado): solo la plantilla.
  if (!located || (selectedIds.length > 1 && selectedIds.includes(id))) return saveItem;

  const { step, location } = located;
  const up = moveByOffset(document, id, -1);
  const down = moveByOffset(document, id, 1);
  const out = moveOutTarget(document, id);
  const destinations = moveDestinations(document, id, containerSpecs);
  const isContainer = isContainerStep(step, containerSpecs);
  const slots = isContainer ? resolveSlots(step, containerSpecs) : [];
  const children = slotsOf(step).flatMap((s) => s.steps.map((c) => c.id));
  const collapsed = layout.collapsed?.includes(id) ?? false;

  const moveTo = (slot: SlotRef | null) => actions.moveStep(id, slot);
  const slotLabel = (slot: SlotRef) => (slot.key === undefined ? slot.container : `${slot.container}: ${slot.key}`);
  const addAt = (tag: string, slot: SlotRef | null, index?: number) => {
    actions.addStep(tag, slot, index);
    close();
  };

  return (
    <>
      <MenuItem disabled={!up} onClick={run(() => up && actions.moveStep(id, up.slot, up.index))}>
        Subir
      </MenuItem>
      <MenuItem disabled={!down} onClick={run(() => down && actions.moveStep(id, down.slot, down.index))}>
        Bajar
      </MenuItem>
      <SubMenu label="Mover a…" disabled={destinations.length === 0}>
        {destinations.map((d) => (
          <MenuItem key={d.label} onClick={run(() => moveTo(d.slot))}>
            {d.label}
          </MenuItem>
        ))}
      </SubMenu>
      <MenuItem disabled={!out} onClick={run(() => out && actions.moveStep(id, out.slot, out.index))}>
        Sacar del contenedor
      </MenuItem>
      <MenuSeparator />
      <MenuItem
        onClick={run(() => {
          const plan = planDuplicate(document, id);
          if (plan) actions.insertStep(plan.step, plan.slot, plan.index);
        })}
      >
        Duplicar
      </MenuItem>
      <MenuItem onClick={run(() => onRequestDelete(id))}>Eliminar</MenuItem>
      {isContainer && (
        <>
          <MenuSeparator />
          <MenuItem onClick={run(() => actions.toggleCollapsed(id))}>{collapsed ? 'Desplegar' : 'Plegar'}</MenuItem>
          <MenuItem disabled={children.length === 0} onClick={run(() => actions.selectSteps(children))}>
            Seleccionar contenido
          </MenuItem>
          {slots.map((slot) => (
            <SubMenu key={slotLabel(slot.ref)} label={slots.length === 1 ? 'Añadir paso aquí' : `Añadir paso en «${slotLabel(slot.ref)}»`}>
              <StepTypeItems onPick={(tag) => addAt(tag, slot.ref)} />
            </SubMenu>
          ))}
        </>
      )}
      <MenuSeparator />
      <SubMenu label="Insertar después de…">
        <StepTypeItems onPick={(tag) => addAt(tag, location.slot, location.index + 1)} />
      </SubMenu>
      <MenuSeparator />
      {saveItem}
    </>
  );
}

function PaneItems({ menu, graph, close }: { menu: ContextMenuState; graph: WorkflowGraph; close: () => void }) {
  const { actions, layout } = useWorkflow();
  const { fitView, screenToFlowPosition } = useReactFlow();
  const current = layoutDirection(layout);
  return (
    <>
      <MenuItem
        onClick={() => {
          actions.arrange();
          requestAnimationFrame(() => void fitView({ ...FIT_OPTIONS, duration: 200 }));
          close();
        }}
      >
        Ordenar
      </MenuItem>
      {(['TB', 'LR'] as const).map((direction) => (
        <MenuItem
          key={direction}
          onClick={() => {
            actions.setDirection(direction);
            // El nuevo layout llega en el siguiente render; se encuadra después (igual que los botones de la barra).
            requestAnimationFrame(() => void fitView({ ...FIT_OPTIONS, duration: 200 }));
            close();
          }}
        >
          {direction === 'TB' ? 'Ordenar en vertical (arriba → abajo)' : 'Ordenar en horizontal (izquierda → derecha)'}
          {direction === current ? ' ✓' : ''}
        </MenuItem>
      ))}
      <SubMenu label="Añadir paso…">
        <StepTypeItems
          onPick={(tag) => {
            const point = screenToFlowPosition({ x: menu.x, y: menu.y });
            const { slot } = resolvePaletteDrop(graph, point);
            actions.addStep(tag, slot, undefined, slot === null ? point : undefined);
            close();
          }}
        />
      </SubMenu>
    </>
  );
}
