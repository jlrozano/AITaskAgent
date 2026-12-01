// Llevar el cursor a una línea de un editor que ya está en pantalla (botón «Línea N» de los diagnósticos, método de un hook). Funciona
// con el editor CodeMirror y con el área de texto de respaldo; el contenedor es el `.code-editor` que pinta `CodeEditor`.
import { editorHandles } from './registry';
import { offsetOf } from './types';

/** El editor de código que hay dentro de `scope` (o en el documento) para ese lenguaje, o null. */
export function findCodeEditor(language: string, scope: ParentNode = document): HTMLElement | null {
  return scope.querySelector<HTMLElement>(`[data-code-editor="${language}"]`);
}

/**
 * Pone el cursor en la línea `line` (desde 1), en `column` si se da; con `selectToEnd` selecciona hasta el final de la línea. Da el foco
 * al editor y lo desplaza para que la línea se vea. Devuelve false si no hay editor.
 */
export function revealLine(container: HTMLElement | null, line: number, options: { column?: number; selectToEnd?: boolean; focus?: boolean } = {}): boolean {
  if (!container) return false;
  const host = container.querySelector('.code-editor__cm');
  const handle = host ? editorHandles.get(host) : undefined;
  if (handle) {
    handle.reveal(line, options);
    return true;
  }
  const area = container.querySelector('textarea');
  if (!area) return false;
  const lines = area.value.split('\n');
  const index = Math.min(Math.max(line, 1), lines.length) - 1;
  const anchor = offsetOf(area.value, index + 1, options.column ?? 1);
  const start = offsetOf(area.value, index + 1, 1);
  if (options.focus !== false) area.focus();
  area.setSelectionRange(anchor, options.selectToEnd ? start + lines[index]!.length : anchor);
  const lineHeight = Number.parseFloat(getComputedStyle(area).lineHeight);
  area.scrollTop = Math.max(0, (index - 2) * (Number.isFinite(lineHeight) ? lineHeight : 16));
  return true;
}
