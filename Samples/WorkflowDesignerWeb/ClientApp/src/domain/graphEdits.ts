// Operaciones de edición inmutables sobre el documento. Cada una devuelve un documento nuevo (comparte lo que no
// cambia) o lanza `EditError` con un mensaje para el usuario; nunca deja el documento a medias.
import type { ContainerSpecDto, ContainerValue, JsonValue, StepNodeDto, WorkflowDocumentDto } from '../api/types';
import { collectIds, findStep, isMapContainer, locateStep, sameSlot, stepsInSlot, subtreeIds, type SlotRef } from './documentTree';
import { IMPLICIT_GROUP_TAG, isValidStepId } from './ids';
import type { ContainerSpecLookup } from './layout';
import { executionOrder, findCycle, hasDependsOn } from './validation';

export class EditError extends Error {
  constructor(message: string) {
    super(message);
    this.name = 'EditError';
  }
}

/**
 * Cambio parcial de un step. En los campos estructurales `null` quita la clave; `undefined` la deja como está.
 * En `properties`, una clave con valor `undefined` se quita y las demás se fusionan con las existentes.
 */
export interface StepPatch {
  id?: string;
  type?: string | null;
  dependsOn?: string[] | null;
  inputSchema?: string | null;
  outputSchema?: string | null;
  /** Hooks por slot; `null` o un mapa vacío los quita todos. */
  hooks?: Record<string, string> | null;
  /** `null` o una lista vacía quita la clave. */
  validators?: string[] | null;
  resultValidators?: string[] | null;
  properties?: Record<string, JsonValue | undefined>;
}

/** Step nuevo con sus contenedores vacíos (lista → `[]`, mapa → `{}`) y sin propiedades. */
export function createStepNode(id: string, tag: string | undefined, containers: readonly ContainerSpecDto[] = []): StepNodeDto {
  const step: StepNodeDto = { id, properties: {} };
  if (tag !== undefined) step.type = tag;
  if (containers.length > 0) {
    step.containers = Object.fromEntries(containers.map((c) => [c.name, c.kind === 'map' ? {} : []]));
  }
  return step;
}

// ---------------------------------------------------------------------------------------------------------------
// Utilidades internas de reconstrucción
// ---------------------------------------------------------------------------------------------------------------

/** Aplica `fn` al step `id` dondequiera que esté, reconstruyendo solo el camino hasta él. */
function mapStep(steps: StepNodeDto[], id: string, fn: (step: StepNodeDto) => StepNodeDto): StepNodeDto[] {
  let changed = false;
  const next = steps.map((step) => {
    if (step.id === id) {
      changed = true;
      return fn(step);
    }
    if (!step.containers) return step;
    let containersChanged = false;
    const containers: Record<string, ContainerValue> = {};
    for (const [name, value] of Object.entries(step.containers)) {
      if (isMapContainer(value)) {
        const map: Record<string, StepNodeDto[]> = {};
        let mapChanged = false;
        for (const [key, list] of Object.entries(value)) {
          const mapped = mapStep(list, id, fn);
          if (mapped !== list) mapChanged = true;
          map[key] = mapped;
        }
        if (mapChanged) containersChanged = true;
        containers[name] = mapChanged ? map : value;
      } else {
        const mapped = mapStep(value, id, fn);
        if (mapped !== value) containersChanged = true;
        containers[name] = mapped;
      }
    }
    if (!containersChanged) return step;
    changed = true;
    return { ...step, containers };
  });
  return changed ? next : steps;
}

function withSlot(
  document: WorkflowDocumentDto,
  slot: SlotRef | null,
  fn: (steps: StepNodeDto[]) => StepNodeDto[],
): WorkflowDocumentDto {
  const current = stepsInSlot(document, slot);
  if (current === undefined) throw new EditError('El contenedor de destino no existe.');
  if (slot === null) return { ...document, steps: fn(current) };
  const steps = mapStep(document.steps, slot.stepId, (owner) => {
    const value = owner.containers![slot.container]!;
    const replaced: ContainerValue = isMapContainer(value) ? { ...value, [slot.key!]: fn(current) } : fn(current);
    return { ...owner, containers: { ...owner.containers, [slot.container]: replaced } };
  });
  return { ...document, steps };
}

