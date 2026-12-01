// Recorrido y consulta del árbol del documento. Puro: sin React ni efectos.
import type { ContainerValue, StepNodeDto, WorkflowDocumentDto } from '../api/types';

/** Hueco de un contenedor donde viven steps: una lista (`steps`) o una entrada de un mapa (`cases.invoice`). */
export interface SlotRef {
  /** Id del step contenedor. */
  stepId: string;
  /** Nombre de la propiedad contenedora. */
  container: string;
  /** Clave dentro del mapa; ausente si el contenedor es una lista. */
  key?: string;
}

export interface StepLocation {
  /** `null` = primer nivel del documento. */
  slot: SlotRef | null;
  index: number;
  /** Profundidad: 0 en el primer nivel. */
  depth: number;
}

export interface Slot {
  ref: SlotRef;
  steps: StepNodeDto[];
}

export function isMapContainer(value: ContainerValue): value is Record<string, StepNodeDto[]> {
  return !Array.isArray(value);
}

/** Huecos de un step en el orden de sus contenedores y, en un mapa, de sus claves. */
export function slotsOf(step: StepNodeDto): Slot[] {
  const slots: Slot[] = [];
  for (const [container, value] of Object.entries(step.containers ?? {})) {
    if (isMapContainer(value)) {
      for (const [key, steps] of Object.entries(value)) slots.push({ ref: { stepId: step.id, container, key }, steps });
    } else {
      slots.push({ ref: { stepId: step.id, container }, steps: value });
    }
  }
  return slots;
}

export function sameSlot(a: SlotRef | null, b: SlotRef | null): boolean {
  if (a === null || b === null) return a === b;
  return a.stepId === b.stepId && a.container === b.container && a.key === b.key;
}

export type StepVisitor = (step: StepNodeDto, location: StepLocation) => void | 'skip';

/** Recorrido en preorden (padre antes que hijos). Devolver `'skip'` no entra en los hijos de ese step. */
export function walkSteps(document: WorkflowDocumentDto, visit: StepVisitor): void {
  const walk = (steps: StepNodeDto[], slot: SlotRef | null, depth: number) => {
    steps.forEach((step, index) => {
      if (visit(step, { slot, index, depth }) === 'skip') return;
      for (const child of slotsOf(step)) walk(child.steps, child.ref, depth + 1);
    });
  };
  walk(document.steps, null, 0);
}

export interface LocatedStep {
  step: StepNodeDto;
  location: StepLocation;
}

export function allSteps(document: WorkflowDocumentDto): LocatedStep[] {
  const result: LocatedStep[] = [];
  walkSteps(document, (step, location) => {
    result.push({ step, location });
  });
  return result;
}

export function locateStep(document: WorkflowDocumentDto, id: string): LocatedStep | undefined {
  let found: LocatedStep | undefined;
  walkSteps(document, (step, location) => {
    if (found) return 'skip';
    if (step.id === id) found = { step, location };
    return undefined;
  });
  return found;
}

export function findStep(document: WorkflowDocumentDto, id: string): StepNodeDto | undefined {
  return locateStep(document, id)?.step;
}

/** Step contenedor de `id`: `null` si está en el primer nivel, `undefined` si no existe. */
export function parentOf(document: WorkflowDocumentDto, id: string): StepNodeDto | null | undefined {
  const located = locateStep(document, id);
  if (!located) return undefined;
  return located.location.slot ? findStep(document, located.location.slot.stepId) ?? null : null;
}

export function isTopLevel(document: WorkflowDocumentDto, id: string): boolean {
  return document.steps.some((s) => s.id === id);
}

/** Todos los ids del documento, anidados incluidos (con repeticiones si las hay). */
export function collectIds(document: WorkflowDocumentDto): string[] {
  return allSteps(document).map((s) => s.step.id);
}

/** Ids de `id` y de todos sus descendientes. */
export function subtreeIds(step: StepNodeDto): string[] {
  const ids = [step.id];
  for (const slot of slotsOf(step)) for (const child of slot.steps) ids.push(...subtreeIds(child));
  return ids;
}

/** ¿`id` está dentro de `ancestorId` (a cualquier profundidad)? Un step no es descendiente de sí mismo. */
export function isDescendant(document: WorkflowDocumentDto, ancestorId: string, id: string): boolean {
  const ancestor = findStep(document, ancestorId);
  return ancestor ? subtreeIds(ancestor).slice(1).includes(id) : false;
}

/** Steps de un hueco, o `undefined` si el hueco no existe. */
export function stepsInSlot(document: WorkflowDocumentDto, slot: SlotRef | null): StepNodeDto[] | undefined {
  if (slot === null) return document.steps;
  const owner = findStep(document, slot.stepId);
  const value = owner?.containers?.[slot.container];
  if (value === undefined) return undefined;
  if (isMapContainer(value)) return slot.key === undefined ? undefined : value[slot.key];
  return slot.key === undefined ? value : undefined;
}
