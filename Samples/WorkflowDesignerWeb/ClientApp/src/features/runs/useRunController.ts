// Controlador del panel de ejecución: entrada recordada por workflow, validación previa, arranque/cancelación,
// resultado final y reloj. El estado de la ejecución en sí viene de useRun(); aquí solo se coordina.
import { useCallback, useEffect, useMemo, useRef, useState } from 'react';
import type { JsonValue } from '../../api/types';
import { errorMessage, useApi, useRun, useWorkflow } from '../../state';
import { buildStepRows, isActivePhase, runDurationMs } from './runAggregates';
import { saveLastInput } from './runInput';
import { useRunContext } from './useRunContext';
import { useRunInput } from './useRunInput';

export interface RunResult {
  result: JsonValue | undefined;
  error: string | undefined;
  errorType?: string;
}

const TICK_MS = 500;

function useNow(active: boolean): number {
  const [now, setNow] = useState(() => Date.now());
  useEffect(() => {
    if (!active) return;
    const timer = setInterval(() => setNow(Date.now()), TICK_MS);
    return () => clearInterval(timer);
  }, [active]);
  return now;
}

export function useRunController() {
  const run = useRun();
  const api = useApi();
  const { fileName, errors, actions } = useWorkflow();
  const runInput = useRunInput(fileName);
  const { input, parsed, schemaIssues } = runInput;
  const context = useRunContext();
  const [blocked, setBlocked] = useState(false);
  const [startedAtMs, setStartedAtMs] = useState<number | null>(null);
  const [finishedAtMs, setFinishedAtMs] = useState<number | null>(null);
  const [fetched, setFetched] = useState<(RunResult & { runId: string }) | null>(null);
  const active = isActivePhase(run.status);
  const now = useNow(active);
  const fileRef = useRef(fileName);
  fileRef.current = fileName;

  useEffect(() => {
    if (errors.length === 0) setBlocked(false);
  }, [errors.length]);

  const terminal = run.status === 'completed' || run.status === 'failed' || run.status === 'cancelled';
  useEffect(() => {
    if (terminal) setFinishedAtMs((current) => current ?? Date.now());
  }, [terminal]);

  // El resultado final solo lo da GET /runs/{id}: se pide al terminar.
  useEffect(() => {
    const runId = run.runId;
    if (!terminal || !runId) return;
    let alive = true;
    api.getRun(runId).then(
      (info) => alive && setFetched({ runId, result: info.result, error: info.error, errorType: info.errorType }),
      (e: unknown) => alive && setFetched({ runId, result: undefined, error: errorMessage(e) }),
    );
    return () => {
      alive = false;
    };
  }, [api, terminal, run.runId]);

  const execute = useCallback(async () => {
    if (active || !parsed.ok || !context.parsed.ok || schemaIssues.length > 0) return;
    if (errors.length > 0) {
      setBlocked(true);
      return;
    }
    setBlocked(false);
    setFetched(null);
    setStartedAtMs(Date.now());
    setFinishedAtMs(null);
    saveLastInput(fileRef.current, input);
    await run.start(parsed.value, context.parsed.value).catch(() => undefined);
  }, [active, parsed, context.parsed, schemaIssues.length, errors.length, input, run]);

  const result: RunResult | null = fetched && fetched.runId === run.runId && terminal ? fetched : null;
  const durationMs = runDurationMs({ events: run.events, startedAtMs, finishedAtMs, nowMs: now, status: run.status });
  const rows = useMemo(() => buildStepRows(run.stepStates, run.events), [run.stepStates, run.events]);

  return {
    run,
    active,
    runInput,
    context,
    input,
    changeInput: runInput.changeInput,
    parsed,
    execute,
    blocked: blocked && errors.length > 0,
    validationErrors: errors,
    selectStep: actions.select,
    durationMs,
    rows,
    result,
    /** Error a mostrar: el de la ejecución (run.failed o al lanzarla) o el que devuelve GET /runs/{id}. */
    errorText: run.error ?? result?.error ?? null,
    /** Tipo del error (`Timeout`, `LlmHttp401`...) que acompaña a `errorText`, si el servidor lo da. */
    errorType: run.errorType ?? result?.errorType ?? null,
  };
}

export type RunController = ReturnType<typeof useRunController>;
