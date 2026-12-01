import { describe, expect, it } from 'vitest';
import type { RunEventDto } from '../api/types';
import { MAX_EVENTS, initialRunState, runReducer, type RunAction, type RunState } from './runReducer';

let seq = 0;
const ev = (type: RunEventDto['type'], extra: Partial<RunEventDto> = {}): RunAction => ({
  type: 'event',
  event: { seq: ++seq, runId: 'r1', ts: '2026-10-18T00:00:00Z', type, ...extra },
});
const run = (...actions: RunAction[]) => actions.reduce(runReducer, initialRunState as RunState);
const started = (): RunAction[] => [{ type: 'starting' }, { type: 'started', runId: 'r1' }];

describe('runReducer', () => {
  it('pasa de starting a running y a completed', () => {
    seq = 0;
    expect(run({ type: 'starting' }).status).toBe('starting');
    const state = run(...started(), ev('run.started'), ev('run.completed'));
    expect(state.status).toBe('completed');
    expect(state.runId).toBe('r1');
    expect(state.events).toHaveLength(2);
  });

  it('marca cada step: running → ok/failed con duración y error', () => {
    seq = 0;
    const state = run(
      ...started(),
      ev('step.started', { stepId: 'a' }),
      ev('step.completed', { stepId: 'a', data: { success: true, durationMs: 42 } }),
      ev('step.started', { stepId: 'b' }),
      ev('step.completed', { stepId: 'b', data: { success: false, durationMs: 5, error: 'boom' } }),
      ev('step.started', { stepId: 'c' }),
      ev('run.failed', { message: 'boom' }),
    );
    expect(state.stepStates).toEqual({
      a: { state: 'ok', durationMs: 42, error: undefined },
      b: { state: 'failed', durationMs: 5, error: 'boom' },
      c: { state: 'running', error: undefined },
    });
    expect(state.status).toBe('failed');
    expect(state.error).toBe('boom');
  });

  it('acumula tokens y coste por step y en total', () => {
    seq = 0;
    const state = run(
      ...started(),
      ev('llm.response', { stepId: 'a', data: { promptTokens: 100, completionTokens: 20, costUsd: 0.01 } }),
      ev('llm.response', { stepId: 'a', data: { promptTokens: 50, completionTokens: 10, costUsd: 0.005 } }),
      ev('llm.response', { stepId: 'b', data: { promptTokens: 1, completionTokens: 1 } }),
    );
    expect(state.stepStates.a).toMatchObject({ tokens: 180, costUsd: 0.015 });
    expect(state.stepStates.b).toMatchObject({ tokens: 2, costUsd: 0 });
    expect(state.totals).toEqual({ promptTokens: 151, completionTokens: 31, tokens: 182, costUsd: 0.015 });
  });

  it('ignora eventos repetidos del replay y de otra ejecución', () => {
    seq = 0;
    const first = ev('llm.response', { stepId: 'a', data: { promptTokens: 10, completionTokens: 0 } });
    const state = run(...started(), first, first, ev('run.completed', { runId: 'otra' }));
    expect(state.totals.tokens).toBe(10);
    expect(state.events).toHaveLength(1);
    expect(state.status).toBe('running');
  });

  it('timeout y cancelación', () => {
    seq = 0;
    const state = run(...started(), ev('step.started', { stepId: 'a' }), ev('step.timeout', { stepId: 'a' }), ev('run.cancelled'));
    expect(state.stepStates.a).toMatchObject({ state: 'failed', error: 'Tiempo agotado' });
    expect(state.status).toBe('cancelled');
  });

  it('un fallo al lanzar deja el error; reset vuelve al inicio', () => {
    const failed = run({ type: 'starting' }, { type: 'startFailed', error: 'sin servidor' });
    expect(failed).toMatchObject({ status: 'failed', error: 'sin servidor' });
    expect(runReducer(failed, { type: 'reset' })).toBe(initialRunState);
  });

  it('acota los eventos en memoria sin perder totales', () => {
    seq = 0;
    let state = run(...started());
    for (let i = 0; i < MAX_EVENTS + 5; i++) state = runReducer(state, ev('llm.response', { data: { promptTokens: 1, completionTokens: 0 } }));
    expect(state.events).toHaveLength(MAX_EVENTS);
    expect(state.totals.tokens).toBe(MAX_EVENTS + 5);
    expect(state.events.at(-1)!.seq).toBe(seq);
  });
});
