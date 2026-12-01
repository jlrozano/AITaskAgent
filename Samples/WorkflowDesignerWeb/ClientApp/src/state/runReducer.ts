// Estado de la ejecución en curso a partir de los eventos del pipeline (§7). Puro e idempotente ante el replay:
// un evento con `seq` ya visto se ignora.
import type { JsonValue, RunEventDto } from '../api/types';

export type StepRunState = 'idle' | 'running' | 'suspended' | 'ok' | 'failed';

export interface StepRunInfo {
  state: StepRunState;
  durationMs?: number;
  error?: string;
  /** Tipo del fallo (`Timeout`, `LlmHttp401`...), si el servidor lo da. */
  errorType?: string;
  /** Tokens acumulados del step (prompt + completion de todas sus respuestas LLM). */
  tokens?: number;
  costUsd?: number;
}

/** `idle`: sin ejecución; `starting`: pedida, aún sin runId; el resto, como el backend. */
export type RunPhase = 'idle' | 'starting' | 'running' | 'suspended' | 'completed' | 'failed' | 'cancelled';

/** Lo que pide un `SuspendStep` (datos del evento `run.suspended`). */
export interface SuspensionInfo {
  stepId: string;
  stepPath?: string;
  marker?: string;
  message: string;
  dataToReview?: JsonValue;
  /** Presente si la respuesta anterior se rechazó y el step volvió a suspenderse. */
  rejectionReason?: string;
}

export interface RunTotals {
  promptTokens: number;
  completionTokens: number;
  tokens: number;
  costUsd: number;
}

export interface RunState {
  runId: string | null;
  status: RunPhase;
  stepStates: Record<string, StepRunInfo>;
  events: RunEventDto[];
  totals: RunTotals;
  /** Error de la ejecución (run.failed) o al lanzarla. */
  error: string | null;
  /** Tipo del error de la ejecución (run.failed). */
  errorType: string | null;
  lastSeq: number;
  /** Mientras `status` es `suspended`: qué espera la ejecución. */
  suspension: SuspensionInfo | null;
  /** runId de la ejecución suspendida de la que viene esta (reanudación). */
  resumedFrom: string | null;
}

/**
 * Tope de eventos guardados en memoria; los más antiguos se descartan (los totales no se pierden).
 *
 * Se mantiene en 2000 tras medirlo (2026-10-18, solo el reducer, 30 000 eventos seguidos, jsdom): con 2000 son 153 ms
 * (~5 µs/evento); con 20 000 son 4 753 ms (~160 µs/evento). Cada evento copia el array entero (estado inmutable),
 * así que el coste crece linealmente con el tope y bloquearía el hilo en ejecuciones largas, aparte de lo que
 * cuesta recorrer los eventos en el registro (`eventStepIds`). La ventana del registro (50 000 filas aisladas en
 * eventFilter.test.ts) aguanta la pintura, pero no es el cuello de botella. Subirlo exige antes un almacén
 * troceado o mutable con versión; los totales y el estado por step no dependen de este tope.
 */
export const MAX_EVENTS = 2000;

export type RunAction =
  | { type: 'starting'; resumedFrom?: string }
  | { type: 'started'; runId: string }
  | { type: 'startFailed'; error: string }
  | { type: 'event'; event: RunEventDto }
  | { type: 'reset' };

export const initialRunState: RunState = {
  runId: null,
  status: 'idle',
  stepStates: {},
  events: [],
  totals: { promptTokens: 0, completionTokens: 0, tokens: 0, costUsd: 0 },
  error: null,
  errorType: null,
  lastSeq: 0,
  suspension: null,
  resumedFrom: null,
};

function num(value: JsonValue | undefined): number | undefined {
  return typeof value === 'number' && Number.isFinite(value) ? value : undefined;
}

function str(value: JsonValue | undefined): string | undefined {
  return typeof value === 'string' ? value : undefined;
}

function patchStep(state: RunState, stepId: string, patch: (current: StepRunInfo) => StepRunInfo): Record<string, StepRunInfo> {
  const current = state.stepStates[stepId] ?? { state: 'idle' };
  return { ...state.stepStates, [stepId]: patch(current) };
}

