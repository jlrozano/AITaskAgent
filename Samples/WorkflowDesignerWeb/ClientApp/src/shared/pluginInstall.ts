// Pedir instalar un plugin de NuGet desde fuera de la vista «Plugins instalados» (p. ej. desde Ajustes, tras subir un `.nupkg`): la vista es
// la dueña del flujo de confianza, así que la petición se guarda y se navega a `#/installed`; la vista la recoge al montarse (o por el evento,
// si ya estaba montada).
const EVENT = 'wd:install-plugin';

export interface PluginInstallRequest {
  id: string;
  version: string;
  /** El hash del `.nupkg` subido: lo que se instale tiene que ser ese archivo. */
  sha512?: string;
}

let queued: PluginInstallRequest | null = null;

/** Pide instalar `id` `version` (el `.nupkg` subido con hash `sha512`, si se da) y lleva a la vista de plugins. */
export function requestPluginInstall(id: string, version: string, sha512?: string): void {
  queued = sha512 ? { id, version, sha512 } : { id, version };
  window.dispatchEvent(new CustomEvent(EVENT));
  if (window.location.hash !== '#/installed') window.location.hash = '#/installed';
}

/** Recoge (y borra) la petición en cola, si hay. */
export function takePluginInstallRequest(): PluginInstallRequest | null {
  const request = queued;
  queued = null;
  return request;
}

/** Suscripción para la vista que ya está montada; devuelve la baja. */
export function onPluginInstallRequest(listener: () => void): () => void {
  window.addEventListener(EVENT, listener);
  return () => window.removeEventListener(EVENT, listener);
}
