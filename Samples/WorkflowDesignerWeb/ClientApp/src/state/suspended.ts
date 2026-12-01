// Lista de ejecuciones suspendidas (GET /runs/suspended): también las que sobreviven a un reinicio del servidor.
// «Descartar» llama a `DELETE /runs/suspended/{id}` (§10.3): borra el registro y el contexto guardado en el servidor.
import { useCallback, useEffect, useState } from 'react';
import { ApiError, type WorkflowApi } from '../api/client';
import type { SuspendedRunDto } from '../api/types';
import { errorMessage } from './api';

export interface SuspendedList {
  suspended: SuspendedRunDto[];
  error: string | null;
  /** Descarta la suspensión en el servidor; si ya no existe (404) también sale de la lista. */
  discard: (runId: string) => Promise<void>;
}

/** `refreshKey` cambia cuando conviene volver a pedir la lista (una ejecución se suspendió o terminó). */
export function useSuspendedList(api: WorkflowApi, refreshKey: string): SuspendedList {
  const [all, setAll] = useState<SuspendedRunDto[]>([]);
  const [error, setError] = useState<string | null>(null);

  useEffect(() => {
    let alive = true;
    api.listSuspended().then(
      (list) => {
        if (!alive) return;
        setAll(list);
        setError(null);
      },
      (e: unknown) => alive && setError(errorMessage(e)),
    );
    return () => {
      alive = false;
    };
  }, [api, refreshKey]);

  const discard = useCallback(
    async (runId: string) => {
      try {
        await api.discardSuspended(runId);
      } catch (e) {
        // 404: ya no existe en el servidor, así que sobra en la lista. Cualquier otro error (409 en curso…) se muestra.
        if (!(e instanceof ApiError && e.status === 404)) {
          setError(errorMessage(e));
          return;
        }
      }
      setAll((current) => current.filter((s) => s.runId !== runId));
      setError(null);
    },
    [api],
  );

  return { suspended: all, error, discard };
}