function applyEvent(state: RunState, event: RunEventDto): RunState {
  const data = event.data ?? {};
  const id = event.stepId;
  switch (event.type) {
    case 'run.started':
      return { ...state, status: 'running' };
    case 'run.completed':
      return { ...state, status: 'completed' };
    case 'run.failed':
      return { ...state, status: 'failed', error: event.message ?? str(data.error) ?? 'La ejecución ha fallado.', errorType: str(data.errorType) ?? null };
    case 'run.cancelled':
      return { ...state, status: 'cancelled' };
    case 'run.suspended': {
      // El pipeline ya no corre: el step que espera y sus contenedores pasan de «en curso» a «suspendido».
      const stepStates = Object.fromEntries(
        Object.entries(state.stepStates).map(([key, info]) => [key, info.state === 'running' ? { ...info, state: 'suspended' as const } : info]),
      );
      const waiting = str(data.stepId) ?? id;
      if (waiting) stepStates[waiting] = { ...(stepStates[waiting] ?? { state: 'idle' }), state: 'suspended', error: undefined };
      const suspension: SuspensionInfo = { stepId: waiting ?? '', message: str(data.message) ?? event.message ?? 'La ejecución espera información.' };
      const stepPath = str(data.stepPath) ?? event.stepPath;
      if (stepPath) suspension.stepPath = stepPath;
      const marker = str(data.marker);
      if (marker) suspension.marker = marker;
      if (data.dataToReview !== undefined) suspension.dataToReview = data.dataToReview;
      const rejection = str(data.rejectionReason);
      if (rejection) suspension.rejectionReason = rejection;
      return { ...state, status: 'suspended', stepStates, suspension };
    }
    case 'run.resumed':
      return { ...state, resumedFrom: str(data.resumedFrom) ?? state.resumedFrom };
    case 'step.started':
      // Un reintento o una nueva vuelta de bucle vuelve a poner el step en marcha y borra el error anterior.
      return id ? { ...state, stepStates: patchStep(state, id, (c) => ({ ...c, state: 'running', error: undefined, errorType: undefined })) } : state;
    case 'step.completed': {
      if (!id) return state;
      const success = data.success !== false;
      return {
        ...state,
        stepStates: patchStep(state, id, (c) => ({
          ...c,
          state: success ? 'ok' : 'failed',
          durationMs: num(data.durationMs) ?? c.durationMs,
          error: success ? undefined : (str(data.error) ?? event.message ?? 'Error'),
          errorType: success ? undefined : str(data.errorType),
        })),
      };
    }
    case 'step.timeout':
      return id
        ? { ...state, stepStates: patchStep(state, id, (c) => ({ ...c, state: 'failed', error: event.message ?? 'Tiempo agotado', errorType: str(data.errorType) ?? 'Timeout' })) }
        : state;
    case 'llm.response': {
      const prompt = num(data.promptTokens) ?? 0;
      const completion = num(data.completionTokens) ?? 0;
      const cost = num(data.costUsd) ?? 0;
      const totals: RunTotals = {
        promptTokens: state.totals.promptTokens + prompt,
        completionTokens: state.totals.completionTokens + completion,
        tokens: state.totals.tokens + prompt + completion,
        costUsd: state.totals.costUsd + cost,
      };
      const stepStates = id
        ? patchStep(state, id, (c) => ({ ...c, tokens: (c.tokens ?? 0) + prompt + completion, costUsd: (c.costUsd ?? 0) + cost }))
        : state.stepStates;
      return { ...state, totals, stepStates };
    }
    default:
      return state;
  }
}

export function runReducer(state: RunState, action: RunAction): RunState {
  switch (action.type) {
    case 'reset':
      return initialRunState;
    case 'starting':
      return { ...initialRunState, status: 'starting', resumedFrom: action.resumedFrom ?? null };
    case 'started':
      return { ...state, runId: action.runId, status: state.status === 'starting' ? 'running' : state.status };
    case 'startFailed':
      return { ...state, status: 'failed', error: action.error };
    case 'event': {
      const { event } = action;
      if (state.runId !== null && event.runId !== state.runId) return state;
      if (event.seq <= state.lastSeq) return state;
      const applied = applyEvent(state, event);
      const events = state.events.length >= MAX_EVENTS ? [...state.events.slice(1 - MAX_EVENTS), event] : [...state.events, event];
      return { ...applied, events, lastSeq: event.seq };
    }
  }
}

export function isRunActive(status: RunPhase): boolean {
  return status === 'starting' || status === 'running';
}
