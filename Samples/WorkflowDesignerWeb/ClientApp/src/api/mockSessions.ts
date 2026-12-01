// Sesiones simuladas (§11): historial de turnos en memoria, con la «memoria» (`context.set`) que pasa de un turno al
// siguiente. Cada turno es una ejecución de la API simulada; el observador de esa ejecución actualiza el turno, como
// haría el servidor (el turno se completa aunque nadie esté escuchando el SSE).
import { ApiError } from './client';
import type {
  CreateSessionRequest,
  JsonValue,
  RunEventDto,
  SessionDto,
  SessionSummaryDto,
  StartTurnResponse,
  TurnDto,
  WorkflowDocumentDto,
} from './types';

/** Reacción a un evento de la ejecución; si devuelve un valor, pasa a ser el `result` de `GET /runs/{id}`. */
export type TurnObserver = (event: RunEventDto) => JsonValue | undefined;

export interface MockSessionDeps {
  /** Documento guardado del paquete (los turnos ejecutan lo guardado). Lanza 404 si no existe. */
  documentOf: (packageId: string) => WorkflowDocumentDto;
  /** Nombre visible del paquete. Lanza 404 si no existe. */
  nameOf: (packageId: string) => string;
  /** Lanza la ejecución del turno y le engancha el observador (antes de que salga su primer evento). */
  launch: (packageId: string, document: WorkflowDocumentDto, input: JsonValue, observer: TurnObserver) => string;
  /** Descarta la suspensión de un run (registro y contexto). */
  discardRun: (runId: string) => void;
}

const TITLE_LIMIT = 60;
const clone = <T>(value: T): T => structuredClone(value);

/** Texto del mensaje: la cadena, la primera propiedad de texto (sin `$…`) o el JSON compacto. */
export function messageText(input: JsonValue): string {
  if (typeof input === 'string') return input;
  if (input && typeof input === 'object' && !Array.isArray(input)) {
    const text = Object.entries(input).find(([key, value]) => !key.startsWith('$') && typeof value === 'string');
    if (text) return text[1] as string;
  }
  return JSON.stringify(input);
}

