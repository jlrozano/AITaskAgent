// Contexto del workflow en edición. Contrato de docs/designer/architecture.md §8:
// useWorkflow() → { document, layout, selection, dirty, errors, canUndo, canRedo, actions } (+ campos añadidos).
//
// Selección de steps:
//  - `selection`: el step «principal» (el último tocado). Mover, borrar, reordenar y el Inspector operan sobre él.
//  - `rangeSelection`: hermanos consecutivos (Mayús+clic); alimenta «Guardar como plantilla». Se vacía con cualquier edición.
//  - `selectedIds`: TODO lo seleccionado (principal incluido) = conjunto múltiple (Ctrl/Cmd+clic, caja con Mayús+arrastrar),
//    si no el rango, si no `[selection]`; vacío sin selección. Es lo que el lienzo pinta como seleccionado.
//  - `actions.selectStepsToggle(id)` alterna un step en el conjunto; `actions.selectSteps(ids)` lo sustituye (el último pasa
//    a ser el principal); `actions.select(id)` vuelve a un solo step. Las ediciones solo depuran ids que ya no existen.
import { createContext, useContext, useMemo, useReducer, type Dispatch, type ReactNode } from 'react';
import type { StepNodeDto, StepTypeDto, ViewportDto, WorkflowDocumentDto, WorkflowLayoutDto, XYPosition } from '../api/types';
import { executionOrder, hasDependsOn, validateDocument, type ContainerSpecLookup, type LayoutDirection, type LocalValidationError, type SlotRef, type StepPatch } from '../domain';
import { useCatalog } from './catalog';
import { initialWorkflowState, isDirty, selectedIdsOf, workflowReducer, type EditSource, type WorkflowAction, type WorkflowState } from './workflowReducer';

export interface WorkflowActions {
  /**
   * Añade un step nuevo con id `<tag>_<n>` en `parent` (null/omitido = primer nivel), en `index` (por defecto al final), y lo selecciona.
   * `at` (solo en el primer nivel): punto del lienzo donde se soltó; la caja queda ahí, ajustada. Sin `at` recibe una posición automática.
   */
  addStep: (tag: string, parent?: SlotRef | null, index?: number, at?: XYPosition) => void;
  /** Inserta un step ya construido (pegar, duplicar). Falla si algún id del subárbol ya existe. `at` como en `addStep`. */
  insertStep: (step: StepNodeDto, parent?: SlotRef | null, index?: number, at?: XYPosition) => void;
  /**
   * Inserta varios steps ya construidos (una plantilla) como UN solo paso de historial, en orden desde `index` (por defecto al
   * final). Falla entera, sin cambios, si algún id ya existe. Selecciona el primero. `at` como en `addStep` (encadena las cajas desde ahí).
   */
  insertSteps: (steps: StepNodeDto[], parent?: SlotRef | null, index?: number, at?: XYPosition) => void;
  removeStep: (id: string) => void;
  /** Cambio parcial; `patch.id` renombra (y actualiza dependsOn, layout y selección). Véase StepPatch. */
  updateStep: (id: string, patch: StepPatch) => void;
  /** Varios `updateStep` como UN solo paso de historial (edición múltiple del inspector). Todos o ninguno; no admite `patch.id`. */
  updateSteps: (patches: { id: string; patch: StepPatch }[]) => void;
  /** Cambia de hueco y/o de orden (`index` ausente = al final de la lista). Al cambiar de lista la caja pierde su posición y recibe una automática. */
  moveStep: (id: string, newParent?: SlotRef | null, index?: number) => void;
  /** Mueve `to` justo detrás de `from` en su lista (la misma; si no, `lastEditError`). Es «conectar» en el lienzo. */
  connect: (from: string, to: string) => void;
  /** Las aristas no se borran: siempre deja en `lastEditError` cómo se cambia el orden. */
  disconnect: (from: string, to: string) => void;
  /** YAML heredado: raíz al orden de ejecución efectivo y sin ningún dependsOn, en un paso de historial. */
  normalizeOrder: () => void;
  setViewport: (viewport: ViewportDto) => void;
  toggleCollapsed: (id: string) => void;
  /** Dirección del layout: `TB` (arriba → abajo, por defecto) o `LR` (izquierda → derecha). Se guarda y reordena (equivale a `arrange` con esa dirección). */
  setDirection: (direction: LayoutDirection) => void;
  /** «Ordenar»: olvida todas las posiciones guardadas y las recalcula todas con dagre. No toca el orden; un paso de historial. */
  arrange: () => void;
  /** Guarda posiciones de cajas (relativas a su padre), p. ej. al soltar una: un paso de historial; nunca cambia el documento. */
  setPositions: (positions: Record<string, XYPosition>) => void;
  setName: (name: string) => void;
  /** Claves de contenedores de tipo mapa (cases de SwitchStep). */
  addSlot: (stepId: string, container: string, key: string) => void;
  removeSlot: (stepId: string, container: string, key: string) => void;
  renameSlot: (stepId: string, container: string, from: string, to: string) => void;
  select: (id: string | null) => void;
  /** Ctrl/Cmd+clic: añade `id` al conjunto seleccionado (y lo hace principal) o lo quita si ya estaba. Ignora ids que no existen. */
  selectStepsToggle: (id: string) => void;
  /** Sustituye la selección por `ids` (caja de selección): el último es el principal; los inexistentes se descartan. */
  selectSteps: (ids: string[]) => void;
  /** Mayús+clic: amplía la selección hasta `id` si es hermano consecutivo del step seleccionado (si no, deja `lastEditError`). */
  selectRange: (id: string) => void;
  undo: () => void;
  redo: () => void;
  /** Sustituye el documento y vacía el historial. `dirty` marca «sin guardar» (workflow nuevo). */
  load: (document: WorkflowDocumentDto, layout: WorkflowLayoutDto | null, options?: { fileName?: string | null; dirty?: boolean }) => void;
  markSaved: (fileName?: string) => void;
  /** Cambia el nombre del paquete abierto sin tocar si hay cambios sin guardar. */
  renameFile: (fileName: string) => void;
  clearEditError: () => void;
}

