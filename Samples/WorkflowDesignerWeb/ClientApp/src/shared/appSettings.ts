// Abrir «Ajustes de la aplicación» desde otra parte de la interfaz (p. ej. el aviso «sin orígenes NuGet»). El botón de la cabecera es el
// dueño del diálogo y escucha este evento; quien lo pide no necesita saber dónde está montado.
const EVENT = 'wd:open-app-settings';

/** Pide abrir el diálogo de ajustes (orígenes NuGet y caché). */
export function requestOpenAppSettings(): void {
  window.dispatchEvent(new CustomEvent(EVENT));
}

/** Suscripción para quien monta el diálogo; devuelve la baja. */
export function onOpenAppSettings(listener: () => void): () => void {
  window.addEventListener(EVENT, listener);
  return () => window.removeEventListener(EVENT, listener);
}
