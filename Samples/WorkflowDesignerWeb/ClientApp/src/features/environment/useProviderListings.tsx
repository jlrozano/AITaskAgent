// Último listado de modelos consultado de cada proveedor, compartido por las pestañas Proveedores y Perfiles: el selector de modelo
// de un perfil ofrece los modelos declarados más los del último listado, y «Consultar modelos» puede lanzarse desde ambas.
import { createContext, useCallback, useContext, useMemo, useState, type ReactNode } from 'react';
import { errorMessage, useEnvironment } from '../../state';
import { declareProviderModel } from './model/environmentOps';
import type { ProviderListing } from './model/listing';
import type { EnvModel, ModelRow, ProviderModel } from './model/types';

export interface ProviderListingsValue {
  /** El origen de la configuración sabe consultar modelos (paquete abierto). */
  available: boolean;
  /** Por qué no se puede consultar ahora (cambios sin guardar: el servidor usa la clave guardada); null si se puede. */
  disabledReason: string | null;
  /** Último listado por uid de proveedor. */
  listings: Record<string, ProviderListing>;
  /** Último error de consulta por uid de proveedor. */
  errors: Record<string, string>;
  /** uid del proveedor que se está consultando. */
  busyUid: string | null;
  store: (uid: string, listing: ProviderListing) => void;
  /** Consulta el listado y lo guarda en memoria (no toca `Models`); `null` si falla (el error queda en `errors`). */
  query: (provider: ProviderModel) => Promise<ProviderListing | null>;
  /** Añade un modelo a `Models` del proveedor si no estaba (para que un perfil pueda usarlo). */
  declareModel: (providerName: string, row: ModelRow) => void;
}

const NONE: ProviderListingsValue = {
  available: false,
  disabledReason: null,
  listings: {},
  errors: {},
  busyUid: null,
  store: () => undefined,
  query: async () => null,
  declareModel: () => undefined,
};

const Context = createContext<ProviderListingsValue>(NONE);

export const useProviderListings = (): ProviderListingsValue => useContext(Context);

export interface ProviderListingsProviderProps {
  /** Hay cambios sin guardar en la configuración. */
  dirty: boolean;
  update: (change: (model: EnvModel) => EnvModel) => void;
  children: ReactNode;
}

export function ProviderListingsProvider({ dirty, update, children }: ProviderListingsProviderProps) {
  const api = useEnvironment();
  const list = api.listProviderModels;
  const [listings, setListings] = useState<Record<string, ProviderListing>>({});
  const [errors, setErrors] = useState<Record<string, string>>({});
  const [busyUid, setBusyUid] = useState<string | null>(null);

  const store = useCallback((uid: string, listing: ProviderListing) => {
    setListings((current) => ({ ...current, [uid]: listing }));
    setErrors((current) => (uid in current ? Object.fromEntries(Object.entries(current).filter(([k]) => k !== uid)) : current));
  }, []);

  const query = useCallback(
    async (provider: ProviderModel): Promise<ProviderListing | null> => {
      if (!list) return null;
      setBusyUid(provider.uid);
      try {
        const result = await list(provider.name);
        const listing: ProviderListing = { models: result.models, source: result.source };
        store(provider.uid, listing);
        return listing;
      } catch (e) {
        setErrors((current) => ({ ...current, [provider.uid]: `${errorMessage(e)} Los modelos se pueden escribir a mano.` }));
        return null;
      } finally {
        setBusyUid(null);
      }
    },
    [list, store],
  );

  const declareModel = useCallback((providerName: string, row: ModelRow) => update((m) => declareProviderModel(m, providerName, row)), [update]);

  const value = useMemo<ProviderListingsValue>(
    () => ({
      available: list !== undefined,
      disabledReason: dirty ? 'Guarda los cambios de la configuración primero: la consulta usa la clave guardada.' : null,
      listings,
      errors,
      busyUid,
      store,
      query,
      declareModel,
    }),
    [list, dirty, listings, errors, busyUid, store, query, declareModel],
  );
  return <Context.Provider value={value}>{children}</Context.Provider>;
}
