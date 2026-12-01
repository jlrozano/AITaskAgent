import { describe, expect, it } from 'vitest';
import type { RunEventDto } from '../../api/types';
import { buildStepRows, formatCost, formatDuration, formatTokens, runDurationMs } from './runAggregates';

const ev = (seq: number, type: RunEventDto['type'], ts: string, extra: Partial<RunEventDto> = {}): RunEventDto => ({ seq, runId: 'r', ts, type, ...extra });

describe('buildStepRows', () => {
  it('ordena por aparición, cuenta intentos y toma cifras del estado', () => {
    const events = [
      ev(1, 'step.started', '2026-01-01T00:00:00Z', { stepId: 'b' }),
      ev(2, 'step.started', '2026-01-01T00:00:01Z', { stepId: 'a' }),
      ev(3, 'step.started', '2026-01-01T00:00:02Z', { stepId: 'b' }),
    ];
    const rows = buildStepRows(
      { a: { state: 'ok', durationMs: 10, tokens: 5, costUsd: 0.1 }, b: { state: 'failed', error: 'x' }, c: { state: 'idle' } },
      events,
    );
    expect(rows.map((r) => [r.stepId, r.attempts, r.state])).toEqual([
      ['b', 2, 'failed'],
      ['a', 1, 'ok'],
      ['c', 0, 'idle'],
    ]);
    expect(rows[1]).toMatchObject({ durationMs: 10, tokens: 5, costUsd: 0.1 });
    expect(rows[0]!.error).toBe('x');
  });
});

describe('runDurationMs', () => {
  const base = { startedAtMs: null, finishedAtMs: null, nowMs: 5000 };
  it('sin ejecución no hay duración', () => {
    expect(runDurationMs({ ...base, events: [], status: 'idle' })).toBeNull();
  });
  it('usa las marcas del servidor cuando están', () => {
    const events = [ev(1, 'run.started', '2026-01-01T00:00:00.000Z'), ev(2, 'run.completed', '2026-01-01T00:00:02.500Z')];
    expect(runDurationMs({ ...base, events, status: 'completed' })).toBe(2500);
  });
  it('en curso cuenta hasta ahora; sin run.started usa el reloj del navegador', () => {
    expect(runDurationMs({ events: [], startedAtMs: 1000, finishedAtMs: null, nowMs: 4000, status: 'running' })).toBe(3000);
    expect(runDurationMs({ events: [], startedAtMs: 1000, finishedAtMs: 2000, nowMs: 9000, status: 'failed' })).toBe(1000);
  });
});

describe('formatos', () => {
  it('duración, tokens y coste', () => {
    expect(formatDuration(null)).toBe('—');
    expect(formatDuration(450)).toBe('450 ms');
    expect(formatDuration(2500)).toBe('2.5 s');
    expect(formatDuration(125_000)).toBe('2 min 5 s');
    expect(formatTokens(undefined)).toBe('—');
    expect(formatCost(0.5)).toBe('$0.5000');
    expect(formatCost(0.000123)).toBe('$0.000123');
    expect(formatCost(0)).toBe('$0.0000');
  });
});
