// Límites de tiempo de la configuración (sección `Timeouts`): valores por defecto, texto legible y filas del editor. Puro.
import type { StepTypeDto, TimeoutDefaultsDto } from '../../../api/types';
import type { EnvModel } from './types';

/** Los mismos valores que `TimeoutSettings` del servidor, para cuando el catálogo no los da (servidor antiguo). */
export const FALLBACK_TIMEOUT_DEFAULTS: TimeoutDefaultsDto = {
  defaultWorkflowSeconds: 1800,
  defaultStepSeconds: 300,
  maxSeconds: 86400,
  containerTags: ['GroupStep', 'LoopStep', 'ParallelStep', 'SwitchStep'],
};

/** 90 → «1 min 30 s»; 3600 → «1 h»; 45 → «45 s». */
export function formatSeconds(seconds: number): string {
  if (!Number.isFinite(seconds) || seconds < 0) return `${seconds} s`;
  const h = Math.floor(seconds / 3600);
  const m = Math.floor((seconds % 3600) / 60);
  const s = Math.round(seconds % 60);
  const parts = [h > 0 ? `${h} h` : '', m > 0 ? `${m} min` : '', s > 0 || (h === 0 && m === 0) ? `${s} s` : ''].filter(Boolean);
  return parts.join(' ');
}

export interface StepTimeoutRow {
  tag: string;
  /** Contiene otros steps: sin valor propio usa el límite del workflow. */
  container: boolean;
  /** Está registrado en este motor (si no, el límite guardado no se aplica a nada). */
  known: boolean;
  category: StepTypeDto['category'] | 'unknown';
}

const CATEGORY_ORDER: Record<string, number> = { llm: 0, script: 1, csharp: 2, system: 3, other: 4, flow: 5, unknown: 6 };

/**
 * Una fila por tipo de step del catálogo (los de LLM primero, que son los lentos) y una por cada tag guardado que el
 * catálogo no conoce, para poder verlo y quitarlo.
 */
export function stepTimeoutRows(steps: readonly StepTypeDto[], defaults: TimeoutDefaultsDto, model: EnvModel): StepTimeoutRow[] {
  const known = new Set(steps.map((s) => s.tag));
  const rows: StepTimeoutRow[] = steps.map((s) => ({
    tag: s.tag,
    container: defaults.containerTags.includes(s.tag) || s.containers.length > 0,
    known: true,
    category: s.category,
  }));
  for (const tag of Object.keys(model.timeouts.steps)) {
    if (!known.has(tag)) rows.push({ tag, container: false, known: false, category: 'unknown' });
  }
  return rows.sort((a, b) => (CATEGORY_ORDER[a.category] ?? 9) - (CATEGORY_ORDER[b.category] ?? 9) || a.tag.localeCompare(b.tag));
}

/** Lo que vale un tipo de step sin valor propio: el del workflow si contiene steps, el de «step por defecto» si no. */
export function inheritedStepSeconds(row: StepTimeoutRow, model: EnvModel, defaults: TimeoutDefaultsDto): number {
  const workflow = model.timeouts.workflow ?? defaults.defaultWorkflowSeconds;
  return row.container ? workflow : (model.timeouts.step ?? defaults.defaultStepSeconds);
}

/** Límite que se aplicará a un tipo de step con la configuración dada (para el texto de ayuda). */
export function effectiveStepSeconds(row: StepTimeoutRow, model: EnvModel, defaults: TimeoutDefaultsDto): number {
  const own = model.timeouts.steps[row.tag];
  return own !== undefined && Number.isFinite(own) ? own : inheritedStepSeconds(row, model, defaults);
}
