// Filtrado y ventana del registro de eventos. Puro: se prueba con decenas de miles de eventos sin React.
import type { RunEventDto } from '../../api/types';

export type EventLevel = 'info' | 'warning' | 'error';
export const EVENT_LEVELS: readonly EventLevel[] = ['info', 'warning', 'error'];

export interface EventFilter {
  levels: ReadonlySet<EventLevel>;
  /** '' = todos los steps. */
  stepId: string;
  /** Texto libre (tipo, mensaje o step); vacío = sin filtro. */
  text: string;
}

export const ALL_LEVELS_FILTER: EventFilter = { levels: new Set(EVENT_LEVELS), stepId: '', text: '' };

export function eventLevel(event: RunEventDto): EventLevel {
  return event.level ?? 'info';
}

/**
 * El texto de un evento en el registro: su mensaje y, en un `step.progress` con `data.current` (y `data.total`), el avance («Procesando · 40/100»).
 * Un progreso sin mensaje ni avance cae en el texto vacío.
 */
export function eventMessage(event: RunEventDto): string {
  const message = event.message ?? '';
  if (event.type !== 'step.progress') return message;
  const current = event.data?.current;
  const total = event.data?.total;
  if (typeof current !== 'number') return message;
  const done = typeof total === 'number' ? `${current}/${total}` : `${current}`;
  return message === '' ? done : `${message} · ${done}`;
}

export function filterEvents(events: readonly RunEventDto[], filter: EventFilter): readonly RunEventDto[] {
  const text = filter.text.trim().toLowerCase();
  const passthrough = filter.levels.size === EVENT_LEVELS.length && filter.stepId === '' && text === '';
  if (passthrough) return events;
  return events.filter((event) => {
    if (!filter.levels.has(eventLevel(event))) return false;
    if (filter.stepId !== '' && event.stepId !== filter.stepId) return false;
    if (text === '') return true;
    return `${event.type} ${event.stepId ?? ''} ${eventMessage(event)}`.toLowerCase().includes(text);
  });
}

/** Ids de step que aparecen en los eventos, en orden de aparición (para el selector de filtro). */
export function eventStepIds(events: readonly RunEventDto[]): string[] {
  const seen = new Set<string>();
  for (const event of events) if (event.stepId) seen.add(event.stepId);
  return [...seen];
}

export interface WindowInput {
  total: number;
  scrollTop: number;
  viewportHeight: number;
  rowHeight: number;
  overscan?: number;
}

export interface WindowRange {
  start: number;
  /** Exclusivo. */
  end: number;
  /** Alto total de la lista, para el espaciador. */
  totalHeight: number;
  offsetTop: number;
}

/** Filas a pintar para un desplazamiento dado (altura fija por fila): coste constante con cualquier `total`. */
export function computeWindow({ total, scrollTop, viewportHeight, rowHeight, overscan = 6 }: WindowInput): WindowRange {
  const totalHeight = total * rowHeight;
  const first = Math.floor(Math.max(0, scrollTop) / rowHeight);
  const visible = Math.ceil(viewportHeight / rowHeight);
  const start = Math.max(0, Math.min(total, first - overscan));
  const end = Math.max(start, Math.min(total, first + visible + overscan));
  return { start, end, totalHeight, offsetTop: start * rowHeight };
}

/** ¿Está el desplazamiento «al final» (con tolerancia)? Decide si el autoscroll sigue activo. */
export function isAtBottom(scrollTop: number, viewportHeight: number, totalHeight: number, tolerance = 8): boolean {
  return totalHeight - (scrollTop + viewportHeight) <= tolerance;
}
