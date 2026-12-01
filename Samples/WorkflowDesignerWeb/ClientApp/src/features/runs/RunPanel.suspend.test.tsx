// Contexto inicial, suspensión y reanudación en el panel de ejecución, sobre la API simulada.
import { render, screen, waitFor, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { useEffect, type ReactNode } from 'react';
import { beforeEach, describe, expect, it, vi } from 'vitest';
import { ApiError, type WorkflowApi } from '../../api/client';
import { createMockApi, type MockApiOptions } from '../../api/mock';
import { mockPackageId } from '../../api/mockPackages';
import type { StartRunRequest } from '../../api/types';
import { AppProviders } from '../../app/providers';
import { useWorkflow, usePackages } from '../../state';
import { nodeClassName, RunBadge } from '../canvas/nodes/NodeStatus';
import { RunPanel } from './RunPanel';

/** El paquete de las suspensiones sembradas: su configuración decide si el contexto sobrevive a un reinicio. */
const PKG = mockPackageId('approval-flow');

function Setup({ file, children }: { file: string; children: ReactNode }) {
  const { open } = usePackages();
  const { fileName } = useWorkflow();
  useEffect(() => {
    void open(file);
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, []);
  return (
    <>
      <span data-testid="file">{fileName ?? ''}</span>
      {children}
    </>
  );
}

async function renderPanel(file: string, options: MockApiOptions = {}, wrap?: (api: WorkflowApi) => WorkflowApi) {
  const real = createMockApi({ latencyMs: 0, eventDelayMs: 0, ...options });
  const api = wrap ? wrap(real) : real;
  const user = userEvent.setup();
  render(
    <AppProviders api={api}>
      <Setup file={file}>
        <RunPanel initialMode="single" />
      </Setup>
    </AppProviders>,
  );
  await waitFor(() => expect(screen.getByTestId('file')).toHaveTextContent(file));
  return { api, user };
}

const status = () => screen.getByTestId('run-status');
const run = (user: ReturnType<typeof userEvent.setup>) => user.click(screen.getByRole('button', { name: 'Ejecutar' }));
async function paste(user: ReturnType<typeof userEvent.setup>, element: HTMLElement, text: string) {
  await user.click(element);
  await user.paste(text);
}
const waiting = () => screen.getByRole('region', { name: 'Esperando información' });

beforeEach(() => window.localStorage.clear());

describe('Contexto inicial', () => {
  it('es una sección plegable; un metadato inválido bloquea Ejecutar y se avisa', async () => {
    const { user } = await renderPanel('classify-and-route');
    const details = screen.getByText(/^Contexto inicial/).closest('details')!;
    expect(details).not.toHaveAttribute('open');
    await user.click(screen.getByText(/^Contexto inicial/));
    expect(details).toHaveAttribute('open');

    await paste(user, screen.getByLabelText('Metadatos (JSON)'), '[1, 2]');
    expect(screen.getByRole('alert')).toHaveTextContent('deben ser un objeto JSON');
    await run(user);
    expect(status()).toHaveTextContent('idle');
    await user.clear(screen.getByLabelText('Metadatos (JSON)'));
    await paste(user, screen.getByLabelText('Metadatos (JSON)'), '{');
    expect(screen.getByRole('alert')).toHaveTextContent('JSON válido');
  });

  it('envía metadatos y conversationId en startRun, y nada si están vacíos', async () => {
    const requests: StartRunRequest[] = [];
    const { user } = await renderPanel('classify-and-route', {}, (real) => ({
      ...real,
      startRun: (request) => {
        requests.push(request);
        return real.startRun(request);
      },
    }));
    await run(user);
    await waitFor(() => expect(status()).toHaveTextContent('completed'));
    expect(requests[0]).not.toHaveProperty('context');

    await user.click(screen.getByText(/^Contexto inicial/));
    await paste(user, screen.getByLabelText('Metadatos (JSON)'), '{ "usuario": "ana" }');
    await user.type(screen.getByLabelText('conversationId'), 'conv-7');
    await run(user);
    await waitFor(() => expect(requests).toHaveLength(2));
    expect(requests[1]!.context).toEqual({ metadata: { usuario: 'ana' }, conversationId: 'conv-7' });
    await waitFor(() => expect(status()).toHaveTextContent('completed'));
  });
});

describe('suspensión y reanudación', () => {
  it('se suspende en el SuspendStep: muestra mensaje y datos a revisar, y el log lleva run.suspended', async () => {
    const { user } = await renderPanel('approval-flow');
    await run(user);
    await waitFor(() => expect(status()).toHaveTextContent('suspended'));
    const block = waiting();
    expect(within(block).getByText(/Revisa el borrador/)).toBeInTheDocument();
    expect(within(block).getByLabelText('Datos a revisar')).toHaveTextContent('"text": "hola"');
    expect(within(block).getByText('approve')).toBeInTheDocument();
    expect(within(block).queryByRole('alert')).not.toBeInTheDocument();
    expect(screen.getByRole('button', { name: 'Ejecutar' })).toBeEnabled();
    expect(within(screen.getByRole('log', { name: 'Eventos de la ejecución' })).getByText('run.suspended')).toBeInTheDocument();
    // La ejecución actual no se repite en la lista de suspendidas.
    expect(screen.queryByRole('region', { name: 'Ejecuciones suspendidas' })).not.toBeInTheDocument();
  });

  it('una respuesta rechazada vuelve a suspender con el motivo; una válida reanuda, completa y enlaza con la anterior', async () => {
    const { user } = await renderPanel('approval-flow');
    await run(user);
    await waitFor(() => expect(status()).toHaveTextContent('suspended'));

    await user.click(within(waiting()).getByLabelText('Respuesta'));
    await user.paste('sí');
    await user.click(within(waiting()).getByRole('button', { name: 'Reanudar' }));
    await waitFor(() => expect(within(waiting()).getByRole('alert')).toHaveTextContent('Respuesta rechazada'));
    expect(within(waiting()).getByRole('alert')).toHaveTextContent('«approved»');
    expect(screen.getByText('Reanudada de').closest('div')).toHaveTextContent('run-1');

    await paste(user, within(waiting()).getByLabelText('Respuesta'), '{ "approved": true }');
    await user.click(within(waiting()).getByRole('button', { name: 'Reanudar' }));
    await waitFor(() => expect(status()).toHaveTextContent('completed'));
    expect(screen.getByText('Reanudada de').closest('div')).toHaveTextContent('run-2');
    expect(screen.queryByRole('region', { name: 'Esperando información' })).not.toBeInTheDocument();
    const log = screen.getByRole('log', { name: 'Eventos de la ejecución' });
    expect(within(log).getByText('run.resumed')).toBeInTheDocument();
  });

  it('un fallo al reanudar (el servidor responde error) se muestra sin perder la suspensión', async () => {
    const { user } = await renderPanel('approval-flow', {}, (real) => ({
      ...real,
      resumeRun: async () => {
        throw new Error('El contexto se perdió.');
      },
    }));
    await run(user);
    await waitFor(() => expect(status()).toHaveTextContent('suspended'));
    await paste(user, within(waiting()).getByLabelText('Respuesta'), '{ "approved": true }');
    await user.click(within(waiting()).getByRole('button', { name: 'Reanudar' }));
    expect(await within(waiting()).findByText('El contexto se perdió.')).toBeInTheDocument();
    expect(status()).toHaveTextContent('suspended');
  });

  it('pide una respuesta no vacía', async () => {
    const { user } = await renderPanel('approval-flow');
    await run(user);
    await waitFor(() => expect(status()).toHaveTextContent('suspended'));
    await user.click(within(waiting()).getByRole('button', { name: 'Reanudar' }));
    expect(within(waiting()).getByRole('alert')).toHaveTextContent('Escribe una respuesta');
    expect(status()).toHaveTextContent('suspended');
  });
});

describe('Ejecuciones suspendidas', () => {
  const seed = { seedSuspended: [{ workflow: 'approval-flow', stepId: 'approve', runId: 'old-1', suspendedAt: '2026-10-17T18:30:00.000Z' }] };
  const list = () => screen.getByRole('region', { name: 'Ejecuciones suspendidas' });

  it('lista las de una sesión anterior con workflow, step y fecha, y se reanudan con respuesta', async () => {
    const { user } = await renderPanel('classify-and-route', seed);
    const section = await screen.findByRole('region', { name: 'Ejecuciones suspendidas' });
    expect(within(section).getByText('approval-flow')).toBeInTheDocument();
    expect(within(section).getByText('approve')).toBeInTheDocument();
    expect(section).toHaveTextContent(new Date('2026-10-17T18:30:00.000Z').toLocaleString('es-ES'));

    await user.click(within(list()).getByRole('button', { name: /Responder a approval-flow \(old-1\)/ }));
    await paste(user, within(list()).getByLabelText('Respuesta para old-1'), '{ "approved": true }');
    await user.click(within(list()).getByRole('button', { name: 'Reanudar' }));
    await waitFor(() => expect(status()).toHaveTextContent('completed'));
    expect(screen.getByText('Reanudada de').closest('div')).toHaveTextContent('old-1');
    await waitFor(() => expect(screen.queryByRole('region', { name: 'Ejecuciones suspendidas' })).not.toBeInTheDocument());
  });

  it('Descartar llama al servidor (DELETE), la quita de la lista y no la devuelve al recargar', async () => {
    const { api, user } = await renderPanel('classify-and-route', seed);
    const discard = vi.spyOn(api, 'discardSuspended');
    await screen.findByRole('region', { name: 'Ejecuciones suspendidas' });
    await user.click(within(list()).getByRole('button', { name: /Descartar approval-flow \(old-1\)/ }));
    await waitFor(() => expect(screen.queryByRole('region', { name: 'Ejecuciones suspendidas' })).not.toBeInTheDocument());
    expect(discard).toHaveBeenCalledWith('old-1');
    expect(await api.listSuspended()).toEqual([]);
    expect(window.localStorage.getItem('workflowDesigner.discardedSuspended.v1')).toBeNull();
  });

  it('si el servidor rechaza el descarte (409), la entrada se conserva y se muestra el error', async () => {
    const { api, user } = await renderPanel('classify-and-route', seed, (real) => ({
      ...real,
      discardSuspended: async () => {
        throw new ApiError(409, 'La ejecución está en curso.');
      },
    }));
    await screen.findByRole('region', { name: 'Ejecuciones suspendidas' });
    await user.click(within(list()).getByRole('button', { name: /Descartar approval-flow \(old-1\)/ }));
    expect(await within(list()).findByText(/está en curso/)).toBeInTheDocument();
    expect(within(list()).getByText('approval-flow')).toBeInTheDocument();
    expect((await api.listSuspended()).length).toBe(1);
  });

  it('un 409 (contexto perdido) se muestra en la lista y la entrada se conserva', async () => {
    const { api, user } = await renderPanel('classify-and-route', seed);
    await api.openPackage(PKG);
    const env = await api.getConfig(PKG);
    env.Storage = { Context: { Type: 'memory' }, Conversation: { Type: 'memory' } };
    await api.saveConfig(PKG, env);
    await screen.findByRole('region', { name: 'Ejecuciones suspendidas' });
    await user.click(within(list()).getByRole('button', { name: /Responder a approval-flow/ }));
    await paste(user, within(list()).getByLabelText('Respuesta para old-1'), '{ "approved": true }');
    await user.click(within(list()).getByRole('button', { name: 'Reanudar' }));
    expect(await within(list()).findByText(/se perdió al reiniciar/)).toBeInTheDocument();
    expect(status()).toHaveTextContent('idle');
    expect(within(list()).getByText('approval-flow')).toBeInTheDocument();
  });

  it('si el servidor no ofrece la lista, no rompe el panel', async () => {
    const spy = vi.spyOn(console, 'error').mockImplementation(() => undefined);
    await renderPanel('classify-and-route', {}, (real) => ({
      ...real,
      listSuspended: async () => {
        throw new Error('404');
      },
    }));
    expect(await screen.findByText(/No se pudo leer la lista: 404/)).toBeInTheDocument();
    expect(spy).not.toHaveBeenCalled();
    spy.mockRestore();
  });
});

describe('estado «suspendido» en el nodo del lienzo', () => {
  it('tiene su propio estado visual, distinto de running', () => {
    const data = { category: 'flow', issues: [], dropTarget: false };
    expect(nodeClassName('canvas-node', { ...data, run: { state: 'suspended' } }, false)).toContain('canvas-state--suspended');
    expect(nodeClassName('canvas-node', { ...data, run: { state: 'suspended' } }, false)).not.toContain('canvas-state--running');
    const { container } = render(<RunBadge run={{ state: 'suspended', durationMs: 120 }} />);
    expect(container.querySelector('.canvas-run--suspended')).toHaveTextContent('suspendido');
  });
});