export function createMockSessions(deps: MockSessionDeps) {
  const sessions = new Map<string, SessionDto>();
  const turnOfRun = new Map<string, { sessionId: string; n: number }>();
  /** Sesiones con título dado al crearlas: el primer mensaje no lo sustituye. */
  const titled = new Set<string>();
  let counter = 0;

  const notFound = (id: string): never => {
    throw new ApiError(404, `No existe la sesión «${id}».`);
  };
  const find = (id: string) => sessions.get(id) ?? notFound(id);
  const touch = (session: SessionDto) => {
    session.updatedAt = new Date().toISOString();
  };
  const summary = ({ id, packageId, workflow, title, items, updatedAt }: SessionDto): SessionSummaryDto => ({ id, packageId, workflow, title, turns: items.length, updatedAt });

  function observerFor(sessionId: string, n: number): TurnObserver {
    return (event) => {
      const session = sessions.get(sessionId);
      const turn = session?.items.find((t) => t.n === n);
      if (!session || !turn) return undefined;
      const data = event.data ?? {};
      if (event.type === 'llm.response') {
        turn.promptTokens = (turn.promptTokens ?? 0) + Number(data.promptTokens ?? 0);
        turn.completionTokens = (turn.completionTokens ?? 0) + Number(data.completionTokens ?? 0);
        turn.costUsd = Number(((turn.costUsd ?? 0) + Number(data.costUsd ?? 0)).toFixed(6));
        return undefined;
      }
      const end = (status: TurnDto['status']) => {
        turn.status = status;
        turn.finishedAt = event.ts;
        turn.durationMs = Math.max(0, Date.parse(event.ts) - Date.parse(turn.startedAt));
        delete turn.suspension;
        touch(session);
      };
      switch (event.type) {
        case 'run.completed': {
          const text = messageText(turn.input);
          const before = session.memory.lastInput;
          const recall = typeof before === 'string' ? `\nRecuerdo que en el turno anterior dijiste «${before}».` : '';
          turn.output = `Turno ${turn.n}: «${text}».${recall}`;
          session.memory = { ...session.memory, lastInput: text, turns: turn.n };
          end('completed');
          return turn.output;
        }
        case 'run.failed':
          turn.error = event.message ?? 'La ejecución ha fallado.';
          end('failed');
          return undefined;
        case 'run.cancelled':
          end('cancelled');
          return undefined;
        case 'run.suspended':
          turn.status = 'suspended';
          turn.suspension = {
            stepId: String(data.stepId ?? event.stepId ?? ''),
            marker: String(data.marker ?? ''),
            ...(typeof data.message === 'string' ? { message: data.message } : {}),
            ...(data.dataToReview !== undefined ? { dataToReview: data.dataToReview } : {}),
            ...(typeof data.rejectionReason === 'string' ? { rejectionReason: data.rejectionReason } : {}),
          };
          touch(session);
          return undefined;
        default:
          return undefined;
      }
    };
  }

  return {
    list: (packageId?: string): SessionSummaryDto[] =>
      [...sessions.values()]
        .filter((s) => packageId === undefined || s.packageId === packageId)
        .sort((a, b) => b.updatedAt.localeCompare(a.updatedAt) || b.id.localeCompare(a.id, undefined, { numeric: true }))
        .map(summary),

    create(request: CreateSessionRequest): SessionDto {
      const workflow = deps.nameOf(request.package);
      const id = `s-${++counter}`;
      const now = new Date().toISOString();
      const session: SessionDto = {
        id,
        packageId: request.package,
        workflow,
        title: request.title?.trim() || workflow,
        turns: 0,
        updatedAt: now,
        createdAt: now,
        conversationId: `sess-${id}`,
        memory: {},
        items: [],
      };
      sessions.set(id, session);
      if (request.title?.trim()) titled.add(id);
      return clone(session);
    },

    get: (id: string): SessionDto => {
      const session = find(id);
      return clone({ ...session, turns: session.items.length });
    },

    remove(id: string): void {
      const session = find(id);
      if (session.items.some((t) => t.status === 'running')) throw new ApiError(409, 'La sesión tiene un turno en curso.');
      for (const turn of session.items) {
        if (turn.status === 'suspended') deps.discardRun(turn.runId);
        turnOfRun.delete(turn.runId);
      }
      sessions.delete(id);
      titled.delete(id);
    },

    startTurn(id: string, input: JsonValue): StartTurnResponse {
      const session = find(id);
      if (session.items.some((t) => t.status === 'running' || t.status === 'suspended')) {
        throw new ApiError(409, 'La sesión tiene un turno en curso o suspendido sin resolver.');
      }
      const document = deps.documentOf(session.packageId!);
      const n = session.items.length + 1;
      if (n === 1 && !titled.has(id)) session.title = messageText(input).slice(0, TITLE_LIMIT) || session.title;
      const runId = deps.launch(session.packageId!, clone(document), clone(input), observerFor(id, n));
      session.items.push({ n, runId, status: 'running', input: clone(input), startedAt: new Date().toISOString() });
      session.turns = session.items.length;
      turnOfRun.set(runId, { sessionId: id, n });
      touch(session);
      return { n, runId };
    },

    /** Una reanudación abre otra ejecución: el turno pasa a ella y recuerda la anterior. */
    resumed(oldRunId: string, newRunId: string): TurnObserver | null {
      const ref = turnOfRun.get(oldRunId);
      const session = ref && sessions.get(ref.sessionId);
      const turn = session?.items.find((t) => t.n === ref!.n);
      if (!ref || !session || !turn) return null;
      turn.runId = newRunId;
      turn.resumedFrom = oldRunId;
      turn.status = 'running';
      delete turn.suspension;
      turnOfRun.delete(oldRunId);
      turnOfRun.set(newRunId, ref);
      touch(session);
      return observerFor(ref.sessionId, ref.n);
    },

    /** Descartar una suspensión de sesión deja el turno `cancelled`. */
    discarded(runId: string): void {
      const ref = turnOfRun.get(runId);
      const session = ref && sessions.get(ref.sessionId);
      const turn = session?.items.find((t) => t.n === ref!.n);
      if (!session || !turn) return;
      turn.status = 'cancelled';
      turn.finishedAt = new Date().toISOString();
      delete turn.suspension;
      touch(session);
    },
  };
}
