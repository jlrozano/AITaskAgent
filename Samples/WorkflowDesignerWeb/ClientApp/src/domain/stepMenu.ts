// Lógica pura del menú contextual del lienzo y de los atajos Alt+↑/↓: destinos válidos de «Mover a…», subir/bajar, sacar de
// un contenedor, duplicar con ids únicos. El menú contextual y el inspector (lista de hijos) solo orquestan estas funciones.
import type { StepNodeDto, WorkflowDocumentDto } from '../api/types';
import { allSteps, locateStep, sameSlot, stepsInSlot, subtreeIds, type SlotRef } from './documentTree';
import { uniqueStepId } from './ids';
import { resolveSlots, type ContainerSpecLookup } from './layout';

/** Destino de un `moveStep`: hueco (null = primer nivel) y posición en su lista (ausente = al final). */
export interface MoveTarget {
  slot: SlotRef | null;
  index?: number;
}

/** «Raíz», «parallel1 › rama B», «sw › cases: x». */
export function describeMoveSlot(slot: SlotRef | null): string {
  if (!slot) return 'Raíz';
  return slot.key === undefined ? `${slot.stepId} › ${slot.container}` : `${slot.stepId} › ${slot.container}: ${slot.key}`;
}

/** Un paso arriba (`-1`) o abajo (`1`) en su lista; null si ya es el primero o el último (o no existe). */
export function moveByOffset(document: WorkflowDocumentDto, id: string, delta: -1 | 1): MoveTarget | null {
  const located = locateStep(document, id);
  if (!located) return null;
  const length = stepsInSlot(document, located.location.slot)?.length ?? 0;
  const index = located.location.index + delta;
  // El índice de `moveStep` se cuenta sobre la lista sin el step: subir es `i-1` y bajar `i+1` (queda detrás del vecino).
  return index < 0 || index >= length ? null : { slot: located.location.slot, index };
}

export interface MoveDestination {
  slot: SlotRef | null;
  label: string;
}

/**
 * Huecos a los que se puede mover `id` (al final de su lista): la raíz y cada hueco de cada step, también los de lista que el
 * catálogo declara y el documento aún no tiene (`moveStep` los crea). Quedan fuera su hueco actual y todos los del propio step
 * y de sus descendientes. Los casos nuevos de un contenedor de tipo mapa no se ofrecen: sus claves son datos del usuario.
 */
export function moveDestinations(document: WorkflowDocumentDto, id: string, lookup?: ContainerSpecLookup): MoveDestination[] {
  const located = locateStep(document, id);
  if (!located) return [];
  const own = new Set(subtreeIds(located.step));
  const current = located.location.slot;
  const destinations: MoveDestination[] = [];
  if (current !== null) destinations.push({ slot: null, label: describeMoveSlot(null) });
  for (const { step } of allSteps(document)) {
    if (own.has(step.id)) continue;
    for (const slot of resolveSlots(step, lookup)) {
      if (!sameSlot(slot.ref, current)) destinations.push({ slot: slot.ref, label: describeMoveSlot(slot.ref) });
    }
  }
  return destinations;
}

/** Justo detrás de su contenedor, en la lista de este; null si ya está en el primer nivel. */
export function moveOutTarget(document: WorkflowDocumentDto, id: string): MoveTarget | null {
  const located = locateStep(document, id);
  const slot = located?.location.slot;
  if (!slot) return null;
  const owner = locateStep(document, slot.stepId);
  return owner ? { slot: owner.location.slot, index: owner.location.index + 1 } : null;
}

function cloneFresh(step: StepNodeDto, used: Set<string>, top: boolean): StepNodeDto {
  const id = uniqueStepId(used, step.id);
  used.add(id);
  const { dependsOn: _dependsOn, containers, ...rest } = step;
  const copy: StepNodeDto = { ...structuredClone(rest), id };
  // `dependsOn` solo existe en el primer nivel y la copia queda en la lista, detrás del original: el orden es el de la lista.
  if (_dependsOn !== undefined && !top) copy.dependsOn = [..._dependsOn];
  if (containers) {
    copy.containers = Object.fromEntries(
      Object.entries(containers).map(([name, value]) => [
        name,
        Array.isArray(value)
          ? value.map((child) => cloneFresh(child, used, false))
          : Object.fromEntries(Object.entries(value).map(([key, list]) => [key, list.map((child) => cloneFresh(child, used, false))])),
      ]),
    );
  }
  return copy;
}

export interface DuplicatePlan {
  step: StepNodeDto;
  slot: SlotRef | null;
  index: number;
}

/**
 * Copia de `id` (y de su subárbol) con ids nuevos y únicos en todo el documento (`<id>_<n>`), para insertarla en la misma lista
 * justo detrás. La copia no lleva `dependsOn`. Null si el step no existe.
 */
export function planDuplicate(document: WorkflowDocumentDto, id: string): DuplicatePlan | null {
  const located = locateStep(document, id);
  if (!located) return null;
  const used = new Set(allSteps(document).map((s) => s.step.id));
  return { step: cloneFresh(located.step, used, true), slot: located.location.slot, index: located.location.index + 1 };
}
