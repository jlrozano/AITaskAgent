// «Actualizar modelos» de un proveedor: pregunta al servidor (que usa la clave guardada del paquete) y fusiona el resultado en
// el borrador sin perder nada de lo que ya hay (precios, modelos escritos a mano, modelos que usa algún perfil).
import { useCallback, useRef, useState } from 'react';
import { errorMessage, useEnvironment } from '../../state';
import { mergeProviderModels } from './model/environmentOps';
import { describeSource, type ListingSource } from './model/listing';
import { useProviderListings } from './useProviderListings';
import type { EnvModel, ProviderModel } from './model/types';

export interface ModelRefreshState {
  /** uid del proveedor al que se refiere. */
  uid: string;
  busy: boolean;
  tone: 'info' | 'error';
  message: string | null;
}

/** Texto de lo que ha pasado al fusionar: cuántos modelos hay, cuántos son nuevos y cuáles se conservan sin que el proveedor los devuelva. */
export function describeMerge(total: number, added: number, keptOutside: readonly string[], source?: ListingSource): string {
  const outside = keptOutside.length > 0 ? ` Se conservan ${keptOutside.length} que el proveedor no devuelve (${keptOutside.slice(0, 3).join(', ')}${keptOutside.length > 3 ? '…' : ''}).` : '';
  const origin = source ? ` (${describeSource(source)})` : '';
  return `${total} modelos en la lista${origin}, ${added} nuevos.${outside} Guarda la configuración para conservarlos.`;
}

export function useModelRefresh(model: EnvModel, update: (change: (model: EnvModel) => EnvModel) => void) {
  const api = useEnvironment();
  const [state, setState] = useState<ModelRefreshState | null>(null);
  const latest = useRef(model);
  latest.current = model;
  const list = api.listProviderModels;
  const listings = useProviderListings();

  const refresh = useCallback(
    async (provider: ProviderModel) => {
      if (!list) return;
      setState({ uid: provider.uid, busy: true, tone: 'info', message: null });
      try {
        const result = await list(provider.name);
        // Sin renders entre esta línea y `update`: `latest` es el borrador actual (las ediciones durante la consulta no se pisan).
        listings.store(provider.uid, { models: result.models, source: result.source });
        const merged = mergeProviderModels(latest.current, provider.uid, result.models.map((m) => m.name), result.models);
        update(() => merged.model);
        setState({ uid: provider.uid, busy: false, tone: 'info', message: describeMerge(merged.total, merged.added, merged.keptOutside, result.source) });
      } catch (e) {
        setState({ uid: provider.uid, busy: false, tone: 'error', message: `${errorMessage(e)} Los modelos se pueden añadir a mano.` });
      }
    },
    [list, update, listings],
  );

  return { refresh, state, available: list !== undefined };
}
