// Filtro del combobox: puro y sin React, para poder probarlo con listas de cientos de modelos.

export interface ComboboxOption {
  /** Lo que se guarda al elegir. */
  value: string;
  /** Texto que se muestra y por el que también se filtra; por defecto, el valor. */
  label?: string;
}

export interface FilterResult {
  /** Las primeras `limit` coincidencias, en orden de relevancia. */
  items: ComboboxOption[];
  /** Coincidencias totales (puede superar `items.length`). */
  total: number;
}

function normalize(text: string): string {
  return text.normalize('NFD').replace(/\p{Diacritic}/gu, '').toLowerCase();
}

/**
 * Coincidencias de `query`: cada palabra (separadas por espacios) debe aparecer, sin distinguir mayúsculas ni tildes, en el
 * valor o en la etiqueta. Primero las que empiezan por la consulta, luego el resto en su orden original.
 */
export function filterOptions(options: readonly ComboboxOption[], query: string, limit = 100): FilterResult {
  const normalized = normalize(query).trim();
  const words = normalized.split(/\s+/).filter(Boolean);
  if (words.length === 0) return { items: options.slice(0, limit), total: options.length };
  const starts: ComboboxOption[] = [];
  const others: ComboboxOption[] = [];
  for (const option of options) {
    const value = normalize(option.value);
    const text = `${value} ${normalize(option.label ?? '')}`;
    if (!words.every((w) => text.includes(w))) continue;
    (value.startsWith(normalized) ? starts : others).push(option);
  }
  const all = [...starts, ...others];
  return { items: all.slice(0, limit), total: all.length };
}
