// Controlador de la sesión: lista y sesión actual (el servidor es la fuente de verdad), último uso recordado por
// paquete, envío de turnos, y seguimiento en vivo del turno en curso con useRun().attach. Al terminar un turno
// (o suspenderse) se vuelve a pedir la sesión: el turno se completa en el servidor aunque se cierre el navegador.
import { useCallback, useEffect, useRef, useState } from 'react';
import { ApiError } from '../../../api/client';
import type { JsonValue, SessionDto, SessionSummaryDto, TurnDto } from '../../../api/types';
import { errorMessage, useApi, usePackages, useRun, useSecrets } from '../../../state';
import { isOpenTurn, loadLastSession, saveLastSession } from './sessionModel';

const SETTLED = new Set(['completed', 'failed', 'cancelled', 'suspended']);
const SETTLE_TRIES = 8;
const sleep = (ms: number) => new Promise<void>((resolve) => setTimeout(resolve, ms));
const noop = () => undefined;

export function useSessionController(enabled: boolean) {
  const api = useApi();
  const run = useRun();
  const { current: openPackage, dirty, ensureTrusted } = usePackages();
  const { withUnlock } = useSecrets();
  const packageId = openPackage?.id ?? null;
  const [sessions, setSessions] = useState<SessionSummaryDto[]>([]);
  const [session, setSession] = useState<SessionDto | null>(null);
  const [pending, setPending] = useState<JsonValue | undefined>(undefined);
  const [error, setError] = useState<string | null>(null);
  const [sending, setSending] = useState(false);
  const runRef = useRef(run);
  runRef.current = run;
  const sessionRef = useRef(session);
  sessionRef.current = session;
  const ticket = useRef(0);
  /** runId del turno que se está siguiendo; una reanudación lo sustituye por el runId nuevo. */
  const followed = useRef<string | null>(null);

  const refreshList = useCallback(async () => {
    if (!packageId) return setSessions([]);
    try {
      setSessions(await api.listSessions(packageId));
    } catch (e) {
      setError(errorMessage(e));
    }
  }, [api, packageId]);

  /** Engancha el lienzo y los eventos al turno abierto de la sesión si no se está siguiendo ya. */
  const follow = useCallback((dto: SessionDto) => {
    const last = dto.items.at(-1);
    const current = runRef.current;
    if (!last || !isOpenTurn(last) || current.runId === last.runId || current.status === 'starting' || current.status === 'running') return;
    followed.current = last.runId;
    // Un turno suspendido tras un reinicio ya no tiene eventos que seguir: se queda en reposo y se reanuda con su pregunta.
    const suspended = last.status === 'suspended';
    current
      .attach(last.runId)
      .then(async () => {
        if (!suspended) return;
        await sleep(30);
        if (runRef.current.runId === last.runId && runRef.current.status === 'failed') runRef.current.reset();
      })
      .catch(noop);
  }, []);

  const load = useCallback(
    async (id: string, attach: boolean): Promise<SessionDto | null> => {
      const mine = ++ticket.current;
      try {
        const dto = await api.getSession(id);
        if (mine !== ticket.current) return dto;
        setSession(dto);
        setError(null);
        if (attach) follow(dto);
        return dto;
      } catch (e) {
        if (mine === ticket.current) {
          setSession(null);
          if (e instanceof ApiError && e.status === 404) saveLastSession(packageId, null);
          else setError(errorMessage(e));
        }
        return null;
      }
    },
    [api, packageId, follow],
  );

  // Cambio de workflow: lista de sus sesiones y la última usada.
  useEffect(() => {
    if (!enabled) return;
    ticket.current++;
    setSession(null);
    setPending(undefined);
    setError(null);
    if (!packageId) {
      setSessions([]);
      return;
    }
    let alive = true;
    api.listSessions(packageId).then(
      (list) => {
        if (!alive) return;
        setSessions(list);
        const remembered = loadLastSession(packageId);
        if (remembered && list.some((s) => s.id === remembered)) void load(remembered, true);
      },
      (e: unknown) => alive && setError(errorMessage(e)),
    );
    return () => {
      alive = false;
    };
  }, [api, enabled, packageId, load]);

  // El turno seguido terminó o se suspendió: se pide la sesión hasta que el servidor lo refleje.
  useEffect(() => {
    if (!enabled || !run.runId) return;
    const last = sessionRef.current?.items.at(-1);
    if (run.runId !== followed.current && run.resumedFrom && (run.resumedFrom === followed.current || run.resumedFrom === last?.runId)) {
      followed.current = run.runId;
    }
    if (run.runId !== followed.current || !SETTLED.has(run.status)) return;
    const id = sessionRef.current?.id;
    if (!id) return;
    const runId = run.runId;
    let alive = true;
    void (async () => {
      for (let i = 0; i < SETTLE_TRIES && alive; i++) {
        const dto = await api.getSession(id).catch(() => null);
        if (!alive) return;
        const last = dto?.items.at(-1);
        if (dto && last && last.runId === runId && last.status !== 'running') {
          setSession(dto);
          void refreshList();
          return;
        }
        await sleep(i === 0 ? 100 : 400);
      }
    })();
    return () => {
      alive = false;
    };
  }, [api, enabled, run.runId, run.status, run.resumedFrom, refreshList]);

  const select = useCallback(
    (id: string) => {
      saveLastSession(packageId, id);
      setPending(undefined);
      void load(id, true);
    },
    [packageId, load],
  );

  const newSession = useCallback(() => {
    ticket.current++;
    saveLastSession(packageId, null);
    setSession(null);
    setPending(undefined);
    setError(null);
  }, [packageId]);

  const remove = useCallback(
    async (id: string, conversation: boolean) => {
      try {
        await api.deleteSession(id, { conversation });
      } catch (e) {
        if (!(e instanceof ApiError && e.status === 404)) {
          setError(errorMessage(e));
          return;
        }
      }
      if (sessionRef.current?.id === id) newSession();
      await refreshList();
    },
    [api, newSession, refreshList],
  );

  /** Crea la sesión si hace falta y lanza el turno. true si el servidor lo aceptó. */
  const send = useCallback(
    async (input: JsonValue): Promise<boolean> => {
      if (!packageId) {
        setError('Abre un paquete para iniciar una sesión.');
        return false;
      }
      // Un paquete ajeno pide confianza antes de su primera ejecución (§8).
      if (!(await ensureTrusted())) return false;
      setSending(true);
      setError(null);
      setPending(input);
      try {
        let active = sessionRef.current;
        if (!active) {
          active = await withUnlock(() => api.createSession({ package: packageId }));
          setSession(active);
          saveLastSession(packageId, active.id);
        }
        // El servidor puede saber antes que la UI que el paquete no es de confianza: pregunta y reintenta una vez.
        // 423 `secrets_locked`: se pide la contraseña maestra y se repite el envío una vez.
        const turn = () => withUnlock(() => api.startTurn(active.id, input));
        let started;
        try {
          started = await turn();
        } catch (e) {
          if (!(e instanceof ApiError && e.code === 'untrusted_package' && (await ensureTrusted({ force: true, trust: e.body.trust })))) throw e;
          started = await turn();
        }
        const { runId } = started;
        followed.current = runId;
        runRef.current.attach(runId).catch((e: unknown) => setError(errorMessage(e)));
        await load(active.id, false);
        void refreshList();
        return true;
      } catch (e) {
        setError(errorMessage(e));
        return false;
      } finally {
        setPending(undefined);
        setSending(false);
      }
    },
    [api, packageId, load, refreshList, ensureTrusted, withUnlock],
  );

  const stop = useCallback(
    async (turn: TurnDto) => {
      try {
        const current = runRef.current;
        await api.cancelRun(current.resumedFrom === turn.runId && current.runId ? current.runId : turn.runId);
      } catch (e) {
        // 409: el turno ya había terminado; se recarga para reflejarlo.
        if (!(e instanceof ApiError && e.status === 409)) setError(errorMessage(e));
        if (sessionRef.current) void load(sessionRef.current.id, false);
      }
    },
    [api, load],
  );

  /** Descartar la pregunta de un turno suspendido: el turno queda `cancelled`. */
  const discard = useCallback(
    async (turn: TurnDto) => {
      await runRef.current.discardSuspended(turn.runId);
      if (runRef.current.runId === turn.runId) runRef.current.reset();
      if (sessionRef.current) await load(sessionRef.current.id, false);
      void refreshList();
    },
    [load, refreshList],
  );

  /** Los eventos de un turno pasado: se engancha a su run (no se puede mientras otro se está ejecutando). */
  const showEvents = useCallback((turn: TurnDto): boolean => {
    const current = runRef.current;
    if (current.runId === turn.runId) return true;
    if (current.status === 'starting' || current.status === 'running') {
      setError('Espera a que termine la ejecución en curso para ver los eventos de otro turno.');
      return false;
    }
    followed.current = null;
    current.attach(turn.runId).catch((e: unknown) => setError(errorMessage(e)));
    return true;
  }, []);

  const lastTurn = session?.items.at(-1);
  return {
    packageId,
    dirty,
    sessions,
    session,
    pending,
    error,
    sending,
    openTurn: isOpenTurn(lastTurn) ? lastTurn : undefined,
    busy: sending || isOpenTurn(lastTurn),
    select,
    newSession,
    remove,
    send,
    stop,
    discard,
    showEvents,
    clearError: useCallback(() => setError(null), []),
  };
}

export type SessionController = ReturnType<typeof useSessionController>;