/**
 * Contenedores ausentes y vacíos. El catálogo declara contenedores que el documento puede no traer (un SwitchStep
 * sin `default`); el lienzo les dibuja calle, así que se pueden soltar steps en ellos:
 *  - Al insertar o mover a un hueco de un contenedor declarado pero ausente, se crea vacío (`[]`, o `{ clave: [] }`
 *    si el hueco es de un mapa). Sin `containerSpecs`, o si el catálogo no lo declara, sigue siendo un error.
 *  - Al quedar vacío un contenedor de lista tras quitar o mover su último hijo, se elimina del documento para no
 *    dejar `default: []` en el YAML, salvo que sea el único contenedor que declara el step (el cuerpo de un
 *    Group/Loop/Parallel, que el motor espera). El catálogo no marca contenedores obligatorios; esta es la regla
 *    mínima mientras no lo haga. Los mapas (`cases`) nunca se eliminan: sus claves son datos del usuario.
 */
function declaredContainers(document: WorkflowDocumentDto, stepId: string, specs?: ContainerSpecLookup) {
  const owner = findStep(document, stepId);
  return owner ? specs?.(owner.type ?? IMPLICIT_GROUP_TAG) : undefined;
}

function ensureSlot(document: WorkflowDocumentDto, slot: SlotRef | null, specs?: ContainerSpecLookup): WorkflowDocumentDto {
  if (slot === null || stepsInSlot(document, slot) !== undefined) return document;
  const owner = findStep(document, slot.stepId);
  if (!owner || (owner.containers && slot.container in owner.containers)) return document;
  const spec = declaredContainers(document, slot.stepId, specs)?.find((c) => c.name === slot.container);
  if (!spec || (spec.kind === 'map') !== (slot.key !== undefined)) return document;
  const created: ContainerValue = spec.kind === 'map' ? { [slot.key!]: [] } : [];
  return {
    ...document,
    steps: mapStep(document.steps, slot.stepId, (s) => ({ ...s, containers: { ...s.containers, [slot.container]: created } })),
  };
}

function pruneEmptySlot(document: WorkflowDocumentDto, slot: SlotRef | null, specs?: ContainerSpecLookup): WorkflowDocumentDto {
  if (slot === null || slot.key !== undefined || stepsInSlot(document, slot)?.length !== 0) return document;
  const declared = declaredContainers(document, slot.stepId, specs);
  if (!declared || declared.length < 2 || !declared.some((c) => c.name === slot.container && c.kind === 'list')) return document;
  return {
    ...document,
    steps: mapStep(document.steps, slot.stepId, (s) => {
      const { [slot.container]: _empty, ...rest } = s.containers ?? {};
      const { containers: _old, ...bare } = s;
      return Object.keys(rest).length > 0 ? { ...bare, containers: rest } : bare;
    }),
  };
}

/** Quita ids de los `dependsOn` del primer nivel; un `dependsOn` que queda vacío desaparece. */
function dropDependencies(steps: StepNodeDto[], removed: ReadonlySet<string>): StepNodeDto[] {
  let changed = false;
  const next = steps.map((step) => {
    if (!step.dependsOn?.some((d) => removed.has(d))) return step;
    changed = true;
    const dependsOn = step.dependsOn.filter((d) => !removed.has(d));
    const { dependsOn: _old, ...rest } = step;
    return dependsOn.length > 0 ? { ...rest, dependsOn } : rest;
  });
  return changed ? next : steps;
}

function withoutDependsOn(step: StepNodeDto): StepNodeDto {
  if (step.dependsOn === undefined) return step;
  const { dependsOn: _old, ...rest } = step;
  return rest;
}

function clampIndex(index: number | undefined, length: number): number {
  if (index === undefined || index > length) return length;
  return Math.max(0, index);
}

// ---------------------------------------------------------------------------------------------------------------
// Operaciones públicas
// ---------------------------------------------------------------------------------------------------------------

