// Texto de rutas para la cabecera: la ruta completa va en el tooltip; aquí solo se abrevia para que quepa.

/** Última parte de una ruta (`C:\a\b\mio` → `mio`). */
export function folderName(path: string): string {
  return path.replace(/[\\/]+$/, '').split(/[\\/]/).pop() || path;
}

/**
 * Ruta abreviada a `max` caracteres como mucho: se conservan los últimos tramos y el inicio se sustituye por `…`
 * (`C:\Users\yo\WorkflowDesigner\workspaces\default` → `…\workspaces\default`). Nunca deja menos que el último tramo.
 */
export function abbreviatePath(path: string, max = 34): string {
  if (path.length <= max) return path;
  const separator = path.includes('/') && !path.includes('\\') ? '/' : '\\';
  const parts = path.split(/[\\/]+/).filter(Boolean);
  let tail = parts.pop() ?? path;
  while (parts.length > 0) {
    const next = `${parts[parts.length - 1]}${separator}${tail}`;
    if (`…${separator}${next}`.length > max) break;
    tail = next;
    parts.pop();
  }
  return `…${separator}${tail}`;
}
