// Lógica pura de las sesiones (§11): schema de una sola propiedad de texto, texto del mensaje, bloques de código de
// una respuesta, línea de metadatos y última sesión recordada por workflow. Sin React.
import type { JsonSchema, JsonValue, SessionSummaryDto, TurnDto } from '../../../api/types';
import { formatCost, formatDuration, formatTokens } from '../runAggregates';

const isObject = (value: unknown): value is Record<string, JsonValue> => typeof value === 'object' && value !== null && !Array.isArray(value);

/** Nombre de la propiedad si el schema es un objeto con UNA sola propiedad, de texto y obligatoria; si no, null. */
export function singleTextProperty(schema: JsonSchema | null | undefined): string | null {
  if (!schema?.properties) return null;
  const names = Object.keys(schema.properties);
  if (names.length !== 1) return null;
  const name = names[0]!;
  const type = schema.properties[name]!.type;
  const isText = type === 'string' || (Array.isArray(type) && type.length === 1 && type[0] === 'string');
  return isText && (schema.required ?? []).includes(name) ? name : null;
}

/** Lo que se muestra como mensaje del usuario: el texto de la propiedad única o el JSON compacto. */
export function userMessageText(input: JsonValue, textProperty: string | null): string {
  if (typeof input === 'string') return input;
  if (textProperty && isObject(input) && typeof input[textProperty] === 'string') return input[textProperty] as string;
  return JSON.stringify(input);
}

export type AnswerBlock = { kind: 'text'; text: string } | { kind: 'code'; text: string; lang: string };

/** Parte un texto en párrafos y bloques de código entre ``` (un bloque sin cerrar llega hasta el final). */
export function splitAnswerBlocks(text: string): AnswerBlock[] {
  const blocks: AnswerBlock[] = [];
  const lines = text.split('\n');
  let current: string[] = [];
  let code: { lang: string; lines: string[] } | null = null;
  const flush = () => {
    const joined = current.join('\n').replace(/^\n+|\n+$/g, '');
    if (joined !== '') blocks.push({ kind: 'text', text: joined });
    current = [];
  };
  for (const line of lines) {
    const fence = /^\s*```\s*([\w+#.-]*)\s*$/.exec(line);
    if (fence && code === null) {
      flush();
      code = { lang: fence[1] ?? '', lines: [] };
    } else if (fence && code !== null) {
      blocks.push({ kind: 'code', text: code.lines.join('\n'), lang: code.lang });
      code = null;
    } else if (code) code.lines.push(line);
    else current.push(line);
  }
  if (code) blocks.push({ kind: 'code', text: code.lines.join('\n'), lang: code.lang });
  else flush();
  return blocks;
}

/** Duración, tokens y coste del turno, ya formateados (solo lo que se conoce). */
export function turnMeta(turn: TurnDto): string[] {
  const parts: string[] = [];
  if (turn.durationMs !== undefined) parts.push(formatDuration(turn.durationMs));
  const tokens = (turn.promptTokens ?? 0) + (turn.completionTokens ?? 0);
  if (turn.promptTokens !== undefined || turn.completionTokens !== undefined) parts.push(`${formatTokens(tokens)} tokens`);
  if (turn.costUsd !== undefined) parts.push(formatCost(turn.costUsd));
  if (turn.outputTruncated) parts.push('respuesta recortada');
  if (turn.inputTruncated) parts.push('mensaje recortado');
  return parts;
}

/** Un turno que bloquea el envío de otro: en curso o suspendido. */
export const isOpenTurn = (turn: TurnDto | undefined): boolean => turn?.status === 'running' || turn?.status === 'suspended';

export function formatSessionDate(iso: string): string {
  const date = new Date(iso);
  return Number.isNaN(date.getTime()) ? iso : date.toLocaleString('es-ES', { dateStyle: 'short', timeStyle: 'short' });
}

export function sessionOptionLabel(session: SessionSummaryDto): string {
  return `${session.title} · ${formatSessionDate(session.updatedAt)} · ${session.turns} ${session.turns === 1 ? 'turno' : 'turnos'}`;
}

const KEY_PREFIX = 'workflowDesigner.lastSession.';

export function loadLastSession(workflow: string | null): string | null {
  if (!workflow) return null;
  try {
    return window.localStorage.getItem(KEY_PREFIX + workflow);
  } catch {
    return null;
  }
}

export function saveLastSession(workflow: string | null, id: string | null): void {
  if (!workflow) return;
  try {
    if (id === null) window.localStorage.removeItem(KEY_PREFIX + workflow);
    else window.localStorage.setItem(KEY_PREFIX + workflow, id);
  } catch {
    // Almacenamiento bloqueado: la última sesión simplemente no se recuerda.
  }
}