/** Inserta `step` (con sus hijos) en `slot` (null = primer nivel) en `index` (por defecto al final). */
export function insertStep(
  document: WorkflowDocumentDto,
  step: StepNodeDto,
  slot: SlotRef | null = null,
  index?: number,
  containerSpecs?: ContainerSpecLookup,
): WorkflowDocumentDto {
  const used = new Set(collectIds(document));
  for (const id of subtreeIds(step)) {
    if (!isValidStepId(id)) throw new EditError(`El id «${id}» no es válido: no puede estar vacío ni contener «/».`);
    if (used.has(id)) throw new EditError(`Ya existe un step con id «${id}».`);
  }
  const placed = slot === null ? step : withoutDependsOn(step);
  return withSlot(ensureSlot(document, slot, containerSpecs), slot, (steps) => {
    const at = clampIndex(index, steps.length);
    return [...steps.slice(0, at), placed, ...steps.slice(at)];
  });
}

/** Quita el step y sus descendientes, y las dependencias que apuntaban a cualquiera de ellos. */
export function removeStep(document: WorkflowDocumentDto, id: string, containerSpecs?: ContainerSpecLookup): WorkflowDocumentDto {
  const located = locateStep(document, id);
  if (!located) throw new EditError(`No existe el step «${id}».`);
  const removed = new Set(subtreeIds(located.step));
  const without = pruneEmptySlot(
    withSlot(document, located.location.slot, (steps) => steps.filter((s) => s.id !== id)),
    located.location.slot,
    containerSpecs,
  );
  return { ...without, steps: dropDependencies(without.steps, removed) };
}

export function updateStep(document: WorkflowDocumentDto, id: string, patch: StepPatch): WorkflowDocumentDto {
  const located = locateStep(document, id);
  if (!located) throw new EditError(`No existe el step «${id}».`);
  const newId = patch.id ?? id;
  if (newId !== id) {
    if (!isValidStepId(newId)) throw new EditError(`El id «${newId}» no es válido: no puede estar vacío ni contener «/».`);
    if (collectIds(document).includes(newId)) throw new EditError(`Ya existe un step con id «${newId}».`);
  }
  if (patch.dependsOn && patch.dependsOn.length > 0 && located.location.slot !== null) {
    throw new EditError('«dependsOn» solo se admite en los steps del primer nivel.');
  }

  const apply = (step: StepNodeDto): StepNodeDto => {
    const next: StepNodeDto = { ...step, id: newId };
    for (const key of ['type', 'dependsOn', 'inputSchema', 'outputSchema'] as const) {
      const value = patch[key];
      if (value === undefined) continue;
      if (value === null || (key === 'dependsOn' && Array.isArray(value) && value.length === 0)) delete next[key];
      else (next as unknown as Record<string, unknown>)[key] = value;
    }
    for (const key of ['hooks', 'validators', 'resultValidators'] as const) {
      const value = patch[key];
      if (value === undefined) continue;
      const empty = value === null || (Array.isArray(value) ? value.length === 0 : Object.keys(value).length === 0);
      if (empty) delete next[key];
      else (next as unknown as Record<string, unknown>)[key] = value;
    }
    if (patch.properties) {
      const properties = { ...step.properties };
      for (const [key, value] of Object.entries(patch.properties)) {
        if (value === undefined) delete properties[key];
        else properties[key] = value;
      }
      next.properties = properties;
    }
    return next;
  };

  let steps = mapStep(document.steps, id, apply);
  if (newId !== id) {
    steps = steps.map((s) => (s.dependsOn?.includes(id) ? { ...s, dependsOn: s.dependsOn.map((d) => (d === id ? newId : d)) } : s));
  }
  return { ...document, steps };
}

/**
 * Mueve un step a otro hueco (o al primer nivel con `target` null) en `index`, contado sobre la lista de destino
 * sin el step. Al salir del primer nivel pierde su `dependsOn` y las dependencias que otros tenían sobre él.
 */
