// Agregados puros de una ejecución: duración, filas por step y formatos de cifras. Sin React.
import type { RunEventDto } from '../../api/types';
import { TERMINAL_RUN_EVENTS } from '../../api/types';
import type { RunPhase, StepRunInfo } from '../../state';

export interface StepRow {
  stepId: string;
  state: StepRunInfo['state'];
  durationMs?: number;
  /** Veces que ha arrancado (reintentos y vueltas de bucle suman), según los eventos disponibles. */
  attempts: number;
  tokens?: number;
  costUsd?: number;
  error?: string;
  errorType?: string;
}

/** Filas por step en orden de aparición en los eventos; los steps sin eventos (solo estado) van al final. */
export function buildStepRows(stepStates: Record<string, StepRunInfo>, events: readonly RunEventDto[]): StepRow[] {
  const attempts = new Map<string, number>();
  for (const event of events) {
    if (event.type === 'step.started' && event.stepId) attempts.set(event.stepId, (attempts.get(event.stepId) ?? 0) + 1);
  }
  const order = [...attempts.keys()];
  for (const id of Object.keys(stepStates)) if (!attempts.has(id)) order.push(id);
  return order.map((stepId) => {
    const info = stepStates[stepId] ?? { state: 'idle' as const };
    return {
      stepId,
      state: info.state,
      durationMs: info.durationMs,
      attempts: attempts.get(stepId) ?? 0,
      tokens: info.tokens,
      costUsd: info.costUsd,
      error: info.error,
      errorType: info.errorType,
    };
  });
}

export interface DurationInput {
  events: readonly RunEventDto[];
  /** Instante (ms) en que se pidió la ejecución: respaldo si `run.started` ya salió de la ventana de eventos. */
  startedAtMs: number | null;
  /** Instante (ms) en que se supo que terminó. */
  finishedAtMs: number | null;
  nowMs: number;
  status: RunPhase;
}

/** Duración en ms, o null si no hay ejecución. Prefiere las marcas de tiempo del servidor a las del navegador. */
export function runDurationMs({ events, startedAtMs, finishedAtMs, nowMs, status }: DurationInput): number | null {
  if (status === 'idle') return null;
  const first = events[0];
  const serverStart = first?.type === 'run.started' ? Date.parse(first.ts) : NaN;
  const start = Number.isFinite(serverStart) ? serverStart : startedAtMs;
  if (start === null) return null;
  const last = events[events.length - 1];
  const serverEnd = last && TERMINAL_RUN_EVENTS.has(last.type) ? Date.parse(last.ts) : NaN;
  const active = status === 'starting' || status === 'running';
  const end = Number.isFinite(serverEnd) ? serverEnd : active ? nowMs : (finishedAtMs ?? nowMs);
  return Math.max(0, end - start);
}

export function formatDuration(ms: number | null | undefined): string {
  if (ms === null || ms === undefined) return '—';
  if (ms < 1000) return `${Math.round(ms)} ms`;
  if (ms < 60_000) return `${(ms / 1000).toFixed(1)} s`;
  const minutes = Math.floor(ms / 60_000);
  return `${minutes} min ${Math.round((ms % 60_000) / 1000)} s`;
}

export function formatTokens(tokens: number | null | undefined): string {
  return tokens === null || tokens === undefined ? '—' : tokens.toLocaleString('es-ES');
}

export function formatCost(costUsd: number | null | undefined): string {
  if (costUsd === null || costUsd === undefined) return '—';
  return `$${costUsd.toFixed(costUsd < 0.01 && costUsd > 0 ? 6 : 4)}`;
}

export const STATUS_LABEL: Record<RunPhase, string> = {
  idle: 'Sin ejecutar',
  starting: 'Iniciando',
  running: 'En curso',
  suspended: 'Suspendida, esperando información',
  completed: 'Completada',
  failed: 'Fallida',
  cancelled: 'Cancelada',
};

/** La ejecución está pedida o en curso (permite cancelar, impide lanzar otra). */
export function isActivePhase(status: RunPhase): boolean {
  return status === 'starting' || status === 'running';
}
