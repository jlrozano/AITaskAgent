// La API (real o simulada) entra por contexto: nadie fuera de api/ crea clientes ni hace fetch.
import { createContext, useContext, type ReactNode } from 'react';
import type { WorkflowApi } from '../api/client';

const ApiContext = createContext<WorkflowApi | null>(null);

export function ApiProvider({ api, children }: { api: WorkflowApi; children: ReactNode }) {
  return <ApiContext.Provider value={api}>{children}</ApiContext.Provider>;
}

/** Como `useApi`, pero null sin proveedor. */
export function useApiOptional(): WorkflowApi | null {
  return useContext(ApiContext);
}

/** Cliente de la API para lo que no cubren los hooks de estado (p. ej. YAML, lectura de un schema). */
export function useApi(): WorkflowApi {
  const api = useContext(ApiContext);
  if (!api) throw new Error('useApi() necesita un <ApiProvider> por encima.');
  return api;
}

/** Mensaje legible de cualquier error (ApiError trae el `{error}` del backend). */
export function errorMessage(error: unknown): string {
  if (error instanceof Error) return error.message;
  return String(error);
}
