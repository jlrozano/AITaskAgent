// Contexto del editor: textos, catálogo de tipos de servicio, cliente y listados de modelos consultados.
import { createContext, useCallback, useContext, useMemo, useState, type ReactNode } from "react";
import { errorText, type LlmConfigClient } from "./client.ts";
import { defaultLabels, type Labels } from "./labels.ts";
import { providerToWire } from "./model/environmentMapping.ts";
import { declareProviderModel } from "./model/environmentOps.ts";
import type { ProviderListing } from "./model/listing.ts";
import type { EnvModel, ModelRow, ProviderModel } from "./model/types.ts";
import type { ServiceType } from "./protocol.ts";

export interface LlmConfigContextValue {
  labels: Labels;
  client: LlmConfigClient | null;
  serviceTypes: ServiceType[];
  /** Nombres de las plantillas disponibles (vacío si el servidor no las tiene). El kit ya no los usa (un perfil no tiene SystemPrompt); quedan para el anfitrión. */
  templateNames: string[];
  refreshTemplates: () => void;
}

const NONE: LlmConfigContextValue = { labels: defaultLabels, client: null, serviceTypes: [], templateNames: [], refreshTemplates: () => undefined };

export const LlmConfigContext = createContext<LlmConfigContextValue>(NONE);
export const useLlmConfigContext = (): LlmConfigContextValue => useContext(LlmConfigContext);
export const useLabels = (): Labels => useContext(LlmConfigContext).labels;

export interface LlmConfigProviderProps extends Partial<Omit<LlmConfigContextValue, "labels">> {
  labels?: Partial<Labels>;
  children: ReactNode;
}

/** Aporta textos, catálogo y cliente a las piezas sueltas (`ProvidersEditor`, `ProfilesEditor`, `TemplatesEditor`...). */
export function LlmConfigProvider({ labels, client = null, serviceTypes = [], templateNames = [], refreshTemplates = () => undefined, children }: LlmConfigProviderProps) {
  const merged = useMemo(() => ({ ...defaultLabels, ...labels }), [labels]);
  const value = useMemo<LlmConfigContextValue>(() => ({ labels: merged, client, serviceTypes, templateNames, refreshTemplates }), [merged, client, serviceTypes, templateNames, refreshTemplates]);
  return <LlmConfigContext.Provider value={value}>{children}</LlmConfigContext.Provider>;
}

// ---------------------------------------------------------------------------------------------------------------
// Listados de modelos: el último consultado de cada proveedor, compartido por las pestañas Proveedores y Perfiles
// ---------------------------------------------------------------------------------------------------------------

export interface ProviderListingsValue {
  /** El cliente sabe consultar modelos. */
  available: boolean;
  /** Último listado por uid de proveedor. */
  listings: Record<string, ProviderListing>;
  /** Último error de consulta por uid de proveedor. */
  errors: Record<string, string>;
  /** uid del proveedor que se está consultando. */
  busyUid: string | null;
  /** Consulta el listado (con los datos del formulario, guardados o no) y lo guarda en memoria; `null` si falla. */
  query: (provider: ProviderModel) => Promise<ProviderListing | null>;
  /** Añade un modelo a `Models` del proveedor si no estaba. */
  declareModel: (providerName: string, row: ModelRow) => void;
}

const NO_LISTINGS: ProviderListingsValue = { available: false, listings: {}, errors: {}, busyUid: null, query: async () => null, declareModel: () => undefined };
const ListingsContext = createContext<ProviderListingsValue>(NO_LISTINGS);
export const useProviderListings = (): ProviderListingsValue => useContext(ListingsContext);

export interface ProviderListingsProviderProps {
  client: LlmConfigClient;
  update: (change: (model: EnvModel) => EnvModel) => void;
  children: ReactNode;
}

export function ProviderListingsProvider({ client, update, children }: ProviderListingsProviderProps) {
  const [listings, setListings] = useState<Record<string, ProviderListing>>({});
  const [errors, setErrors] = useState<Record<string, string>>({});
  const [busyUid, setBusyUid] = useState<string | null>(null);
  const labels = useLabels();

  const query = useCallback(
    async (provider: ProviderModel): Promise<ProviderListing | null> => {
      setBusyUid(provider.uid);
      try {
        const result = await client.listModels(provider.name, providerToWire(provider) as never);
        const listing: ProviderListing = { models: result.models, source: result.source };
        setListings((c) => ({ ...c, [provider.uid]: listing }));
        setErrors((c) => Object.fromEntries(Object.entries(c).filter(([k]) => k !== provider.uid)));
        return listing;
      } catch (e) {
        setErrors((c) => ({ ...c, [provider.uid]: labels.modelListFailed.replace("{0}", errorText(e)) }));
        return null;
      } finally {
        setBusyUid(null);
      }
    },
    [client, labels],
  );
  const declareModel = useCallback((providerName: string, row: ModelRow) => update((m) => declareProviderModel(m, providerName, row)), [update]);
  const value = useMemo<ProviderListingsValue>(
    () => ({ available: true, listings, errors, busyUid, query, declareModel }),
    [listings, errors, busyUid, query, declareModel],
  );
  return <ListingsContext.Provider value={value}>{children}</ListingsContext.Provider>;
}
