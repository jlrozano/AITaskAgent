// Plugins del workspace (GET/POST/DELETE /api/plugins, architecture.md §25.9): la lista y las operaciones que cambian lo que el motor sabe
// hacer. Tras instalar, quitar o buscar de nuevo, el catálogo se vuelve a pedir y, si había un resultado de «Validar» a la vista, se repite:
// los steps antes desconocidos dejan de dar error. Subir un `.nupkg` al repositorio local no cambia nada (no instala ni carga), así que solo
// refresca el repositorio. Sin proveedor (tests aislados) no hay lista ni operaciones.
import { createContext, useCallback, useContext, useEffect, useMemo, useState, type ReactNode } from 'react';
import type { AddNupkgResultDto, InstallPluginRequest, InstallPluginResult, NupkgRepositoryDto, PluginListDto, RemovePluginResult } from '../api/types';
import { errorMessage, useApi } from './api';
import { useCatalog } from './catalog';
import { useValidation } from './validation';

export interface PluginsValue {
  list: PluginListDto | null;
  loading: boolean;
  error: string | null;
  /** El repositorio local de `.nupkg`; null mientras no se ha pedido o si el servidor no lo da. */
  repository: NupkgRepositoryDto | null;
  refresh: () => Promise<void>;
  /** Un paso del flujo de confianza; solo un `installed` cambia el catálogo. Lanza `ApiError` en 400 y errores de red. */
  install: (request: InstallPluginRequest) => Promise<InstallPluginResult>;
  remove: (id: string) => Promise<RemovePluginResult>;
  /** Busca de nuevo en las carpetas de plugins. */
  rescan: () => Promise<void>;
  /** Sube un `.nupkg` al repositorio local (no instala nada). */
  addFile: (file: Blob) => Promise<AddNupkgResultDto>;
  removeFromRepository: (id: string, version: string) => Promise<void>;
}

const PluginsContext = createContext<PluginsValue | null>(null);

export function PluginsProvider({ children }: { children: ReactNode }) {
  const api = useApi();
  const catalog = useCatalog();
  const validation = useValidation();
  const [list, setList] = useState<PluginListDto | null>(null);
  const [repository, setRepository] = useState<NupkgRepositoryDto | null>(null);
  const [loading, setLoading] = useState(true);
  const [error, setError] = useState<string | null>(null);

  const refreshRepository = useCallback(async () => {
    try {
      setRepository(await api.getPluginRepository());
    } catch {
      // Un servidor sin repositorio (o que falla aquí) no estropea la lista de plugins.
      setRepository(null);
    }
  }, [api]);

  const refresh = useCallback(async () => {
    try {
      setList(await api.getPlugins());
      setError(null);
    } catch (e) {
      setError(errorMessage(e));
    } finally {
      setLoading(false);
    }
    await refreshRepository();
  }, [api, refreshRepository]);

  useEffect(() => {
    void refresh();
  }, [refresh]);

  const { reload } = catalog;
  const { remote, validate } = validation;
  /** Lo que hay que rehacer cuando el servidor cambió su catálogo. */
  const changed = useCallback(async () => {
    reload();
    await refresh();
    if (remote !== null) await validate();
  }, [reload, refresh, remote, validate]);

  const install = useCallback(
    async (request: InstallPluginRequest) => {
      const result = await api.installPlugin(request);
      if (result.kind === 'installed') await changed();
      else await refresh();
      return result;
    },
    [api, changed, refresh],
  );

  const remove = useCallback(
    async (id: string) => {
      const result = await api.removePlugin(id);
      await changed();
      return result;
    },
    [api, changed],
  );

  const rescan = useCallback(async () => {
    await api.rescanPlugins();
    await changed();
  }, [api, changed]);

  const addFile = useCallback(
    async (file: Blob) => {
      const result = await api.addPluginFile(file);
      await refreshRepository();
      return result;
    },
    [api, refreshRepository],
  );

  const removeFromRepository = useCallback(
    async (id: string, version: string) => {
      await api.removeFromPluginRepository(id, version);
      await refreshRepository();
    },
    [api, refreshRepository],
  );

  const value = useMemo<PluginsValue>(
    () => ({ list, loading, error, repository, refresh, install, remove, rescan, addFile, removeFromRepository }),
    [list, loading, error, repository, refresh, install, remove, rescan, addFile, removeFromRepository],
  );
  return <PluginsContext.Provider value={value}>{children}</PluginsContext.Provider>;
}

/** Lo instalado de un vistazo, para el contador de la cabecera: plugins registrados y lo que falla, espera confianza o pide reinicio. */
export interface InstalledSummary {
  plugins: number;
  /** Plugins con error, pendientes de confianza o que piden reiniciar, más problemas sueltos del registro. */
  attention: number;
}

export function useInstalledSummary(): InstalledSummary {
  const { list } = usePlugins();
  return useMemo(() => {
    const plugins = list?.plugins ?? [];
    const problemsOfNoPlugin = (list?.problems ?? []).filter((p) => p.code !== 'not-approved' && !plugins.some((x) => x.id === p.id));
    return {
      plugins: plugins.length,
      attention: plugins.filter((p) => p.state !== 'loaded').length + problemsOfNoPlugin.length,
    };
  }, [list]);
}

export function usePlugins(): PluginsValue {
  const value = useContext(PluginsContext);
  if (!value) throw new Error('usePlugins() necesita un <PluginsProvider> por encima.');
  return value;
}

/** Como `usePlugins`, pero null sin proveedor: para quien muestra algo de los plugins y debe seguir funcionando sin ellos (el panel de configuración en tests aislados). */
export function usePluginsOptional(): PluginsValue | null {
  return useContext(PluginsContext);
}
