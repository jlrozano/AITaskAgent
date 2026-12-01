import { describe, expect, it } from 'vitest';
import type { RunEventDto } from '../api/types';
import { initialRunState, isRunActive, runReducer, type RunAction, type RunState } from './runReducer';

let seq = 0;
const ev = (type: RunEventDto['type'], extra: Partial<RunEventDto> = {}): RunAction => ({
  type: 'event',
  event: { seq: ++seq, runId: 'r1', ts: '2026-10-18T00:00:00Z', type, ...extra },
});
const run = (...actions: RunAction[]) => actions.reduce(runReducer, initialRunState as RunState);
const begin = (): RunAction[] => [{ type: 'starting' }, { type: 'started', runId: 'r1' }];

describe('runReducer: suspensión', () => {
  it('run.suspended deja la ejecución suspendida, con lo que espera, y sus steps en «suspended» (no en «running»)', () => {
    seq = 0;
    const state = run(
      ...begin(),
      ev('run.started'),
      ev('step.started', { stepId: 'a' }),
      ev('step.completed', { stepId: 'a', data: { success: true } }),
      ev('step.started', { stepId: 'group' }),
      ev('step.started', { stepId: 'ask' }),
      ev('run.suspended', {
        stepId: 'ask',
        stepPath: 'group/ask',
        data: { stepId: 'ask', stepPath: 'group/ask', marker: 'm1', message: '¿Apruebas?', dataToReview: { total: 3 } },
      }),
    );
    expect(state.status).toBe('suspended');
    expect(isRunActive(state.status)).toBe(false);
    expect(state.suspension).toEqual({ stepId: 'ask', stepPath: 'group/ask', marker: 'm1', message: '¿Apruebas?', dataToReview: { total: 3 } });
    expect(state.stepStates.ask!.state).toBe('suspended');
    expect(state.stepStates.group!.state).toBe('suspended');
    expect(state.stepStates.a!.state).toBe('ok');
  });

  it('un rechazo conserva rejectionReason', () => {
    seq = 0;
    const state = run(...begin(), ev('run.suspended', { stepId: 's', data: { stepId: 's', message: 'otra vez', rejectionReason: 'falta «approved»' } }));
    expect(state.suspension).toMatchObject({ stepId: 's', rejectionReason: 'falta «approved»' });
  });

  it('run.resumed y la acción starting guardan de qué ejecución viene', () => {
    seq = 0;
    expect(run({ type: 'starting', resumedFrom: 'r0' }).resumedFrom).toBe('r0');
    const state = run({ type: 'starting', resumedFrom: 'r0' }, { type: 'started', runId: 'r1' }, ev('run.resumed', { data: { resumedFrom: 'r0' } }));
    expect(state.resumedFrom).toBe('r0');
    expect(run({ type: 'starting' }).resumedFrom).toBeNull();
  });

  it('una ejecución nueva borra la suspensión anterior', () => {
    seq = 0;
    const suspended = run(...begin(), ev('run.suspended', { stepId: 's', data: { stepId: 's', message: 'x' } }));
    expect(runReducer(suspended, { type: 'starting' }).suspension).toBeNull();
  });
});
