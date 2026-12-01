// Catálogo de steps (GET /api/catalog), cargado una vez al arrancar.
import { createContext, useCallback, useContext, useEffect, useMemo, useState, type ReactNode } from 'react';
import type { PluginDto, PluginProblemDto, ServiceTypeDto, StepTypeDto, TimeoutDefaultsDto } from '../api/types';
import type { ContainerSpecLookup } from '../domain';
import { errorMessage, useApi } from './api';

export interface CatalogValue {
  steps: StepTypeDto[];
  byTag: Record<string, StepTypeDto>;
  /** Los plugins cargados (§25.9); los pendientes de confianza o con error están en `usePlugins()`. */
  plugins: PluginDto[];
  /** Problemas de plugins y pasos que no se pudieron describir. */
  pluginProblems: PluginProblemDto[];
  /** `ServiceType` que el motor registra (desplegable de «Añadir proveedor»); vacío si el servidor no los da. */
  serviceTypes: ServiceTypeDto[];
  /** Valores por defecto y tope de la sección `Timeouts`; null si el servidor no los da. */
  timeoutDefaults: TimeoutDefaultsDto | null;
  loading: boolean;
  error: string | null;
  /** Contenedores por tag, para domain/ (layout, documentToGraph). */
  containerSpecs: ContainerSpecLookup;
  reload: () => void;
}

const CatalogContext = createContext<CatalogValue | null>(null);

export function CatalogProvider({ children }: { children: ReactNode }) {
  const api = useApi();
  const [steps, setSteps] = useState<StepTypeDto[]>([]);
  const [plugins, setPlugins] = useState<PluginDto[]>([]);
  const [pluginProblems, setPluginProblems] = useState<PluginProblemDto[]>([]);
  const [serviceTypes, setServiceTypes] = useState<ServiceTypeDto[]>([]);
  const [timeoutDefaults, setTimeoutDefaults] = useState<TimeoutDefaultsDto | null>(null);
  const [loading, setLoading] = useState(true);
  const [error, setError] = useState<string | null>(null);
  const [attempt, setAttempt] = useState(0);

  useEffect(() => {
    let alive = true;
    setLoading(true);
    api
      .getCatalog()
      .then((catalog) => {
        if (!alive) return;
        setSteps(catalog.steps);
        setPlugins(catalog.plugins ?? []);
        setPluginProblems(catalog.pluginProblems ?? []);
        setServiceTypes(catalog.llm?.serviceTypes ?? []);
        setTimeoutDefaults(catalog.timeouts ?? null);
        setError(null);
      })
      .catch((e: unknown) => alive && setError(errorMessage(e)))
      .finally(() => alive && setLoading(false));
    return () => {
      alive = false;
    };
  }, [api, attempt]);

  const reload = useCallback(() => setAttempt((n) => n + 1), []);

  const value = useMemo<CatalogValue>(() => {
    const byTag = Object.fromEntries(steps.map((s) => [s.tag, s]));
    return { steps, byTag, plugins, pluginProblems, serviceTypes, timeoutDefaults, loading, error, reload, containerSpecs: (tag) => byTag[tag]?.containers };
  }, [steps, plugins, pluginProblems, serviceTypes, timeoutDefaults, loading, error, reload]);

  return <CatalogContext.Provider value={value}>{children}</CatalogContext.Provider>;
}

/** Como `useCatalog`, pero null sin proveedor (piezas que también se montan solas, como los editores de código). */
export function useCatalogOptional(): CatalogValue | null {
  return useContext(CatalogContext);
}

export function useCatalog(): CatalogValue {
  const value = useContext(CatalogContext);
  if (!value) throw new Error('useCatalog() necesita un <CatalogProvider> por encima.');
  return value;
}
