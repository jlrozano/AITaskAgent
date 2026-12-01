// Estado del workflow en edición: documento + layout (posiciones libres por caja, dirección y plegados) con historial
// (deshacer/rehacer), selección y «sin guardar». Mover una caja es solo cambiar su posición: el orden y la pertenencia a un
// contenedor cambian únicamente con moveStep/connect (menú contextual, inspector).
// Puro: las operaciones de dominio que fallan (EditError) no cambian nada y dejan el mensaje en `lastEditError`.
import type { ContainerSpecDto, StepNodeDto, ViewportDto, WorkflowDocumentDto, WorkflowLayoutDto, XYPosition } from '../api/types';
import {
  EditError,
  addSlotKey,
  connect,
  createStepNode,
  disconnect,
  emptyLayout,
  findStep,
  insertStep,
  locateStep,
  moveStep,
  normalizeOrder,
  positionsOnInsert,
  removeSlotKey,
  removeStep,
  renameSlotKey,
  sameSlot,
  siblingRange,
  subtreeIds,
  uniqueStepId,
  updateStep,
  type ContainerSpecLookup,
  type LayoutDirection,
  type SlotRef,
  type StepPatch,
} from '../domain';

/** Lo que guarda el historial: el documento y su layout (el layout también se guarda en disco). */
export interface Snapshot {
  document: WorkflowDocumentDto;
  layout: WorkflowLayoutDto;
  /** Revisión: cambia con cada edición y vuelve a su valor al deshacer; `dirty` = revisión ≠ la guardada. */
  revision: number;
}

/** Quién provocó la última edición rechazada: cada panel muestra solo las suyas. */
export type EditSource = 'canvas' | 'inspector';

export interface WorkflowState {
  /** Nombre del fichero en el workspace (null = nuevo, aún sin guardar). */
  fileName: string | null;
  present: Snapshot;
  past: Snapshot[];
  future: Snapshot[];
  selection: string | null;
  /**
   * Rango de hermanos consecutivos elegido con Mayús+clic (para «Guardar como plantilla»): incluye `selection` (el ancla) y
   * está vacío con una selección simple. Cualquier edición del documento lo vacía.
   */
  rangeSelection: string[];
  /**
   * Conjunto arbitrario de steps elegido con Ctrl/Cmd+clic o con la caja de selección: incluye `selection` (el principal, el
   * último tocado) y está vacío con una selección simple. Excluyente con `rangeSelection`. Las ediciones no lo vacían: solo
   * depuran los ids que ya no existen (y siguen los renombrados). Usa `selectedIds` para leer «lo que está seleccionado».
   */
  multiSelection: string[];
  savedRevision: number;
  nextRevision: number;
  lastEditError: string | null;
  lastEditSource: EditSource | null;
}

export const HISTORY_LIMIT = 100;

export type WorkflowAction = (
  | { type: 'load'; document: WorkflowDocumentDto; layout: WorkflowLayoutDto | null; fileName?: string | null; containerSpecs?: ContainerSpecLookup; dirty?: boolean }
  | { type: 'addStep'; tag: string; containers: readonly ContainerSpecDto[]; containerSpecs?: ContainerSpecLookup; parent?: SlotRef | null; index?: number; at?: XYPosition }
  | { type: 'insertStep'; step: StepNodeDto; containerSpecs?: ContainerSpecLookup; parent?: SlotRef | null; index?: number; at?: XYPosition }
  | { type: 'insertSteps'; steps: StepNodeDto[]; containerSpecs?: ContainerSpecLookup; parent?: SlotRef | null; index?: number; at?: XYPosition }
  | { type: 'removeStep'; id: string; containerSpecs?: ContainerSpecLookup }
  | { type: 'updateStep'; id: string; patch: StepPatch }
  | { type: 'updateSteps'; patches: { id: string; patch: StepPatch }[] }
  | { type: 'moveStep'; id: string; containerSpecs?: ContainerSpecLookup; parent?: SlotRef | null; index?: number }
  | { type: 'connect'; from: string; to: string; containerSpecs?: ContainerSpecLookup }
  | { type: 'disconnect'; from: string; to: string }
  | { type: 'normalizeOrder'; containerSpecs?: ContainerSpecLookup }
  | { type: 'setViewport'; viewport: ViewportDto }
  | { type: 'toggleCollapsed'; id: string }
  | { type: 'setDirection'; direction: LayoutDirection }
  | { type: 'arrange' }
  | { type: 'setPositions'; positions: Record<string, XYPosition> }
  | { type: 'setName'; name: string }
  | { type: 'addSlot'; stepId: string; container: string; key: string }
  | { type: 'removeSlot'; stepId: string; container: string; key: string }
  | { type: 'renameSlot'; stepId: string; container: string; from: string; to: string }
  | { type: 'select'; id: string | null }
  | { type: 'selectRange'; id: string }
  | { type: 'selectToggle'; id: string }
  | { type: 'selectMany'; ids: string[] }
  | { type: 'undo' }
  | { type: 'redo' }
  | { type: 'markSaved'; fileName?: string }
  | { type: 'renameFile'; fileName: string }
  | { type: 'clearEditError' }
) & { /** Origen de la edición (por defecto `canvas`). */ source?: EditSource };

