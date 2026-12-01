import { useEffect, useRef } from 'react';

/**
 * Combinación como `mod+s`, `mod+shift+z`, `delete`. `mod` es Ctrl (o Cmd en macOS). Las teclas van en minúscula
 * y el orden de los modificadores es mod, alt, shift.
 */
export type HotkeyMap = Record<string, (event: KeyboardEvent) => void>;

export function hotkeyOf(event: Pick<KeyboardEvent, 'key' | 'ctrlKey' | 'metaKey' | 'altKey' | 'shiftKey'>): string {
  const parts: string[] = [];
  if (event.ctrlKey || event.metaKey) parts.push('mod');
  if (event.altKey) parts.push('alt');
  if (event.shiftKey) parts.push('shift');
  parts.push(event.key.toLowerCase());
  return parts.join('+');
}

function isEditable(target: EventTarget | null): boolean {
  if (!(target instanceof HTMLElement)) return false;
  return target.isContentEditable || ['INPUT', 'TEXTAREA', 'SELECT'].includes(target.tagName);
}

/**
 * Atajos globales en `window`. Dentro de un campo editable solo se atienden las combinaciones con `mod`
 * (Ctrl+S guarda también desde el inspector) y deshacer/rehacer se dejan al campo.
 */
export function useHotkeys(map: HotkeyMap, options: { enabled?: boolean } = {}): void {
  const ref = useRef(map);
  ref.current = map;
  const enabled = options.enabled ?? true;

  useEffect(() => {
    if (!enabled) return;
    const onKeyDown = (event: KeyboardEvent) => {
      const combo = hotkeyOf(event);
      const handler = ref.current[combo];
      if (!handler) return;
      if (isEditable(event.target) && (!combo.startsWith('mod+') || /^mod\+(shift\+)?[zy]$/.test(combo))) return;
      event.preventDefault();
      handler(event);
    };
    window.addEventListener('keydown', onKeyDown);
    return () => window.removeEventListener('keydown', onKeyDown);
  }, [enabled]);
}