export interface WorkflowValue {
  document: WorkflowDocumentDto;
  layout: WorkflowLayoutDto;
  selection: string | null;
  /** Hermanos consecutivos elegidos con Mayús+clic, ancla incluida; vacío con una selección simple. */
  rangeSelection: string[];
  /** Todo lo seleccionado, principal incluido (véase la cabecera del fichero); vacío sin selección. */
  selectedIds: string[];
  dirty: boolean;
  /** Validación local (ids, dependsOn, ciclos). La del backend se pide aparte con la API. */
  errors: LocalValidationError[];
  /** El documento trae algún `dependsOn` (YAML heredado): el orden de ejecución puede no ser el escrito. */
  legacyDependsOn: boolean;
  /** Orden de ejecución del primer nivel con la regla del motor (el escrito si no hay `dependsOn`). */
  executionOrder: string[];
  canUndo: boolean;
  canRedo: boolean;
  /** Nombre visible del paquete abierto (null = ninguno). */
  fileName: string | null;
  /** Última edición rechazada por el dominio (p. ej. un ciclo), para avisar al usuario. */
  lastEditError: string | null;
  /** Panel que provocó `lastEditError`: el lienzo muestra el suyo y el inspector el suyo. */
  lastEditSource: EditSource | null;
  actions: WorkflowActions;
  /** Mismas acciones, marcadas como provocadas por el inspector (sus rechazos no los muestra el lienzo). */
  inspectorActions: WorkflowActions;
}

