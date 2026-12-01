// Ejecución del workflow en edición. Contrato §8:
// useRun() → { status, stepStates, events, start(input), cancel() } (+ runId, totals, error, reset), attach(runId) (seguir una
// ejecución creada por el servidor, §11) y, para la suspensión (§10.3), suspension, resumedFrom, suspended, resume(runId, respuesta) y discardSuspended(runId).
import { createContext, useCallback, useContext, useEffect, useMemo, useReducer, useRef, useState, type ReactNode } from 'react';
import { ApiError } from '../api/client';
import type { SseConnectionStatus } from '../api/sse';
import type { JsonValue, RunContextDto, RunEventDto, SuspendedRunDto } from '../api/types';
import { errorMessage, useApi } from './api';
import { initialRunState, isRunActive, runReducer, type RunPhase, type RunTotals, type StepRunInfo, type SuspensionInfo } from './runReducer';
import { usePackages } from './packages';
import { useSecrets } from './secrets';
import { useSuspendedList } from './suspended';
import { useWorkflow } from './workflow';

export interface RunValue {
  status: RunPhase;
  runId: string | null;
  stepStates: Record<string, StepRunInfo>;
  events: RunEventDto[];
  totals: RunTotals;
  error: string | null;
  /** Tipo del error de la ejecución fallida (`Timeout`, `WorkflowTimeout`, `LlmHttp401`...), si el servidor lo da. */
  errorType: string | null;
  /** El flujo de eventos se ha cortado y se está retomando (los eventos que falten llegarán al reconectar). */
  reconnecting: boolean;
  /** Qué espera la ejecución cuando `status` es `suspended`. */
  suspension: SuspensionInfo | null;
  /** runId de la ejecución suspendida de la que viene la actual (tras reanudar). */
  resumedFrom: string | null;
  /** Ejecuciones suspendidas conocidas por el servidor (incluidas las de sesiones anteriores). */
  suspended: SuspendedRunDto[];
  suspendedError: string | null;
  /** Ejecuta el documento tal como está en el editor (aunque no esté guardado) con la configuración del paquete abierto. */
  start: (input: JsonValue, context?: RunContextDto) => Promise<void>;
  /**
   * Se engancha a una ejecución que ya existe en el servidor (el turno de una sesión): repite sus eventos y sigue los
   * nuevos con el mismo reductor que `start`. Lanza si hay una ejecución en curso.
   */
  attach: (runId: string) => Promise<void>;
  /** Reanuda una ejecución suspendida con la respuesta: abre una ejecución nueva enlazada con la anterior. */
  resume: (runId: string, response: JsonValue) => Promise<void>;
  /** Descarta una suspensión en el servidor (borra su registro y su contexto) y la quita de la lista. */
  discardSuspended: (runId: string) => Promise<void>;
  cancel: () => Promise<void>;
  /** Olvida la ejecución anterior (el lienzo vuelve a pintar sin estados). */
  reset: () => void;
}

const RunContext = createContext<RunValue | null>(null);

