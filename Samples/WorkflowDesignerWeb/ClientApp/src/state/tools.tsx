// Tools disponibles (GET /api/packages/{id}/tools): las que quedan activas con la configuración del paquete abierto. Se
// vuelven a pedir cuando esta cambia (p. ej. tras guardar FileTools o Mcp). Sin paquete, o si el servidor no las ofrece
// (un paquete ajeno sin confiar: ni se pide, el servidor respondería 403), la lista queda vacía y `trustRequired` explica por qué.
import { createContext, useContext, useEffect, useMemo, useState, type ReactNode } from 'react';
import type { ToolDto } from '../api/types';
import { ApiError } from '../api/client';
import { errorMessage, useApi } from './api';
import { useEnvironment } from './environment';
import { usePackages } from './packages';
import { isTrusted } from './packagesReducer';

/** Qué ve el usuario cuando la lista está vacía porque el paquete no es de confianza (el servidor no la da sin confirmar). */
export const TOOLS_TRUST_MESSAGE = 'Confía en el paquete para ver las tools que aportan los plugins.';

export interface ToolsValue {
  tools: ToolDto[];
  loading: boolean;
  error: string | null;
  /**
   * La lista está vacía porque el paquete abierto no es de confianza (no se pide, o el servidor respondió 403
   * `untrusted_package`): no es un error ni «no hay tools». `trustMessage` es el texto para pintar en el selector.
   */
  trustRequired: boolean;
  trustMessage: string | null;
}

const ToolsContext = createContext<ToolsValue | null>(null);

export function ToolsProvider({ children }: { children: ReactNode }) {
  const api = useApi();
  const { environment } = useEnvironment();
  const { current } = usePackages();
  const packageId = current?.id ?? null;
  // Confiar en el paquete desbloquea sus tools: se vuelven a pedir.
  const trusted = current ? isTrusted(current) : true;
  const [tools, setTools] = useState<ToolDto[]>([]);
  const [loading, setLoading] = useState(true);
  const [error, setError] = useState<string | null>(null);
  // El servidor puede decir 403 aunque el estado local crea que hay confianza (el paquete cambió por fuera).
  const [refused, setRefused] = useState(false);

  useEffect(() => {
    setRefused(false);
    if (!packageId || !trusted) {
      setTools([]);
      setError(null);
      setLoading(false);
      return;
    }
    let alive = true;
    setLoading(true);
    api
      .getTools(packageId)
      .then((list) => {
        if (!alive) return;
        setTools(list);
        setError(null);
      })
      .catch((e: unknown) => {
        if (!alive) return;
        setTools([]);
        if (e instanceof ApiError && e.status === 403 && e.body.code === 'untrusted_package') {
          setRefused(true);
          setError(null);
        } else {
          setError(errorMessage(e));
        }
      })
      .finally(() => alive && setLoading(false));
    return () => {
      alive = false;
    };
  }, [api, packageId, environment, trusted]);

  const trustRequired = refused || (!!packageId && !trusted);
  const value = useMemo<ToolsValue>(
    () => ({ tools, loading, error, trustRequired, trustMessage: trustRequired ? TOOLS_TRUST_MESSAGE : null }),
    [tools, loading, error, trustRequired],
  );
  return <ToolsContext.Provider value={value}>{children}</ToolsContext.Provider>;
}

export function useTools(): ToolsValue {
  const value = useContext(ToolsContext);
  if (!value) throw new Error('useTools() necesita un <ToolsProvider> por encima.');
  return value;
}