export function emptyDocument(name = 'nuevo-workflow'): WorkflowDocumentDto {
  return { name, steps: [] };
}

export function initialWorkflowState(document: WorkflowDocumentDto = emptyDocument(), layout: WorkflowLayoutDto | null = null): WorkflowState {
  return {
    fileName: null,
    present: { document, layout: layout ?? emptyLayout(), revision: 0 },
    past: [],
    future: [],
    selection: null,
    rangeSelection: [],
    multiSelection: [],
    savedRevision: 0,
    nextRevision: 1,
    lastEditError: null,
    lastEditSource: null,
  };
}

/**
 * Todo lo seleccionado, con el principal incluido: el conjunto múltiple si lo hay, si no el rango de hermanos y si no el
 * step principal solo (vacío sin selección).
 */
export function selectedIdsOf(state: Pick<WorkflowState, 'selection' | 'rangeSelection' | 'multiSelection'>): string[] {
  if (state.multiSelection.length > 0) return state.multiSelection;
  if (state.rangeSelection.length > 0) return state.rangeSelection;
  return state.selection === null ? [] : [state.selection];
}

export function isDirty(state: WorkflowState): boolean {
  return state.present.revision !== state.savedRevision;
}

/** Aplica un cambio con historial. `mutate` puede lanzar EditError: entonces el estado no cambia. */
function commit(
  state: WorkflowState,
  mutate: (snapshot: Snapshot) => Pick<Snapshot, 'document' | 'layout'>,
  extra: Partial<WorkflowState> = {},
): WorkflowState {
  let next: Pick<Snapshot, 'document' | 'layout'>;
  try {
    next = mutate(state.present);
  } catch (error) {
    if (error instanceof EditError) return { ...state, lastEditError: error.message };
    throw error;
  }
  if (next.document === state.present.document && next.layout === state.present.layout) {
    return { ...state, lastEditError: null, ...extra };
  }
  return {
    ...state,
    past: [...state.past, state.present].slice(-HISTORY_LIMIT),
    future: [],
    present: { ...next, revision: state.nextRevision },
    nextRevision: state.nextRevision + 1,
    lastEditError: null,
    ...extra,
  };
}

/** Quita del layout (plegados y posiciones) los ids borrados. */
function withoutIds(layout: WorkflowLayoutDto, ids: readonly string[]): WorkflowLayoutDto {
  const collapsed = layout.collapsed?.filter((c) => !ids.includes(c));
  return { ...withoutPositions(layout, ids), ...(collapsed ? { collapsed } : {}) };
}

/** Layout sin la posición guardada de `ids` (lo demás, intacto; el mismo objeto si no había ninguna). */
function withoutPositions(layout: WorkflowLayoutDto, ids: readonly string[]): WorkflowLayoutDto {
  const kept = Object.entries(layout.positions).filter(([id]) => !ids.includes(id));
  return kept.length === Object.keys(layout.positions).length ? layout : { ...layout, positions: Object.fromEntries(kept) };
}

function renameInLayout(layout: WorkflowLayoutDto, from: string, to: string): WorkflowLayoutDto {
  if (from === to) return layout;
  const collapsed = layout.collapsed?.map((c) => (c === from ? to : c));
  const at = layout.positions[from];
  const { [from]: _old, ...others } = layout.positions;
  return { ...layout, positions: at ? { ...others, [to]: at } : layout.positions, ...(collapsed ? { collapsed } : {}) };
}

