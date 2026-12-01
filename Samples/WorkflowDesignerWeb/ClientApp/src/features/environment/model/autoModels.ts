// Qué proveedores conviene rellenar con sus modelos justo después de guardar la configuración (pura, sin red).
import { isKnownServiceType } from './environmentValidation';
import type { EnvModel, ProviderModel } from './types';

const sameText = (a: string, b: string): boolean => a.trim().toLowerCase() === b.trim().toLowerCase();

/** `ServiceType` efectivo del motor: el declarado o, si no, el nombre del proveedor. */
export const effectiveServiceType = (p: Pick<ProviderModel, 'name' | 'serviceType'>): string => (p.serviceType.trim() === '' ? p.name : p.serviceType);

/**
 * Proveedores de `after` cuyos modelos conviene consultar tras guardar: no declaran ninguno, tienen clave (guardada, escrita o
 * `${VAR}`), su servicio sabe listarlos y son nuevos o han cambiado su servicio, su BaseUrl o su clave respecto a `before`
 * (lo ya guardado). Así guardar otra cosa no vuelve a llamar a nadie.
 *
 * @param listing nombres de `ServiceType` cuyos modelos se pueden listar (del catálogo del servidor).
 */
export function providersNeedingModels(before: EnvModel, after: EnvModel, listing: readonly string[]): ProviderModel[] {
  return after.providers.filter((p) => {
    if (p.models.some((m) => m.name.trim() !== '') || p.apiKey.trim() === '') return false;
    if (listing.length === 0 || !isKnownServiceType(effectiveServiceType(p), listing)) return false;
    const old = before.providers.find((o) => sameText(o.name, p.name));
    return !old || old.apiKey !== p.apiKey || !sameText(old.baseUrl, p.baseUrl) || !sameText(effectiveServiceType(old), effectiveServiceType(p));
  });
}
