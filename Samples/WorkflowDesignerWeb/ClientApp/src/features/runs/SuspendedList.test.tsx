// Lista de ejecuciones suspendidas: entradas sin nombre y no reanudables (contexto perdido).
import { render, screen, waitFor, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { beforeEach, describe, expect, it } from 'vitest';
import { createMockApi } from '../../api/mock';
import { AppProviders } from '../../app/providers';
import { RunPanel } from './RunPanel';

beforeEach(() => window.localStorage.clear());

function renderWithList(list: Awaited<ReturnType<ReturnType<typeof createMockApi>['listSuspended']>>) {
  const real = createMockApi({ latencyMs: 0, eventDelayMs: 0 });
  const api = { ...real, listSuspended: () => Promise.resolve(list) };
  render(
    <AppProviders api={api}>
      <RunPanel initialMode="single" />
    </AppProviders>,
  );
}

describe('SuspendedList: casos del servidor', () => {
  it('«(sin nombre)» si falta el workflow', async () => {
    renderWithList([{ runId: 'r-1', stepId: 'approve', marker: 'm', message: 'Revisa', suspendedAt: '2026-10-17T10:00:00Z' }]);
    const item = (await screen.findByText('(sin nombre)')).closest('li')!;
    expect(within(item).getByRole('button', { name: /Descartar \(sin nombre\) \(r-1\)/ })).toBeInTheDocument();
    expect(within(item).getByRole('button', { name: /Responder a \(sin nombre\)/ })).toBeEnabled();
  });

  it('resumable false: etiqueta, explicación, Reanudar deshabilitado y Descartar disponible', async () => {
    const user = userEvent.setup();
    renderWithList([
      { runId: 'r-2', workflow: 'approval-flow', stepId: 'approve', marker: 'm', message: 'Revisa', suspendedAt: '2026-10-17T10:00:00Z', resumable: false },
      { runId: 'r-3', workflow: 'approval-flow', stepId: 'approve', marker: 'm', message: 'Otra', suspendedAt: '2026-10-17T11:00:00Z', resumable: true },
    ]);
    const lost = (await screen.findAllByText('approval-flow'))[0]!.closest('li')!;
    expect(within(lost).getByText('No reanudable')).toBeInTheDocument();
    expect(within(lost).getByText(/el contexto estaba en memoria y se perdió al reiniciar; configura Storage\.Context como file/i)).toBeInTheDocument();
    const resume = within(lost).getByRole('button', { name: /Responder a approval-flow \(r-2\)/ });
    expect(resume).toBeDisabled();
    await user.click(resume);
    expect(within(lost).queryByLabelText(/Respuesta para r-2/)).not.toBeInTheDocument();
    expect(within(lost).getByRole('button', { name: /Descartar approval-flow \(r-2\)/ })).toBeEnabled();
    const ok = screen.getAllByText('approval-flow')[1]!.closest('li')!;
    expect(within(ok).queryByText('No reanudable')).not.toBeInTheDocument();
    await waitFor(() => expect(within(ok).getByRole('button', { name: /Responder a approval-flow \(r-3\)/ })).toBeEnabled());
  });
});