/** Layout con `positions` fusionadas (las de `extra` mandan); mismo objeto si no cambia nada. */
function withPositions(layout: WorkflowLayoutDto, extra: Record<string, XYPosition>): WorkflowLayoutDto {
  const changed = Object.entries(extra).some(([id, p]) => layout.positions[id]?.x !== p.x || layout.positions[id]?.y !== p.y);
  return changed ? { ...layout, positions: { ...layout.positions, ...extra } } : layout;
}

/** Layout con `direction` y sin posiciones guardadas; el mismo objeto si ya era así. */
function arranged(layout: WorkflowLayoutDto, direction: LayoutDirection): WorkflowLayoutDto {
  if ((layout.direction ?? 'TB') === direction && Object.keys(layout.positions).length === 0) return layout;
  return { ...layout, direction, positions: {} };
}

/** Layout tras insertar `ids`: si entran por el lienzo en el primer nivel (`at`), con su posición y la fijada de sus hermanos. */
function placedAt(s: Snapshot, document: WorkflowDocumentDto, ids: string[], action: { parent?: SlotRef | null; at?: XYPosition; containerSpecs?: ContainerSpecLookup }): WorkflowLayoutDto {
  if (!action.at || (action.parent ?? null) !== null) return s.layout;
  const positions = positionsOnInsert(s.document, document, s.layout, ids, action.at, action.containerSpecs ? { containerSpecs: action.containerSpecs } : {});
  return withPositions(s.layout, positions);
}

const EDIT_TYPES: ReadonlySet<WorkflowAction['type']> = new Set([
  'addStep', 'insertStep', 'insertSteps', 'selectRange', 'removeStep', 'updateStep', 'updateSteps', 'moveStep', 'connect', 'disconnect', 'normalizeOrder', 'addSlot', 'removeSlot', 'renameSlot',
]);

/** Acciones que cambian el documento o el layout pero no deshacen un rango elegido (la vista no es una edición). */
const KEEPS_RANGE: ReadonlySet<WorkflowAction['type']> = new Set(['selectRange', 'setViewport', 'clearEditError']);

export function workflowReducer(state: WorkflowState, action: WorkflowAction): WorkflowState {
  let next = applyAction(state, action);
  // Un rango de hermanos solo vale mientras el documento no cambia (un id borrado o movido lo rompería).
  if (next.rangeSelection.length > 0 && !KEEPS_RANGE.has(action.type) && (next.present !== state.present || action.type === 'select')) {
    next = { ...next, rangeSelection: [] };
  }
  // Una edición que cambia de principal (añadir, insertar) deja atrás el conjunto; si no, solo se depuran sus ids muertos.
  if (next.multiSelection.length > 0 && next.selection !== null && !next.multiSelection.includes(next.selection)) next = { ...next, multiSelection: [] };
  if (next.multiSelection.length > 0 && next.present !== state.present) next = pruneMulti(next);
  if (next.lastEditError === null) return next.lastEditSource === null ? next : { ...next, lastEditSource: null };
  return EDIT_TYPES.has(action.type) ? { ...next, lastEditSource: action.source ?? 'canvas' } : next;
}

/** Tras una edición, deshacer o rehacer: quita del conjunto múltiple los steps que ya no existen. */
function pruneMulti(state: WorkflowState): WorkflowState {
  const alive = state.multiSelection.filter((id) => findStep(state.present.document, id));
  if (alive.length === state.multiSelection.length) return state;
  const selection = state.selection !== null && alive.includes(state.selection) ? state.selection : (alive[alive.length - 1] ?? null);
  return { ...state, multiSelection: alive.length > 1 ? alive : [], selection };
}

