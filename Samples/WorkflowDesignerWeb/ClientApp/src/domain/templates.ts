// Plantillas de steps: destinos de inserción, rango de hermanos consecutivos (Mayús+clic) y reglas de nombres que el
// formulario comprueba antes de pedir al servidor. Puro: sin React ni efectos.
import type { JsonSchema, JsonValue, WorkflowDocumentDto, XYPosition } from '../api/types';
import { allSteps, locateStep, sameSlot, stepsInSlot, type SlotRef } from './documentTree';
import { insertionPointFor, type InsertionPoint } from './placement';
import { resolveSlots, type ContainerSpecLookup } from './layout';

/** Dónde puede caer una plantilla: un hueco (null = primer nivel) y la posición en su lista (ausente = al final). */
export interface InsertDestination {
  id: string;
  label: string;
  slot: SlotRef | null;
  index?: number;
  /** Posición relativa al anfitrión del hueco (solo cuando se soltó con el cursor). */
  position?: XYPosition;
}

/** «Primer nivel», «sw › default», «sw › cases: x». */
export function describeSlot(slot: SlotRef | null): string {
  if (!slot) return 'Primer nivel';
  return slot.key === undefined ? `${slot.stepId} › ${slot.container}` : `${slot.stepId} › ${slot.container}: ${slot.key}`;
}

const slotKey = (slot: SlotRef | null) => (slot ? `${slot.stepId}/${slot.container}/${slot.key ?? ''}` : '');

/**
 * Destinos posibles (RF-21): tras el step seleccionado en su lista, el final del primer nivel y el final de cada hueco de cada
 * contenedor del documento (un caso de Switch, `default`, una rama de Parallel, el cuerpo de un Loop o Group), también los que
 * el catálogo declara y el documento aún no tiene.
 */
export function insertionDestinations(document: WorkflowDocumentDto, selectedId: string | null, lookup?: ContainerSpecLookup): InsertDestination[] {
  const destinations: InsertDestination[] = [];
  const located = selectedId ? locateStep(document, selectedId) : undefined;
  if (located) {
    destinations.push({
      id: `after:${located.step.id}`,
      label: `${describeSlot(located.location.slot)}, tras ${located.step.id}`,
      slot: located.location.slot,
      index: located.location.index + 1,
    });
  }
  destinations.push({ id: 'root:end', label: 'Primer nivel, al final', slot: null });
  for (const { step } of allSteps(document)) {
    for (const slot of resolveSlots(step, lookup)) destinations.push({ id: `slot:${slotKey(slot.ref)}`, label: `${describeSlot(slot.ref)} (al final)`, slot: slot.ref });
  }
  return destinations;
}

/** El destino que corresponde a la regla de inserción de la paleta (el de «clic»): el de la lista con ese hueco y posición. */
export function defaultDestination(destinations: readonly InsertDestination[], point: InsertionPoint): InsertDestination {
  const match = destinations.find((d) => sameSlot(d.slot, point.slot) && d.index === point.index);
  return match ?? destinations.find((d) => sameSlot(d.slot, point.slot)) ?? destinations[0]!;
}

/** Destino de la paleta con la selección actual (atajo de `insertionPointFor` + `defaultDestination`). */
export function clickDestination(document: WorkflowDocumentDto, selectedId: string | null, lookup?: ContainerSpecLookup): InsertDestination {
  return defaultDestination(insertionDestinations(document, selectedId, lookup), insertionPointFor(document, selectedId, lookup));
}

/**
 * Hermanos consecutivos entre `anchorId` y `targetId` (ambos incluidos, en orden de lista), o null si no están en la misma
 * lista. Con el mismo id devuelve ese solo.
 */
export function siblingRange(document: WorkflowDocumentDto, anchorId: string, targetId: string): string[] | null {
  const a = locateStep(document, anchorId);
  const b = locateStep(document, targetId);
  if (!a || !b || !sameSlot(a.location.slot, b.location.slot)) return null;
  const list = stepsInSlot(document, a.location.slot);
  if (!list) return null;
  const [from, to] = a.location.index <= b.location.index ? [a.location.index, b.location.index] : [b.location.index, a.location.index];
  return list.slice(from, to + 1).map((s) => s.id);
}

const PARAMETER_NAME = /^[A-Za-z_][A-Za-z0-9_]*$/;
const RESERVED_PARAMETERS: ReadonlySet<string> = new Set(['id', 'type', 'steps']);
const PREFIX = /^[A-Za-z_][A-Za-z0-9_.-]*$/;

/** Error de un nombre de parámetro de plantilla (mismas reglas que el Core), o null. */
export function parameterNameError(name: string): string | null {
  if (name === '') return 'Escribe un nombre.';
  if (!PARAMETER_NAME.test(name)) return 'Usa letras, números y «_», sin empezar por un número.';
  if (RESERVED_PARAMETERS.has(name)) return `«${name}» está reservado (id, type y steps).`;
  return null;
}

/** Error del prefijo de instancia (vacío vale: sin prefijo), o null. */
export function prefixError(prefix: string): string | null {
  if (prefix === '') return null;
  if (prefix.length > 60) return 'El prefijo admite 60 caracteres como máximo.';
  if (!PREFIX.test(prefix)) return 'Empieza por una letra o «_»; después, letras, números, «_», «.» y «-».';
  return null;
}

/**
 * Parámetros obligatorios (en `required` y sin `default`) que no tienen valor: bloquean «Insertar». Un texto vacío cuenta como
 * sin valor. Es la misma regla con la que el formulario pone el `*`.
 */
export function missingRequiredParameters(parameters: JsonSchema | undefined, values: Record<string, JsonValue>): string[] {
  return (parameters?.required ?? []).filter((name) => parameters?.properties?.[name]?.default === undefined && (values[name] === undefined || values[name] === ''));
}