export function moveStep(
  document: WorkflowDocumentDto,
  id: string,
  target: SlotRef | null,
  index?: number,
  containerSpecs?: ContainerSpecLookup,
): WorkflowDocumentDto {
  const located = locateStep(document, id);
  if (!located) throw new EditError(`No existe el step «${id}».`);
  if (target && subtreeIds(located.step).includes(target.stepId)) {
    throw new EditError('Un step no puede moverse dentro de sí mismo.');
  }
  const ensured = ensureSlot(document, target, containerSpecs);
  if (stepsInSlot(ensured, target) === undefined) throw new EditError('El contenedor de destino no existe.');

  const leavingTop = located.location.slot === null && target !== null;
  let step = located.step;
  let doc = withSlot(ensured, located.location.slot, (steps) => steps.filter((s) => s.id !== id));
  if (leavingTop) {
    step = withoutDependsOn(step);
    doc = { ...doc, steps: dropDependencies(doc.steps, new Set([id])) };
  }
  const moved = withSlot(doc, target, (steps) => {
    const at = clampIndex(index, steps.length);
    return [...steps.slice(0, at), step, ...steps.slice(at)];
  });
  return sameSlot(located.location.slot, target) ? moved : pruneEmptySlot(moved, located.location.slot, containerSpecs);
}

// El orden de ejecución es el de la lista (la raíz o el hueco de un contenedor). Las «flechas» del lienzo solo lo
// reflejan: conectar `from → to` reordena la lista; las aristas no se borran.

export const SAME_LIST_MESSAGE = 'Solo se unen steps de la misma lista: para llevar un step a otro contenedor, arrástralo.';
export const EDGE_DELETE_MESSAGE = 'Las flechas no se borran: el orden se cambia moviendo el step (arrástralo, conecta o usa subir/bajar).';

/** Mueve `to` justo detrás de `from` en su lista. Ambos tienen que estar en la misma lista. */
export function connect(document: WorkflowDocumentDto, from: string, to: string): WorkflowDocumentDto {
  if (from === to) throw new EditError('Un step no puede ir detrás de sí mismo.');
  const source = locateStep(document, from);
  const target = locateStep(document, to);
  if (!source) throw new EditError(`No existe el step «${from}».`);
  if (!target) throw new EditError(`No existe el step «${to}».`);
  if (!sameSlot(source.location.slot, target.location.slot)) throw new EditError(SAME_LIST_MESSAGE);
  if (target.location.index === source.location.index + 1) return document;
  // Índice contado sobre la lista sin `to` (contrato de moveStep).
  const at = source.location.index < target.location.index ? source.location.index + 1 : source.location.index;
  return moveStep(document, to, target.location.slot, at);
}

/** Borrar una arista no existe: siempre se rechaza con un aviso que explica cómo cambiar el orden. */
export function disconnect(_document: WorkflowDocumentDto, _from: string, _to: string): WorkflowDocumentDto {
  throw new EditError(EDGE_DELETE_MESSAGE);
}

function stripDependsOn(steps: StepNodeDto[]): StepNodeDto[] {
  return steps.map((step) => {
    const bare = withoutDependsOn(step);
    if (!bare.containers) return bare;
    const containers: Record<string, ContainerValue> = {};
    for (const [name, value] of Object.entries(bare.containers)) {
      containers[name] = isMapContainer(value)
        ? Object.fromEntries(Object.entries(value).map(([k, list]) => [k, stripDependsOn(list)]))
        : stripDependsOn(value);
    }
    return { ...bare, containers };
  });
}

/**
 * YAML heredado → lista lineal: reordena el primer nivel al orden de ejecución del motor (`executionOrder`) y quita
 * todos los `dependsOn` (también los anidados, que el motor rechaza). Con un ciclo no hay orden que conservar: error.
 */
export function normalizeOrder(document: WorkflowDocumentDto): WorkflowDocumentDto {
  if (!hasDependsOn(document)) return document;
  const cycle = findCycle(document);
  if (cycle) throw new EditError(`No se puede normalizar: hay un ciclo de dependencias (${cycle.join(' → ')}).`);
  const byId = new Map(document.steps.map((s) => [s.id, s]));
  return { ...document, steps: stripDependsOn(executionOrder(document).map((id) => byId.get(id)!)) };
}