function applyAction(state: WorkflowState, action: WorkflowAction): WorkflowState {
  switch (action.type) {
    case 'load': {
      const layout = { ...emptyLayout(), ...action.layout, positions: action.layout?.positions ?? {} };
      const fresh = initialWorkflowState(action.document, layout);
      const revision = state.nextRevision;
      return { ...fresh, fileName: action.fileName ?? null, present: { ...fresh.present, revision }, savedRevision: action.dirty ? -1 : revision, nextRevision: revision + 1 };
    }
    case 'addStep': {
      const id = uniqueStepId(state.present.document, action.tag);
      const step = createStepNode(id, action.tag, action.containers);
      return commit(
        state,
        (s) => {
          const document = insertStep(s.document, step, action.parent ?? null, action.index, action.containerSpecs);
          return { document, layout: placedAt(s, document, [id], action) };
        },
        { selection: id },
      );
    }
    case 'insertStep':
      return commit(
        state,
        (s) => {
          const document = insertStep(s.document, action.step, action.parent ?? null, action.index, action.containerSpecs);
          return { document, layout: placedAt(s, document, [action.step.id], action) };
        },
        { selection: action.step.id },
      );
    case 'insertSteps': {
      // Una inserción de varios steps (plantilla) es UN paso de historial: todos o ninguno.
      if (action.steps.length === 0) return state;
      return commit(
        state,
        (s) => {
          let document = s.document;
          action.steps.forEach((step, i) => {
            document = insertStep(document, step, action.parent ?? null, action.index === undefined ? undefined : action.index + i, action.containerSpecs);
          });
          return { document, layout: placedAt(s, document, action.steps.map((step) => step.id), action) };
        },
        { selection: action.steps[0]!.id },
      );
    }
    case 'removeStep': {
      const step = findStep(state.present.document, action.id);
      const ids = step ? subtreeIds(step) : [action.id];
      return commit(
        state,
        (s) => ({ document: removeStep(s.document, action.id, action.containerSpecs), layout: withoutIds(s.layout, ids) }),
        state.selection !== null && ids.includes(state.selection) ? { selection: null } : {},
      );
    }
    case 'updateStep': {
      const newId = action.patch.id;
      return commit(
        state,
        (s) => ({
          document: updateStep(s.document, action.id, action.patch),
          layout: newId ? renameInLayout(s.layout, action.id, newId) : s.layout,
        }),
        newId
          ? {
              ...(state.selection === action.id ? { selection: newId } : {}),
              multiSelection: state.multiSelection.map((id) => (id === action.id ? newId : id)),
            }
          : {},
      );
    }
    case 'updateSteps': {
      // Edición de varios steps a la vez (inspector con multiselección): UN paso de historial, todos o ninguno (un error de uno no aplica nada).
      if (action.patches.length === 0) return state;
      return commit(state, (s) => ({
        document: action.patches.reduce((doc, { id, patch }) => updateStep(doc, id, patch), s.document),
        layout: s.layout,
      }));
    }
    case 'moveStep':
      return commit(state, (s) => {
        const document = moveStep(s.document, action.id, action.parent ?? null, action.index, action.containerSpecs);
        // Su posición es relativa a su padre: si cambia de lista deja de valer y recibe una automática. En la misma lista (subir,
        // bajar) la caja se queda donde está: solo cambian las flechas.
        const before = locateStep(s.document, action.id)?.location.slot ?? null;
        return { document, layout: sameSlot(before, action.parent ?? null) ? s.layout : withoutPositions(s.layout, [action.id]) };
      });
    case 'connect':
      // Conectar A → B mueve B justo detrás de A en su lista: el orden de la lista es el de ejecución.
      return commit(state, (s) => ({ document: connect(s.document, action.from, action.to), layout: s.layout }));
    case 'normalizeOrder':
      // Un solo paso de historial: raíz al orden efectivo del motor y sin ningún dependsOn.
      return commit(state, (s) => ({ document: normalizeOrder(s.document), layout: s.layout }));
    case 'disconnect':
      return commit(state, (s) => ({ document: disconnect(s.document, action.from, action.to), layout: s.layout }));
    case 'setViewport':
      // La vista no es una edición: no entra en el historial ni marca «sin guardar», pero se guarda con el layout.
      return { ...state, present: { ...state.present, layout: { ...state.present.layout, viewport: action.viewport } } };
    case 'toggleCollapsed':
      return commit(state, (s) => {
        const collapsed = s.layout.collapsed ?? [];
        const next = collapsed.includes(action.id) ? collapsed.filter((c) => c !== action.id) : [...collapsed, action.id];
        return { document: s.document, layout: { ...s.layout, collapsed: next } };
      });
    case 'setDirection':
      // Cambiar la dirección guarda la nueva Y reordena (todas las posiciones se recalculan con dagre): una edición, un paso de
      // historial. Repetir la dirección actual es lo mismo que «Ordenar».
      return commit(state, (s) => ({ document: s.document, layout: arranged(s.layout, action.direction) }));
    case 'arrange':
      // «Ordenar»: olvida todas las posiciones; el layout automático las recalcula todas con dagre. No cambia el orden.
      return commit(state, (s) => ({ document: s.document, layout: arranged(s.layout, s.layout.direction ?? 'TB') }));
    case 'setPositions':
      // Soltar una caja: solo posiciones, jamás el documento. Un solo paso de historial; sin cambio efectivo no hay paso.
      return commit(state, (s) => ({ document: s.document, layout: withPositions(s.layout, action.positions) }));
    case 'setName':
      return commit(state, (s) => ({ document: s.document.name === action.name ? s.document : { ...s.document, name: action.name }, layout: s.layout }));
    case 'addSlot':
      return commit(state, (s) => ({ document: addSlotKey(s.document, action.stepId, action.container, action.key), layout: s.layout }));
    case 'removeSlot':
      return commit(state, (s) => ({ document: removeSlotKey(s.document, action.stepId, action.container, action.key), layout: s.layout }));
    case 'renameSlot':
      return commit(state, (s) => ({ document: renameSlotKey(s.document, action.stepId, action.container, action.from, action.to), layout: s.layout }));
    case 'selectRange': {
      // Mayús+clic: el ancla es la selección actual; el rango son los hermanos consecutivos hasta `id`.
      const anchor = state.selection;
      if (anchor === null) return { ...state, selection: action.id, rangeSelection: [], multiSelection: [], lastEditError: null };
      const range = siblingRange(state.present.document, anchor, action.id);
      if (!range) return { ...state, lastEditError: 'Solo se pueden elegir varios steps si son hermanos consecutivos de una misma lista.' };
      return { ...state, rangeSelection: range.length > 1 ? range : [], multiSelection: [], lastEditError: null };
    }
    case 'selectToggle': {
      // Ctrl/Cmd+clic: añade o quita `id` del conjunto (si había un rango, parte de él). El principal pasa a ser el último añadido.
      if (!findStep(state.present.document, action.id)) return state;
      const current = selectedIdsOf(state);
      const ids = current.includes(action.id) ? current.filter((i) => i !== action.id) : [...current, action.id];
      const added = !current.includes(action.id);
      const selection = added ? action.id : state.selection !== null && ids.includes(state.selection) ? state.selection : (ids[ids.length - 1] ?? null);
      return { ...state, selection, multiSelection: ids.length > 1 ? ids : [], rangeSelection: [], lastEditError: null };
    }
    case 'selectMany': {
      // Caja de selección: sustituye el conjunto; el principal es el último de la lista.
      const ids = [...new Set(action.ids)].filter((id) => findStep(state.present.document, id));
      return { ...state, selection: ids[ids.length - 1] ?? null, multiSelection: ids.length > 1 ? ids : [], rangeSelection: [], lastEditError: null };
    }
    case 'select':
      // Cambiar de selección descarta el aviso pendiente y el conjunto múltiple: era de otra cosa.
      return state.selection === action.id && state.multiSelection.length === 0
        ? state
        : { ...state, selection: action.id, multiSelection: [], lastEditError: null };
    case 'undo': {
      const previous = state.past[state.past.length - 1];
      if (!previous) return state;
      return {
        ...state,
        past: state.past.slice(0, -1),
        future: [state.present, ...state.future],
        present: previous,
        selection: state.selection && findStep(previous.document, state.selection) ? state.selection : null,
        lastEditError: null,
      };
    }
    case 'redo': {
      const [next, ...rest] = state.future;
      if (!next) return state;
      return {
        ...state,
        past: [...state.past, state.present],
        future: rest,
        present: next,
        selection: state.selection && findStep(next.document, state.selection) ? state.selection : null,
        lastEditError: null,
      };
    }
    case 'markSaved':
      return { ...state, savedRevision: state.present.revision, fileName: action.fileName ?? state.fileName };
    case 'renameFile':
      return state.fileName === action.fileName ? state : { ...state, fileName: action.fileName };
    case 'clearEditError':
      return state.lastEditError === null ? state : { ...state, lastEditError: null };
  }
}
