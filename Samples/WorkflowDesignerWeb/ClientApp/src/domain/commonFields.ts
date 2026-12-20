// Edición de varios steps a la vez, parte pura (sin React): qué propiedades y slots comparten, qué valor mostrar cuando los valores
// difieren y qué cambios hay que escribir en cada step. Lo usan PropertyGrid y HooksGrid; no conocen el documento, solo listas
// paralelas (el elemento i de cada lista es el step i de la selección).
import type { HookSlotDto, JsonValue } from '../api/types';
import type { FieldDescriptor } from '../features/inspector/schemaToFields';

/** Igualdad estructural de valores JSON; el orden de las claves de un objeto no cuenta, el de una lista sí. */
export function jsonEqual(a: JsonValue | undefined, b: JsonValue | undefined): boolean {
  if (a === b) return true;
  if (a === undefined || b === undefined || a === null || b === null) return false;
  if (typeof a !== 'object' || typeof b !== 'object') return false;
  if (Array.isArray(a) || Array.isArray(b)) {
    return Array.isArray(a) && Array.isArray(b) && a.length === b.length && a.every((v, i) => jsonEqual(v, b[i]));
  }
  const keys = Object.keys(a);
  return keys.length === Object.keys(b).length && keys.every((k) => k in b && jsonEqual(a[k], b[k]));
}

// ---------------------------------------------------------------------------------------------------------------------------------
// Propiedades comunes
// ---------------------------------------------------------------------------------------------------------------------------------

function allEqual<T>(items: T[], pick: (item: T) => JsonValue | undefined): boolean {
  return items.every((item) => jsonEqual(pick(item), pick(items[0]!)));
}

/** Fusiona los descriptores de una misma propiedad (mismo nombre y tipo de campo) de varios steps, o null si no son compatibles. */
function mergeDescriptors(group: FieldDescriptor[]): FieldDescriptor | null {
  const first = group[0]!;
  if (group.length === 1) return first;
  const merged: FieldDescriptor = {
    ...first,
    // Obligatoria solo si lo es en todos: si en alguno es opcional, quitarla (volver al defecto) es válido para ese step.
    required: group.every((d) => d.required),
    known: group.every((d) => d.known),
  };
  if (!allEqual(group, (d) => d.defaultValue)) delete merged.defaultValue;
  // Una restricción se aplica si alguno la tiene: lo que escribimos debe valer para todos.
  if (group.some((d) => d.literal)) merged.literal = true;
  else delete merged.literal;
  if (first.kind === 'number') {
    merged.integer = group.every((d) => d.integer);
    const mins = group.map((d) => d.min).filter((n): n is number => n !== undefined);
    const maxs = group.map((d) => d.max).filter((n): n is number => n !== undefined);
    if (mins.length > 0) merged.min = Math.max(...mins);
    else delete merged.min;
    if (maxs.length > 0) merged.max = Math.min(...maxs);
    else delete merged.max;
  }
  if (first.kind === 'enum') {
    // Solo las opciones que aceptan todos; si no queda ninguna, la propiedad no es común.
    const options = (first.options ?? []).filter((o) => group.every((d) => (d.options ?? []).some((p) => jsonEqual(p, o))));
    if (options.length === 0) return null;
    merged.options = options;
  }
  return merged;
}

/**
 * Descriptores comunes de una selección: `descriptorSets[i]` son los campos del step i. Una propiedad es común si está en todos
 * con el mismo nombre y el mismo tipo de campo (`kind`); los tipos de step pueden ser distintos. Orden: el del primer step.
 * Un `enum` solo es común con alguna opción en común (se ofrecen las comunes); el perfil y demás tipos no llevan opciones propias.
 * Con un solo step devuelve sus descriptores tal cual; sin steps, lista vacía.
 */
export function commonFields(descriptorSets: readonly (readonly FieldDescriptor[])[]): FieldDescriptor[] {
  if (descriptorSets.length === 0) return [];
  if (descriptorSets.length === 1) return [...descriptorSets[0]!];
  const result: FieldDescriptor[] = [];
  for (const candidate of descriptorSets[0]!) {
    const group: FieldDescriptor[] = [candidate];
    let common = true;
    for (const set of descriptorSets.slice(1)) {
      const match = set.find((d) => d.name === candidate.name && d.kind === candidate.kind);
      if (!match) {
        common = false;
        break;
      }
      group.push(match);
    }
    if (!common) continue;
    const merged = mergeDescriptors(group);
    if (merged) result.push(merged);
  }
  return result;
}

// ---------------------------------------------------------------------------------------------------------------------------------
// Valores
// ---------------------------------------------------------------------------------------------------------------------------------