// ---------------------------------------------------------------------------------------------------------------
// Claves de contenedores de tipo mapa (cases de SwitchStep)
// ---------------------------------------------------------------------------------------------------------------

function withMapContainer(
  document: WorkflowDocumentDto,
  stepId: string,
  container: string,
  fn: (map: Record<string, StepNodeDto[]>) => Record<string, StepNodeDto[]>,
): WorkflowDocumentDto {
  const located = locateStep(document, stepId);
  const value = located?.step.containers?.[container];
  if (!located || value === undefined || !isMapContainer(value)) {
    throw new EditError(`«${stepId}» no tiene un contenedor de tipo mapa llamado «${container}».`);
  }
  return {
    ...document,
    steps: mapStep(document.steps, stepId, (s) => ({ ...s, containers: { ...s.containers, [container]: fn(value) } })),
  };
}

export function addSlotKey(document: WorkflowDocumentDto, stepId: string, container: string, key: string): WorkflowDocumentDto {
  return withMapContainer(document, stepId, container, (map) => {
    const normalized = key.trim().toLowerCase();
    if (!normalized) throw new EditError('La clave no puede estar vacía.');
    if (Object.keys(map).some((k) => k.trim().toLowerCase() === normalized)) throw new EditError(`La clave «${key}» ya existe.`);
    return { ...map, [key]: [] };
  });
}

/** Quita una clave y los steps que contenía (y las dependencias hacia ellos). */
export function removeSlotKey(document: WorkflowDocumentDto, stepId: string, container: string, key: string): WorkflowDocumentDto {
  let removed: string[] = [];
  const doc = withMapContainer(document, stepId, container, (map) => {
    removed = (map[key] ?? []).flatMap(subtreeIds);
    const { [key]: _gone, ...rest } = map;
    return rest;
  });
  return { ...doc, steps: dropDependencies(doc.steps, new Set(removed)) };
}

/** Renombra una clave conservando su posición en el mapa. */
export function renameSlotKey(
  document: WorkflowDocumentDto,
  stepId: string,
  container: string,
  from: string,
  to: string,
): WorkflowDocumentDto {
  if (from === to) return document;
  return withMapContainer(document, stepId, container, (map) => {
    if (!(from in map)) throw new EditError(`La clave «${from}» no existe.`);
    const normalized = to.trim().toLowerCase();
    if (!normalized) throw new EditError('La clave no puede estar vacía.');
    if (Object.keys(map).some((k) => k !== from && k.trim().toLowerCase() === normalized)) {
      throw new EditError(`La clave «${to}» ya existe.`);
    }
    return Object.fromEntries(Object.entries(map).map(([k, v]) => [k === from ? to : k, v]));
  });
}

// ---------------------------------------------------------------------------------------------------------------
// Consultas para formularios (inspector)
// ---------------------------------------------------------------------------------------------------------------

/**
 * Motivo por el que `candidate` no sirve como nuevo id de `currentId`, o `null` si sirve (o no cambia).
 * Misma regla que aplica `updateStep` al renombrar, para avisar antes de intentarlo.
 */
export function stepIdError(document: WorkflowDocumentDto, currentId: string, candidate: string): string | null {
  if (candidate === currentId) return null;
  if (!isValidStepId(candidate)) return 'El id no puede estar vacío, ni contener «/», ni tener espacios en los extremos.';
  if (collectIds(document).includes(candidate)) return `Ya existe un step con id «${candidate}».`;
  return null;
}

/**
 * Motivo por el que `candidate` no sirve como clave de un contenedor de tipo mapa que ya tiene `keys`, o `null`.
 * `current` es la clave que se renombra (null al dar de alta). Misma regla que `addSlotKey`/`renameSlotKey`.
 */
export function slotKeyError(keys: readonly string[], current: string | null, candidate: string): string | null {
  if (candidate === current) return null;
  const normalized = candidate.trim().toLowerCase();
  if (!normalized) return 'La clave no puede estar vacía.';
  if (keys.some((k) => k !== current && k.trim().toLowerCase() === normalized)) return `La clave «${candidate}» ya existe.`;
  return null;
}