function buildActions(
  dispatch: Dispatch<WorkflowAction>,
  source: EditSource,
  byTag: Record<string, StepTypeDto>,
  containerSpecs: ContainerSpecLookup,
): WorkflowActions {
  return {
  addStep: (tag, parent, index, at) => dispatch({ type: 'addStep', source, tag, containers: byTag[tag]?.containers ?? [], containerSpecs, parent, index, ...(at ? { at } : {}) }),
  insertStep: (step, parent, index, at) => dispatch({ type: 'insertStep', source, step, containerSpecs, parent, index, ...(at ? { at } : {}) }),
  insertSteps: (steps, parent, index, at) => dispatch({ type: 'insertSteps', source, steps, containerSpecs, parent, index, ...(at ? { at } : {}) }),
  removeStep: (id) => dispatch({ type: 'removeStep', source, id, containerSpecs }),
  updateStep: (id, patch) => dispatch({ type: 'updateStep', source, id, patch }),
  updateSteps: (patches) => dispatch({ type: 'updateSteps', source, patches }),
  moveStep: (id, parent, index) => dispatch({ type: 'moveStep', source, id, containerSpecs, parent, index }),
  connect: (from, to) => dispatch({ type: 'connect', source, from, to, containerSpecs }),
  disconnect: (from, to) => dispatch({ type: 'disconnect', source, from, to }),
  normalizeOrder: () => dispatch({ type: 'normalizeOrder', source, containerSpecs }),
  setViewport: (viewport) => dispatch({ type: 'setViewport', viewport }),
  toggleCollapsed: (id) => dispatch({ type: 'toggleCollapsed', id }),
  setDirection: (direction) => dispatch({ type: 'setDirection', direction }),
  arrange: () => dispatch({ type: 'arrange' }),
  setPositions: (positions) => dispatch({ type: 'setPositions', positions }),
  setName: (name) => dispatch({ type: 'setName', name }),
  addSlot: (stepId, container, key) => dispatch({ type: 'addSlot', source, stepId, container, key }),
  removeSlot: (stepId, container, key) => dispatch({ type: 'removeSlot', source, stepId, container, key }),
  renameSlot: (stepId, container, from, to) => dispatch({ type: 'renameSlot', source, stepId, container, from, to }),
  select: (id) => dispatch({ type: 'select', id }),
  selectStepsToggle: (id) => dispatch({ type: 'selectToggle', id }),
  selectSteps: (ids) => dispatch({ type: 'selectMany', ids }),
  selectRange: (id) => dispatch({ type: 'selectRange', source, id }),
  undo: () => dispatch({ type: 'undo' }),
  redo: () => dispatch({ type: 'redo' }),
  load: (document, layout, options = {}) =>
    dispatch({ type: 'load', document, layout, containerSpecs, fileName: options.fileName, dirty: options.dirty }),
  markSaved: (fileName) => dispatch({ type: 'markSaved', fileName }),
  renameFile: (fileName) => dispatch({ type: 'renameFile', fileName }),
  clearEditError: () => dispatch({ type: 'clearEditError' }),

  };
}

const WorkflowContext = createContext<WorkflowValue | null>(null);

export function WorkflowProvider({ children, initial }: { children: ReactNode; initial?: WorkflowState }) {
  const { byTag, containerSpecs } = useCatalog();
  const knownTags = useMemo(() => new Set(Object.keys(byTag)), [byTag]);
  const [state, dispatch] = useReducer(workflowReducer, initial ?? initialWorkflowState());

  const actions = useMemo(() => buildActions(dispatch, 'canvas', byTag, containerSpecs), [byTag, containerSpecs]);
  const inspectorActions = useMemo(() => buildActions(dispatch, 'inspector', byTag, containerSpecs), [byTag, containerSpecs]);

  const { document, layout } = state.present;
  const errors = useMemo(() => validateDocument(document, { knownTags }), [document, knownTags]);
  const legacyDependsOn = useMemo(() => hasDependsOn(document), [document]);
  const order = useMemo(() => executionOrder(document), [document]);
  const value = useMemo<WorkflowValue>(
    () => ({
      document,
      layout,
      selection: state.selection,
      rangeSelection: state.rangeSelection,
      selectedIds: selectedIdsOf(state),
      dirty: isDirty(state),
      errors,
      legacyDependsOn,
      executionOrder: order,
      canUndo: state.past.length > 0,
      canRedo: state.future.length > 0,
      fileName: state.fileName,
      lastEditError: state.lastEditError,
      lastEditSource: state.lastEditSource,
      actions,
      inspectorActions,
    }),
    [state, document, layout, errors, legacyDependsOn, order, actions, inspectorActions],
  );

  return <WorkflowContext.Provider value={value}>{children}</WorkflowContext.Provider>;
}

/** Como `useWorkflow`, pero null sin proveedor. */
export function useWorkflowOptional(): WorkflowValue | null {
  return useContext(WorkflowContext);
}

export function useWorkflow(): WorkflowValue {
  const value = useContext(WorkflowContext);
  if (!value) throw new Error('useWorkflow() necesita un <WorkflowProvider> por encima.');
  return value;
}