export function RunProvider({ children }: { children: ReactNode }) {
  const api = useApi();
  const { document } = useWorkflow();
  const { current, ensureTrusted } = usePackages();
  const { withUnlock } = useSecrets();
  const currentRef = useRef(current);
  currentRef.current = current;
  const [state, dispatch] = useReducer(runReducer, initialRunState);
  const [connection, setConnection] = useState<SseConnectionStatus | null>(null);
  const subscription = useRef<AbortController | null>(null);
  const documentRef = useRef(document);
  documentRef.current = document;
  const stateRef = useRef(state);
  stateRef.current = state;
  const list = useSuspendedList(api, `${state.runId ?? ''}:${state.status}`);

  useEffect(() => () => subscription.current?.abort(), []);

  /** Lanza la petición (`begin` devuelve el runId) y sigue los eventos de la ejecución resultante. */
  const launch = useCallback(
    async (begin: () => Promise<string>, resumedFrom?: string) => {
      if (isRunActive(stateRef.current.status)) throw new Error('Ya hay una ejecución en curso.');
      subscription.current?.abort();
      const controller = new AbortController();
      subscription.current = controller;
      setConnection(null);
      dispatch({ type: 'starting', resumedFrom });
      let runId: string;
      try {
        runId = await begin();
      } catch (e) {
        dispatch({ type: 'startFailed', error: errorMessage(e) });
        return;
      }
      if (controller.signal.aborted) return;
      dispatch({ type: 'started', runId });
      try {
        await api.subscribeRun(runId, {
          signal: controller.signal,
          onEvent: (event) => dispatch({ type: 'event', event }),
          onStatus: (status) => {
            if (controller.signal.aborted) return;
            setConnection(status);
            // 4xx definitivo (p. ej. 404: tras un reinicio el servidor ya no tiene esa ejecución): sin esto se quedaba «en curso».
            if (status === 'failed') {
              dispatch({ type: 'startFailed', error: 'No se pueden seguir los eventos: la ejecución ya no está en el servidor.' });
            }
          },
        });
      } catch (e) {
        if (!controller.signal.aborted) dispatch({ type: 'startFailed', error: errorMessage(e) });
      }
    },
    [api],
  );

  const start = useCallback(
    async (input: JsonValue, context?: RunContextDto) => {
      // Un paquete ajeno pide confianza antes de su primera ejecución (§8); si el usuario no confía, no se lanza.
      if (!(await ensureTrusted())) return;
      await launch(async () => {
        const pkg = currentRef.current;
        if (!pkg) throw new Error('Abre un paquete para ejecutarlo.');
        // 423 `secrets_locked`: el workflow necesita claves cifradas; se pide la contraseña maestra y se repite.
        const send = () => withUnlock(() => api.startRun({ package: pkg.id, source: 'working', document: documentRef.current, input, ...(context ? { context } : {}) }));
        try {
          return (await send()).runId;
        } catch (e) {
          // El servidor puede saber antes que la UI que el paquete no es de confianza (cambió la configuración por fuera).
          if (e instanceof ApiError && e.code === 'untrusted_package' && (await ensureTrusted({ force: true, trust: e.body.trust }))) return (await send()).runId;
          throw e;
        }
      });
    },
    [api, launch, ensureTrusted, withUnlock],
  );

  const attach = useCallback((runId: string) => launch(async () => runId), [launch]);

  const resume = useCallback(
    async (runId: string, response: JsonValue) => {
      if (isRunActive(stateRef.current.status)) throw new Error('Ya hay una ejecución en curso.');
      // Un fallo de la reanudación (409, 404…) llega a quien la pidió sin tocar la ejecución que se está viendo.
      const next = (await api.resumeRun(runId, response)).runId;
      await launch(async () => next, runId);
    },
    [api, launch],
  );

  const cancel = useCallback(async () => {
    const { runId, status } = stateRef.current;
    if (!runId || !isRunActive(status)) return;
    await api.cancelRun(runId);
  }, [api]);

  const reset = useCallback(() => {
    subscription.current?.abort();
    subscription.current = null;
    setConnection(null);
    dispatch({ type: 'reset' });
  }, []);

  const value = useMemo<RunValue>(
    () => ({
      status: state.status,
      runId: state.runId,
      stepStates: state.stepStates,
      events: state.events,
      totals: state.totals,
      error: state.error,
      errorType: state.errorType,
      reconnecting: connection === 'reconnecting' && isRunActive(state.status),
      suspension: state.suspension,
      resumedFrom: state.resumedFrom,
      suspended: list.suspended,
      suspendedError: list.error,
      start,
      attach,
      resume,
      discardSuspended: list.discard,
      cancel,
      reset,
    }),
    [state, connection, list.suspended, list.error, list.discard, start, attach, resume, cancel, reset],
  );
  return <RunContext.Provider value={value}>{children}</RunContext.Provider>;
}

export function useRun(): RunValue {
  const value = useContext(RunContext);
  if (!value) throw new Error('useRun() necesita un <RunProvider> por encima.');
  return value;
}
