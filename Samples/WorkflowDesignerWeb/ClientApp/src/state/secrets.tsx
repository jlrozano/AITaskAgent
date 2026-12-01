// Contraseña maestra (especificación §5.4): el estado de las claves del servidor y el diálogo de desbloqueo.
// La contraseña NO vive aquí: la escribe el usuario en el estado local del diálogo (features/packages/SecretsLock), se envía
// en `unlock()` y se descarta. El navegador no la guarda (ni localStorage ni cookies) y nunca se escribe en un log.
import { createContext, useCallback, useContext, useEffect, useMemo, useRef, useState, type ReactNode } from 'react';
import { isSecretsLocked } from '../api/client';
import type { SecretsStatusDto } from '../api/types';
import { useApi } from './api';

export interface SecretsValue {
  /** Estado en el servidor; `null` si todavía no se ha leído o el servidor no tiene la ruta (no hay candado). */
  status: SecretsStatusDto | null;
  /** Hay claves cifradas y el servidor no tiene la contraseña: ejecutar y validar workflows con LLM dará 423. */
  locked: boolean;
  /** El diálogo de contraseña está abierto; `reason` explica por qué (una operación dio 423). */
  dialog: { reason?: string } | null;
  refresh: () => Promise<void>;
  openDialog: (reason?: string) => void;
  closeDialog: () => void;
  /** Envía la contraseña. Rechaza con `ApiError` (`wrong_master_key`) sin cerrar el diálogo. */
  unlock: (password: string) => Promise<void>;
  /** El servidor olvida la contraseña. */
  lock: () => Promise<void>;
  /** Abre el diálogo y espera: `true` si el usuario desbloqueó, `false` si lo cerró o no hay diálogo montado. */
  requestUnlock: (reason?: string) => Promise<boolean>;
  /**
   * Ejecuta `operation`; si el servidor responde 423 `secrets_locked`, pide la contraseña y la repite una vez. Si el usuario
   * cancela, rechaza con el error original (el aviso del servidor).
   */
  withUnlock: <T>(operation: () => Promise<T>) => Promise<T>;
  /** Un diálogo de contraseña se monta (`SecretsLock`): sin ninguno, `requestUnlock` no esperaría a nadie. Devuelve cómo desmontarlo. */
  registerHost: () => () => void;
}

const SecretsContext = createContext<SecretsValue | null>(null);

export function SecretsProvider({ children }: { children: ReactNode }) {
  const api = useApi();
  const [status, setStatus] = useState<SecretsStatusDto | null>(null);
  const [dialog, setDialog] = useState<{ reason?: string } | null>(null);
  const statusRef = useRef(status);
  statusRef.current = status;
  const hosts = useRef(0);
  const waiter = useRef<((unlocked: boolean) => void) | null>(null);

  const refresh = useCallback(async () => {
    try {
      setStatus(await api.getSecretsStatus());
    } catch {
      setStatus(null);
    }
  }, [api]);

  const settle = useCallback((unlocked: boolean) => {
    const resolve = waiter.current;
    waiter.current = null;
    resolve?.(unlocked);
  }, []);

  const openDialog = useCallback((reason?: string) => setDialog(reason ? { reason } : {}), []);
  const closeDialog = useCallback(() => {
    setDialog(null);
    settle(false);
  }, [settle]);

  const unlock = useCallback(
    async (password: string) => {
      const next = await api.unlockSecrets(password);
      setStatus(next);
      setDialog(null);
      settle(true);
    },
    [api, settle],
  );

  const lock = useCallback(async () => {
    setStatus(await api.lockSecrets());
  }, [api]);

  const requestUnlock = useCallback(
    async (reason?: string): Promise<boolean> => {
      if (hosts.current === 0) return false;
      // El estado pudo cambiar desde otra pestaña: antes de molestar al usuario, se pregunta.
      try {
        const fresh = await api.getSecretsStatus();
        setStatus(fresh);
        if (fresh.unlocked) return true;
      } catch {
        // sin respuesta: se pide la contraseña igualmente
      }
      settle(false);
      return new Promise<boolean>((resolve) => {
        waiter.current = resolve;
        openDialog(reason);
      });
    },
    [api, openDialog, settle],
  );

  const withUnlock = useCallback(
    async <T,>(operation: () => Promise<T>): Promise<T> => {
      try {
        return await operation();
      } catch (e) {
        if (!isSecretsLocked(e)) throw e;
        if (!(await requestUnlock(e.message))) throw e;
        return operation();
      }
    },
    [requestUnlock],
  );

  const registerHost = useCallback(() => {
    hosts.current += 1;
    return () => {
      hosts.current -= 1;
    };
  }, []);

  useEffect(() => {
    void refresh();
  }, [refresh]);

  const value = useMemo<SecretsValue>(
    () => ({
      status,
      locked: status !== null && !status.unlocked && status.hasEncryptedSecrets,
      dialog,
      refresh,
      openDialog,
      closeDialog,
      unlock,
      lock,
      requestUnlock,
      withUnlock,
      registerHost,
    }),
    [status, dialog, refresh, openDialog, closeDialog, unlock, lock, requestUnlock, withUnlock, registerHost],
  );
  return <SecretsContext.Provider value={value}>{children}</SecretsContext.Provider>;
}

export function useSecrets(): SecretsValue {
  const value = useContext(SecretsContext);
  if (!value) throw new Error('useSecrets() necesita un <SecretsProvider> por encima.');
  return value;
}