/** Qué muestra una celda: todos ausentes, todos con el mismo valor, o valores distintos (incluye «presente en unos, ausente en otros»). */
export type AggregateValue = { state: 'absent' } | { state: 'uniform'; value: JsonValue } | { state: 'mixed' };

/** Resume el valor de una propiedad en la selección (`values[i]` = valor en el step i; undefined = ausente). */
export function aggregateValues(values: readonly (JsonValue | undefined)[]): AggregateValue {
  if (values.length === 0 || values.every((v) => v === undefined)) return { state: 'absent' };
  const first = values[0];
  if (first !== undefined && values.every((v) => jsonEqual(v, first))) return { state: 'uniform', value: first };
  return { state: 'mixed' };
}

/** Valor que se pasa a un editor de un solo valor: el uniforme; en ausente y mixto, undefined (el mixto lo avisa la celda). */
export function editorValue(aggregate: AggregateValue): JsonValue | undefined {
  return aggregate.state === 'uniform' ? aggregate.value : undefined;
}

/**
 * Valor no por defecto: algún step tiene la propiedad presente y distinta de su valor por defecto. Ausente nunca cuenta, y un valor
 * presente sin defecto declarado siempre cuenta.
 */
export function isModified(values: readonly (JsonValue | undefined)[], descriptor: Pick<FieldDescriptor, 'defaultValue'>): boolean {
  return values.some((v) => v !== undefined && !jsonEqual(v, descriptor.defaultValue));
}

/** Cambio de un step de la selección: `value` undefined quita la propiedad. */
export interface ValueChange {
  index: number;
  value: JsonValue | undefined;
}

/** Cambios que hay que escribir para dejar `next` en todos los steps; omite los que ya lo tienen (no genera ediciones vacías). */
export function changesFor(values: readonly (JsonValue | undefined)[], next: JsonValue | undefined): ValueChange[] {
  const changes: ValueChange[] = [];
  values.forEach((current, index) => {
    if (!jsonEqual(current, next)) changes.push({ index, value: next });
  });
  return changes;
}

/** Cambios para volver de `current` a `snapshot` (cada step recupera su propio valor); lo usa «Esc» al revertir una fila. */
export function revertChanges(current: readonly (JsonValue | undefined)[], snapshot: readonly (JsonValue | undefined)[]): ValueChange[] {
  const changes: ValueChange[] = [];
  snapshot.forEach((value, index) => {
    if (!jsonEqual(current[index], value)) changes.push({ index, value });
  });
  return changes;
}

// ---------------------------------------------------------------------------------------------------------------------------------
// Categorías
// ---------------------------------------------------------------------------------------------------------------------------------

export type FieldCategory = 'required' | 'optional' | 'default' | 'other';

/** Categoría de una propiedad: obligatoria, con valor por defecto, opcional, u «otra» si el esquema no la declara. */
export function categoryOf(descriptor: Pick<FieldDescriptor, 'required' | 'defaultValue' | 'known'>): FieldCategory {
  if (!descriptor.known) return 'other';
  if (descriptor.required) return 'required';
  return descriptor.defaultValue !== undefined ? 'default' : 'optional';
}

// ---------------------------------------------------------------------------------------------------------------------------------
// Slots de hooks
// ---------------------------------------------------------------------------------------------------------------------------------

/** Slots comunes de una selección: mismo nombre y misma firma en todos los tipos de step. Orden del primero. */
export function commonSlots(slotSets: readonly (readonly HookSlotDto[])[]): HookSlotDto[] {
  if (slotSets.length === 0) return [];
  return slotSets[0]!.filter((slot) =>
    slotSets.slice(1).every((set) => set.some((s) => s.name === slot.name && sameSignature(s.signature, slot.signature))),
  );
}

/** Texto de una firma sin espacios sobrantes, para compararla (el servidor la emite siempre con el mismo formato). */
export function normalizeSignature(signature: string): string {
  return signature.replace(/\s+/g, ' ').replace(/\s*([<>(),?])\s*/g, '$1').trim();
}

/**
 * Regla de compatibilidad hook ↔ slot: la firma del hook (`HookInfoDto.signature`) es igual a la del slot (`HookSlotDto.signature`)
 * como texto. El servidor emite ambas con `HookSignatures.Describe(DelegateType)`, así que la igualdad textual equivale a igualdad de
 * tipo de delegado. El servidor además admite variancia de delegados (`delegateType.IsInstanceOfType`, HookRegistry.TryGet), que el
 * cliente no puede decidir con solo el texto: esos hooks no se ofrecen aunque el servidor los aceptaría.
 */
export function sameSignature(a: string, b: string): boolean {
  return normalizeSignature(a) === normalizeSignature(b);
}
