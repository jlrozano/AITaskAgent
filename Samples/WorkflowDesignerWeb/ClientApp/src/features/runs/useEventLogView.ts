// Vista del registro de eventos: filtros, ventana de filas visibles, autoscroll con pausa y evento seleccionado.
import { useCallback, useEffect, useLayoutEffect, useMemo, useRef, useState, type UIEvent } from 'react';
import type { RunEventDto } from '../../api/types';
import {
  ALL_LEVELS_FILTER,
  computeWindow,
  eventStepIds,
  filterEvents,
  isAtBottom,
  type EventFilter,
  type EventLevel,
} from './eventFilter';

export const LOG_ROW_HEIGHT = 24;
/** Alto de respaldo cuando el contenedor aún no tiene medida (primer pintado, jsdom). */
const FALLBACK_VIEWPORT = 240;

export function useEventLogView(events: readonly RunEventDto[]) {
  const [filter, setFilter] = useState<EventFilter>(ALL_LEVELS_FILTER);
  const [scrollTop, setScrollTop] = useState(0);
  const [viewportHeight, setViewportHeight] = useState(FALLBACK_VIEWPORT);
  const [follow, setFollow] = useState(true);
  const [selectedSeq, setSelectedSeq] = useState<number | null>(null);
  const container = useRef<HTMLDivElement | null>(null);

  const filtered = useMemo(() => filterEvents(events, filter), [events, filter]);
  const stepIds = useMemo(() => eventStepIds(events), [events]);
  const range = useMemo(
    () => computeWindow({ total: filtered.length, scrollTop, viewportHeight, rowHeight: LOG_ROW_HEIGHT }),
    [filtered.length, scrollTop, viewportHeight],
  );
  const visible = useMemo(() => filtered.slice(range.start, range.end), [filtered, range.start, range.end]);
  const selected = useMemo(() => (selectedSeq === null ? null : (events.find((e) => e.seq === selectedSeq) ?? null)), [events, selectedSeq]);

  useLayoutEffect(() => {
    const el = container.current;
    if (el && el.clientHeight > 0) setViewportHeight(el.clientHeight);
  }, []);

  // Autoscroll: mientras se sigue la cola, cada evento nuevo (o cambio de filtro) lleva el scroll al final.
  useEffect(() => {
    const el = container.current;
    if (!follow || !el) return;
    const top = Math.max(0, range.totalHeight - (el.clientHeight || viewportHeight));
    el.scrollTop = top;
    setScrollTop(top);
  }, [follow, range.totalHeight, viewportHeight]);

  const onScroll = useCallback(
    (event: UIEvent<HTMLDivElement>) => {
      const el = event.currentTarget;
      setScrollTop(el.scrollTop);
      if (el.clientHeight > 0) setViewportHeight(el.clientHeight);
      // Si el usuario sube, se pausa; si vuelve al final, se reanuda.
      setFollow(isAtBottom(el.scrollTop, el.clientHeight || viewportHeight, range.totalHeight));
    },
    [range.totalHeight, viewportHeight],
  );

  const toggleLevel = useCallback((level: EventLevel) => {
    setFilter((current) => {
      const levels = new Set(current.levels);
      if (levels.has(level)) levels.delete(level);
      else levels.add(level);
      return { ...current, levels };
    });
  }, []);

  const setStepFilter = useCallback((stepId: string) => setFilter((c) => ({ ...c, stepId })), []);
  const setTextFilter = useCallback((text: string) => setFilter((c) => ({ ...c, text })), []);
  const resumeFollow = useCallback(() => setFollow(true), []);

  return {
    container,
    filter,
    filtered,
    visible,
    range,
    stepIds,
    follow,
    selected,
    toggleLevel,
    setStepFilter,
    setTextFilter,
    resumeFollow,
    onScroll,
    select: (seq: number | null) => setSelectedSeq((current) => (current === seq ? null : seq)),
  };
}
