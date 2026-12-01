// El JavaScript que ve el inspector (§18.5): las funciones del host que ofrece este servidor (GET /api/script/catalog) y, con un paquete abierto, sus
// librerías (`scripts/<name>.js`) y las funciones del host que el paquete pide (GET /api/packages/{id}/scripts). Se piden al montar, al abrir otro
// paquete y cuando el editor de librerías guarda (`refresh`). Sin proveedor, o si el servidor no lo ofrece (uno antiguo), las listas quedan vacías: el
// inspector sigue mostrando lo que el step ya tiene escrito en `uses` y `allow`.
import { createContext, useCallback, useContext, useEffect, useMemo, useState, type ReactNode } from 'react';
import type { ScriptHostFunctionDto, ScriptLibraryDto } from '../api/types';
import { errorMessage, useApi } from './api';
import { usePackages } from './packages';

export interface ScriptsValue {
  /** Funciones del host que existen en este servidor (concedidas o no). */
  hostFunctions: ScriptHostFunctionDto[];
  /** Librerías del paquete abierto. */
  libraries: ScriptLibraryDto[];
  /** Funciones del host que el paquete abierto pide (`manifest.requires.hostFunctions`). */
  requested: string[];
  loading: boolean;
  error: string | null;
  /** Vuelve a pedirlo (tras guardar una librería o la petición de funciones). */
  refresh: () => void;
}

const EMPTY: ScriptsValue = { hostFunctions: [], libraries: [], requested: [], loading: false, error: null, refresh: () => undefined };
const ScriptsContext = createContext<ScriptsValue | null>(null);

export function ScriptsProvider({ children }: { children: ReactNode }) {
  const api = useApi();
  const { current } = usePackages();
  const packageId = current?.id ?? null;
  const editId = current?.editId ?? null;
  const [hostFunctions, setHostFunctions] = useState<ScriptHostFunctionDto[]>([]);
  const [libraries, setLibraries] = useState<ScriptLibraryDto[]>([]);
  const [requested, setRequested] = useState<string[]>([]);
  const [loading, setLoading] = useState(true);
  const [error, setError] = useState<string | null>(null);
  const [version, setVersion] = useState(0);

  useEffect(() => {
    let alive = true;
    api
      .getScriptCatalog()
      .then((catalog) => alive && setHostFunctions(catalog.hostFunctions))
      .catch(() => alive && setHostFunctions([]));
    return () => {
      alive = false;
    };
  }, [api]);

  useEffect(() => {
    if (!packageId) {
      setLibraries([]);
      setRequested([]);
      setLoading(false);
      return;
    }
    let alive = true;
    setLoading(true);
    api
      .getPackageScripts(packageId)
      .then((scripts) => alive && (setLibraries(scripts.libraries), setRequested(scripts.hostFunctions), setError(null)))
      .catch((e: unknown) => alive && (setLibraries([]), setRequested([]), setError(errorMessage(e))))
      .finally(() => alive && setLoading(false));
    return () => {
      alive = false;
    };
  }, [api, packageId, editId, version]);

  const refresh = useCallback(() => setVersion((v) => v + 1), []);
  const value = useMemo<ScriptsValue>(
    () => ({ hostFunctions, libraries, requested, loading, error, refresh }),
    [hostFunctions, libraries, requested, loading, error, refresh],
  );
  return <ScriptsContext.Provider value={value}>{children}</ScriptsContext.Provider>;
}

/** No exige proveedor: sin él no hay librerías ni funciones que ofrecer (los tests aislados del inspector no lo montan). */
export function useScripts(): ScriptsValue {
  return useContext(ScriptsContext) ?? EMPTY;
}
