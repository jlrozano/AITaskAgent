// Workspace abierto (architecture §13.5): lo que el servidor dice de él y el cambio a otro. Cambiar de workspace deja el estado
// de paquetes, ejecuciones y sesiones sin sentido (son los del anterior), así que, tras abrir otro, todo lo que cuelga de este
// proveedor se vuelve a montar (`key`) y la ruta vuelve a la lista. La contraseña maestra vive en el servidor y se conserva.
import { createContext, Fragment, useCallback, useContext, useEffect, useMemo, useState, type ReactNode } from 'react';
import type { OpenWorkspaceRequest, WorkspaceInfoDto } from '../api/types';
import { useApi } from './api';

export interface WorkspaceValue {
  /** `null` mientras no se ha leído o si el servidor no tiene la ruta (no hay control de workspace). */
  info: WorkspaceInfoDto | null;
  refresh: () => Promise<void>;
  /** Abre otro workspace. Rechaza con `ApiError` (`invalid_path`, `runs_active`, `unsaved_changes`…) sin cambiar nada. */
  open: (request: OpenWorkspaceRequest) => Promise<WorkspaceInfoDto>;
}

const WorkspaceContext = createContext<WorkspaceValue | null>(null);

export function WorkspaceProvider({ children }: { children: ReactNode }) {
  const api = useApi();
  const [info, setInfo] = useState<WorkspaceInfoDto | null>(null);
  const [epoch, setEpoch] = useState(0);

  const refresh = useCallback(async () => {
    try {
      setInfo(await api.getWorkspace());
    } catch {
      setInfo(null);
    }
  }, [api]);

  useEffect(() => {
    void refresh();
  }, [refresh]);

  const open = useCallback(
    async (request: OpenWorkspaceRequest) => {
      const next = await api.openWorkspace(request);
      // Sin disparar `hashchange` (el aviso de salida del diseñador no tiene nada que decir: lo que había ya no existe).
      window.history.replaceState(null, '', '#/designer');
      setInfo(next);
      setEpoch((n) => n + 1);
      return next;
    },
    [api],
  );

  const value = useMemo(() => ({ info, refresh, open }), [info, refresh, open]);
  return (
    <WorkspaceContext.Provider value={value}>
      <Fragment key={epoch}>{children}</Fragment>
    </WorkspaceContext.Provider>
  );
}

export function useWorkspace(): WorkspaceValue {
  const value = useContext(WorkspaceContext);
  if (!value) throw new Error('useWorkspace() necesita un <WorkspaceProvider> por encima.');
  return value;
}
