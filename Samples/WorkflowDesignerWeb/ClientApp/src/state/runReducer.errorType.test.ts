// El tipo del error (`errorType`) llega en step.completed, step.timeout y run.failed y se guarda junto al mensaje.
import { describe, expect, it } from 'vitest';
import type { RunEventDto } from '../api/types';
import { initialRunState, runReducer, type RunAction, type RunState } from './runReducer';

let seq = 0;
const ev = (type: RunEventDto['type'], extra: Partial<RunEventDto> = {}): RunAction => ({
  type: 'event',
  event: { seq: ++seq, runId: 'r1', ts: '2026-10-18T00:00:00Z', type, ...extra },
});
const run = (...actions: RunAction[]) => actions.reduce(runReducer, initialRunState as RunState);
const started = (): RunAction[] => [{ type: 'starting' }, { type: 'started', runId: 'r1' }];

describe('runReducer: tipo de error', () => {
  it('step.completed fallido guarda el tipo y un reintento lo borra', () => {
    seq = 0;
    const failed = run(
      ...started(),
      ev('step.started', { stepId: 'outliner' }),
      ev('step.completed', { stepId: 'outliner', data: { success: false, durationMs: 60036, error: 'Step outliner exceeded its limit of 60 s', errorType: 'Timeout' } }),
    );
    expect(failed.stepStates.outliner).toMatchObject({ state: 'failed', error: 'Step outliner exceeded its limit of 60 s', errorType: 'Timeout' });
    const retried = runReducer(failed, ev('step.started', { stepId: 'outliner' }));
    expect(retried.stepStates.outliner?.errorType).toBeUndefined();
  });

  it('un step correcto no lleva tipo y un servidor que no lo manda no rompe nada', () => {
    seq = 0;
    const state = run(
      ...started(),
      ev('step.completed', { stepId: 'a', data: { success: true, durationMs: 1, errorType: 'Ignored' } }),
      ev('step.completed', { stepId: 'b', data: { success: false, error: 'boom' } }),
    );
    expect(state.stepStates.a?.errorType).toBeUndefined();
    expect(state.stepStates.b).toMatchObject({ state: 'failed', error: 'boom' });
    expect(state.stepStates.b?.errorType).toBeUndefined();
  });

  it('step.timeout es de tipo Timeout aunque el evento no lo diga', () => {
    seq = 0;
    expect(run(...started(), ev('step.timeout', { stepId: 'a', message: 'a: exceeded its limit of 1 s' })).stepStates.a).toMatchObject({
      state: 'failed',
      errorType: 'Timeout',
    });
    expect(run(...started(), ev('step.timeout', { stepId: 'a', data: { errorType: 'Timeout' } })).stepStates.a?.errorType).toBe('Timeout');
  });

  it('run.failed guarda el tipo de la ejecución y empezar otra lo borra', () => {
    seq = 0;
    const failed = run(...started(), ev('run.failed', { message: 'The workflow exceeded its limit of 1800 s', data: { errorType: 'WorkflowTimeout' } }));
    expect(failed).toMatchObject({ status: 'failed', error: 'The workflow exceeded its limit of 1800 s', errorType: 'WorkflowTimeout' });
    expect(runReducer(failed, { type: 'starting' }).errorType).toBeNull();
    expect(run(...started(), ev('run.failed', { message: 'x' })).errorType).toBeNull();
  });
});
