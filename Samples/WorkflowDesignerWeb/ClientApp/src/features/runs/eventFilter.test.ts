import { describe, expect, it } from 'vitest';
import type { RunEventDto } from '../../api/types';
import { ALL_LEVELS_FILTER, computeWindow, eventStepIds, filterEvents, isAtBottom } from './eventFilter';

function many(n: number): RunEventDto[] {
  return Array.from({ length: n }, (_, i) => ({
    seq: i + 1,
    runId: 'r',
    ts: '2026-01-01T00:00:00Z',
    type: 'log' as const,
    stepId: `s${i % 5}`,
    level: i % 100 === 0 ? ('error' as const) : i % 10 === 0 ? ('warning' as const) : undefined,
    message: `mensaje ${i}`,
  }));
}

describe('filterEvents', () => {
  const events = many(1000);
  it('sin filtros devuelve la misma lista', () => {
    expect(filterEvents(events, ALL_LEVELS_FILTER)).toBe(events);
  });
  it('filtra por nivel (sin nivel cuenta como info)', () => {
    const onlyErrors = filterEvents(events, { ...ALL_LEVELS_FILTER, levels: new Set(['error']) });
    expect(onlyErrors).toHaveLength(10);
    const noInfo = filterEvents(events, { ...ALL_LEVELS_FILTER, levels: new Set(['warning', 'error']) });
    expect(noInfo).toHaveLength(100);
  });
  it('filtra por step y por texto, combinados', () => {
    expect(filterEvents(events, { ...ALL_LEVELS_FILTER, stepId: 's3' })).toHaveLength(200);
    expect(filterEvents(events, { ...ALL_LEVELS_FILTER, text: ' MENSAJE 999 ' }).map((e) => e.seq)).toEqual([1000]);
    expect(filterEvents(events, { levels: new Set(['error']), stepId: 's0', text: 'mensaje 100' }).map((e) => e.seq)).toEqual([101]);
  });
  it('lista los steps por orden de aparición', () => {
    expect(eventStepIds(events)).toEqual(['s0', 's1', 's2', 's3', 's4']);
  });
  it('aguanta 50.000 eventos', () => {
    const big = many(50_000);
    const t0 = performance.now();
    expect(filterEvents(big, { ...ALL_LEVELS_FILTER, levels: new Set(['error']) })).toHaveLength(500);
    expect(performance.now() - t0).toBeLessThan(500);
  });
});

describe('computeWindow', () => {
  it('pinta solo las filas visibles más el margen, con cualquier total', () => {
    const w = computeWindow({ total: 50_000, scrollTop: 24_000, viewportHeight: 240, rowHeight: 24, overscan: 5 });
    expect(w.start).toBe(995);
    expect(w.end).toBe(1015);
    expect(w.totalHeight).toBe(1_200_000);
    expect(w.offsetTop).toBe(995 * 24);
  });
  it('se acota al principio, al final y con listas cortas', () => {
    expect(computeWindow({ total: 100, scrollTop: 0, viewportHeight: 240, rowHeight: 24, overscan: 5 })).toMatchObject({ start: 0, end: 15 });
    expect(computeWindow({ total: 100, scrollTop: 99_999, viewportHeight: 240, rowHeight: 24 })).toMatchObject({ end: 100 });
    expect(computeWindow({ total: 0, scrollTop: 0, viewportHeight: 240, rowHeight: 24 })).toMatchObject({ start: 0, end: 0, totalHeight: 0 });
  });
});

describe('isAtBottom', () => {
  it('con tolerancia', () => {
    expect(isAtBottom(760, 240, 1000)).toBe(true);
    expect(isAtBottom(753, 240, 1000)).toBe(true);
    expect(isAtBottom(700, 240, 1000)).toBe(false);
  });
});
