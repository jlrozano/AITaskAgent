// Sesiones en el panel de ejecución (pestaña Resultado = transcript), sobre la API simulada.
import { fireEvent, render, screen, waitFor, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { useEffect, type ReactNode } from 'react';
import { beforeEach, describe, expect, it } from 'vitest';
import type { WorkflowApi } from '../../../api/client';
import { createMockApi, type MockApiOptions } from '../../../api/mock';
import { mockPackageId } from '../../../api/mockPackages';
import { AppProviders } from '../../../app/providers';
import { useWorkflow, usePackages } from '../../../state';
import { RunPanel } from '../RunPanel';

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

function mount(api: WorkflowApi, file: string) {
  return render(
    <AppProviders api={api}>
      <Setup file={file}>
        <RunPanel />
      </Setup>
    </AppProviders>,
  );
}

async function renderPanel(file = 'support-chat', options: MockApiOptions = {}, wrap?: (api: WorkflowApi) => WorkflowApi) {
  const real = createMockApi({ latencyMs: 0, eventDelayMs: 0, ...options });
  const api = wrap ? wrap(real) : real;
  const user = userEvent.setup();
  const view = mount(api, file);
  await waitFor(() => expect(screen.getByTestId('file')).toHaveTextContent(file));
  return { api, real, user, view };
}

const box = () => screen.findByLabelText(/Mensaje \(message\)/);
const status = () => screen.getByTestId('run-status');

async function say(user: ReturnType<typeof userEvent.setup>, text: string) {
  const field = await box();
  await waitFor(() => expect(field).toBeEnabled());
  await user.click(field);
  await user.paste(text);
  await user.keyboard('{Enter}');
}

beforeEach(() => window.localStorage.clear());

describe('modo sesión', () => {
  it('es el modo por defecto, con la pestaña Resultado y el cuadro de texto de una sola propiedad', async () => {
    await renderPanel();
    expect(screen.getByRole('radio', { name: 'Sesión' })).toBeChecked();
    expect(screen.getByRole('tab', { name: 'Resultado' })).toHaveAttribute('aria-selected', 'true');
    expect(await box()).toBeEnabled();
    expect(screen.getByText(/Aún no hay mensajes/)).toBeInTheDocument();
    expect(screen.queryByLabelText(/Entrada de la ejecución/)).not.toBeInTheDocument();
  });

  it('una sesión nueva se crea con el primer envío; varios turnos acumulan la conversación y la memoria pasa de uno a otro', async () => {
    const { user, real } = await renderPanel();
    await say(user, 'me llamo Ana');
    const turns = screen.getByRole('list');
    expect(await within(turns).findByText('Turno 1: «me llamo Ana».')).toBeInTheDocument();
    expect(within(turns).getByText('me llamo Ana', { selector: 'p.runs-turn__text' })).toBeInTheDocument();
    await waitFor(() => expect(screen.getByRole('group', { name: 'Sesión' })).toHaveTextContent('me llamo Ana'));
    expect((await box()) as HTMLTextAreaElement).toHaveValue('');

    await say(user, '¿cómo me llamo?');
    expect(await within(turns).findByText(/Recuerdo que en el turno anterior dijiste «me llamo Ana»/)).toBeInTheDocument();
    expect(within(turns).getAllByRole('listitem', { name: /^Turno \d$/ })).toHaveLength(2);
    expect(await screen.findByText(/Turno 2 · .*tokens/)).toBeInTheDocument();
    const [summary] = await real.listSessions(mockPackageId('support-chat'));
    expect(summary).toMatchObject({ turns: 2 });
    // Anuncio accesible del estado del turno.
    expect(screen.getByText('Turno 2 completado')).toHaveAttribute('aria-live', 'polite');
  });

  it('Mayús+Intro añade una línea y no envía; Intro envía y no se envía un texto vacío', async () => {
    const { user, real } = await renderPanel();
    const field = (await box()) as HTMLTextAreaElement;
    await user.click(field);
    await user.keyboard('{Enter}');
    await user.keyboard('a{Shift>}{Enter}{/Shift}b');
    expect(field.value).toBe('a\nb');
    expect(await real.listSessions(mockPackageId('support-chat'))).toHaveLength(0);
    await user.keyboard('{Enter}');
    expect(await screen.findByText(/Turno 1: «a b»/)).toBeInTheDocument();
  });

  it('no envía mientras se compone con un IME (isComposing)', async () => {
    const { real } = await renderPanel();
    const field = await box();
    fireEvent.change(field, { target: { value: 'にほん' } });
    fireEvent.keyDown(field, { key: 'Enter', isComposing: true, keyCode: 229 });
    expect(await real.listSessions(mockPackageId('support-chat'))).toHaveLength(0);
    fireEvent.keyDown(field, { key: 'Enter' });
    await screen.findByText(/Turno 1: «にほん»/);
  });

  it('el cuadro queda deshabilitado mientras corre el turno y muestra progreso con «Detener»; el foco vuelve al terminar', async () => {
    const { user } = await renderPanel('support-chat', { eventDelayMs: 25 });
    await say(user, 'hola');
    const field = (await box()) as HTMLTextAreaElement;
    await waitFor(() => expect(field).toBeDisabled());
    expect(await screen.findByRole('button', { name: 'Detener' })).toBeInTheDocument();
    expect(screen.getByText(/Procesando/)).toBeInTheDocument();
    await waitFor(() => expect(field).toBeEnabled(), { timeout: 3000 });
    expect(await screen.findByText('Turno 1: «hola».')).toBeInTheDocument();
    await waitFor(() => expect(field).toHaveFocus());
  });

  it('el lienzo y la pestaña Eventos siguen el turno en curso (attach) y «ver eventos» enfoca Eventos', async () => {
    const { user } = await renderPanel();
    await say(user, 'hola');
    await screen.findByText('Turno 1: «hola».');
    await waitFor(() => expect(status()).toHaveTextContent('completed'));
    await user.click(screen.getByRole('button', { name: 'Ver eventos del turno 1' }));
    expect(screen.getByRole('tab', { name: 'Eventos' })).toHaveAttribute('aria-selected', 'true');
    expect(await screen.findAllByText(/run\.completed/)).not.toHaveLength(0);
  });

  it('un turno que falla muestra su mensaje y la sesión sigue aceptando mensajes', async () => {
    const { user } = await renderPanel('support-chat', { failStepId: 'reply' });
    await say(user, 'rompe');
    expect(await screen.findByRole('alert')).toHaveTextContent('Fallo simulado en «reply»');
    await waitFor(() => expect(screen.getByLabelText(/Mensaje \(message\)/)).toBeEnabled());
  });

  it('cancelar con «Detener» deja el turno cancelado', async () => {
    const { user } = await renderPanel('support-chat', { eventDelayMs: 60 });
    await say(user, 'largo');
    await user.click(await screen.findByRole('button', { name: 'Detener' }));
    expect(await screen.findByText('Turno cancelado.')).toBeInTheDocument();
    await waitFor(() => expect(screen.getByLabelText(/Mensaje \(message\)/)).toBeEnabled());
  });

  it('un error del servidor al enviar (409) se muestra sin perder el texto', async () => {
    const { user } = await renderPanel('support-chat', {}, (api) => ({
      ...api,
      startTurn: () => Promise.reject(Object.assign(new Error('Hay un turno en curso.'), { status: 409 })),
    }));
    await say(user, 'hola');
    expect(await screen.findByRole('alert')).toHaveTextContent('Hay un turno en curso.');
    expect(screen.getByLabelText(/Mensaje \(message\)/)).toHaveValue('hola');
  });
});

describe('modo sesión: suspensión', () => {
  const JSON_BOX = /Mensaje \(JSON\)/;

  it('un turno suspendido pregunta inline, bloquea el cuadro; una respuesta rechazada vuelve a preguntar y una válida completa', async () => {
    const { user } = await renderPanel('approval-flow');
    const field = await screen.findByLabelText(JSON_BOX);
    await user.click(screen.getByRole('button', { name: 'Enviar' }));
    const ask = await screen.findByRole('region', { name: 'Turno 1 esperando información' });
    expect(ask).toHaveTextContent('Revisa el borrador y responde');
    expect(within(ask).getByLabelText('Datos a revisar')).toHaveTextContent('"text"');
    expect(field).toBeDisabled();

    await user.click(within(ask).getByLabelText('Respuesta al turno 1'));
    await user.paste('sí');
    await user.click(within(ask).getByRole('button', { name: 'Reanudar' }));
    const again = await screen.findByRole('region', { name: 'Turno 1 esperando información' });
    expect(await within(again).findByRole('alert')).toHaveTextContent(/Respuesta rechazada: .*«approved»/);

    await user.click(within(again).getByLabelText('Respuesta al turno 1'));
    await user.paste('{ "approved": true }');
    await user.click(within(again).getByRole('button', { name: 'Reanudar' }));
    expect(await screen.findByText(/Turno 1: «/)).toBeInTheDocument();
    expect(screen.queryByRole('region', { name: /esperando información/ })).not.toBeInTheDocument();
    await waitFor(() => expect(screen.getByLabelText(JSON_BOX)).toBeEnabled());
  });

  it('Descartar deja el turno cancelado y libera el cuadro', async () => {
    const { user, real } = await renderPanel('approval-flow');
    await screen.findByLabelText(JSON_BOX);
    await user.click(screen.getByRole('button', { name: 'Enviar' }));
    const ask = await screen.findByRole('region', { name: 'Turno 1 esperando información' });
    await user.click(within(ask).getByRole('button', { name: 'Descartar' }));
    expect(await screen.findByText('Turno cancelado.')).toBeInTheDocument();
    expect(await real.listSuspended()).toEqual([]);
    await waitFor(() => expect(screen.getByLabelText(JSON_BOX)).toBeEnabled());
  });

  it('el editor JSON valida contra el schema y no envía una entrada inválida', async () => {
    const { user } = await renderPanel('approval-flow');
    const field = await screen.findByLabelText(JSON_BOX);
    await user.clear(field);
    await user.click(field);
    await user.paste('{ no es json');
    expect(await screen.findByText(/no es JSON válido/)).toBeInTheDocument();
    expect(screen.getByRole('button', { name: 'Enviar' })).toBeDisabled();
  });

  it('al abrir el workflow recupera la sesión recordada y se engancha al turno suspendido', async () => {
    const real = createMockApi({ latencyMs: 0, eventDelayMs: 0 });
    const session = await real.createSession({ package: mockPackageId('approval-flow') });
    const { runId } = await real.startTurn(session.id, { text: 'previo' });
    await real.subscribeRun(runId, { signal: new AbortController().signal, onEvent: () => undefined });
    window.localStorage.setItem(`workflowDesigner.lastSession.${mockPackageId('approval-flow')}`, session.id);
    mount(real, 'approval-flow');
    expect(await screen.findByRole('region', { name: 'Turno 1 esperando información' })).toBeInTheDocument();
    await waitFor(() => expect(status()).toHaveTextContent('suspended'));
  });
});

describe('modo sesión: turno suspendido sin eventos (tras reiniciar el servidor)', () => {
  it('si el servidor ya no conoce el run (404 del SSE) el turno suspendido se puede reanudar', async () => {
    const real = createMockApi({ latencyMs: 0, eventDelayMs: 0 });
    const session = await real.createSession({ package: mockPackageId('approval-flow') });
    const { runId } = await real.startTurn(session.id, { text: 'previo' });
    await real.subscribeRun(runId, { signal: new AbortController().signal, onEvent: () => undefined });
    window.localStorage.setItem(`workflowDesigner.lastSession.${mockPackageId('approval-flow')}`, session.id);
    const restarted: WorkflowApi = {
      ...real,
      subscribeRun: async (_id, subscription) => {
        subscription.onStatus?.('failed');
      },
    };
    const user = userEvent.setup();
    mount(restarted, 'approval-flow');
    const ask = await screen.findByRole('region', { name: 'Turno 1 esperando información' });
    await waitFor(() => expect(status()).not.toHaveTextContent('running'));
    await user.click(within(ask).getByLabelText('Respuesta al turno 1'));
    await user.paste('{ "approved": true }');
    await user.click(within(ask).getByRole('button', { name: 'Reanudar' }));
    await waitFor(() => expect(screen.queryByRole('region', { name: /esperando información/ })).not.toBeInTheDocument());
    expect(screen.queryByText(/Ya hay una ejecución en curso/)).not.toBeInTheDocument();
  });
});

describe('modo sesión: varias sesiones', () => {
  it('cambia de sesión con el selector, recuerda la última por workflow y «Nueva sesión» vacía el transcript', async () => {
    const { user, real, view } = await renderPanel();
    await say(user, 'primera conversación');
    await screen.findByText('Turno 1: «primera conversación».');
    await user.click(screen.getByRole('button', { name: 'Nueva sesión' }));
    expect(screen.getByText(/Aún no hay mensajes/)).toBeInTheDocument();
    await say(user, 'segunda conversación');
    await screen.findByText('Turno 1: «segunda conversación».');

    const list = await real.listSessions(mockPackageId('support-chat'));
    expect(list.map((s) => s.title)).toEqual(['segunda conversación', 'primera conversación']);
    expect(window.localStorage.getItem(`workflowDesigner.lastSession.${mockPackageId('support-chat')}`)).toBe(list[0]!.id);

    const picker = screen.getByRole('combobox', { name: 'Sesiones de este workflow' });
    expect(within(picker).getAllByRole('option').map((o) => o.textContent)).toEqual([
      'Elegir sesión…',
      expect.stringMatching(/^segunda conversación · .* · 1 turno$/),
      expect.stringMatching(/^primera conversación · .* · 1 turno$/),
    ]);
    await user.selectOptions(picker, list[1]!.id);
    expect(await screen.findByText('Turno 1: «primera conversación».')).toBeInTheDocument();
    expect(screen.queryByText('Turno 1: «segunda conversación».')).not.toBeInTheDocument();
    expect(window.localStorage.getItem(`workflowDesigner.lastSession.${mockPackageId('support-chat')}`)).toBe(list[1]!.id);

    // Al montar de nuevo, vuelve a la última usada.
    view.unmount();
    mount(real, 'support-chat');
    expect(await screen.findByText('Turno 1: «primera conversación».')).toBeInTheDocument();
  });

  it('borrar pide confirmación y pregunta si se borra también la conversación', async () => {
    const calls: unknown[] = [];
    const { user, real } = await renderPanel('support-chat', {}, (api) => ({
      ...api,
      deleteSession: (id, options) => {
        calls.push(options);
        return api.deleteSession(id, options);
      },
    }));
    await say(user, 'a borrar');
    await screen.findByText('Turno 1: «a borrar».');

    await user.click(screen.getByRole('button', { name: 'Borrar sesión' }));
    const dialog = await screen.findByRole('dialog');
    expect(dialog).toHaveTextContent('también la conversación guardada');
    await user.click(within(dialog).getByRole('button', { name: 'Cancelar' }));
    expect(await real.listSessions(mockPackageId('support-chat'))).toHaveLength(1);

    await user.click(screen.getByRole('button', { name: 'Borrar sesión' }));
    await user.click(within(await screen.findByRole('dialog')).getByRole('button', { name: 'Borrar historial y conversación' }));
    await waitFor(() => expect(screen.getByText(/Aún no hay mensajes/)).toBeInTheDocument());
    expect(calls).toEqual([{ conversation: true }]);
    expect(await real.listSessions(mockPackageId('support-chat'))).toEqual([]);
    expect(window.localStorage.getItem(`workflowDesigner.lastSession.${mockPackageId('support-chat')}`)).toBeNull();
  });

  it('«Borrar solo el historial» no pide borrar la conversación', async () => {
    const calls: unknown[] = [];
    const { user } = await renderPanel('support-chat', {}, (api) => ({
      ...api,
      deleteSession: (id, options) => {
        calls.push(options);
        return api.deleteSession(id, options);
      },
    }));
    await say(user, 'x');
    await screen.findByText('Turno 1: «x».');
    await user.click(screen.getByRole('button', { name: 'Borrar sesión' }));
    await user.click(within(await screen.findByRole('dialog')).getByRole('button', { name: 'Borrar solo el historial' }));
    await waitFor(() => expect(calls).toEqual([{ conversation: false }]));
  });
});

describe('autoscroll', () => {
  it('con el usuario más arriba se pausa y aparece «Ir al final», que lo retoma', async () => {
    const { user } = await renderPanel();
    await say(user, 'uno');
    await screen.findByText('Turno 1: «uno».');
    const log = screen.getByRole('region', { name: 'Conversación' });
    expect(screen.queryByRole('button', { name: 'Ir al final' })).not.toBeInTheDocument();
    Object.defineProperty(log, 'scrollHeight', { configurable: true, value: 1000 });
    Object.defineProperty(log, 'clientHeight', { configurable: true, value: 200 });
    log.scrollTop = 0;
    fireEvent.scroll(log);
    const toEnd = await screen.findByRole('button', { name: 'Ir al final' });
    await user.click(toEnd);
    expect(log.scrollTop).toBe(1000);
    expect(screen.queryByRole('button', { name: 'Ir al final' })).not.toBeInTheDocument();
  });
});

describe('modo ejecución única', () => {
  it('conserva la ejecución de siempre (entrada JSON, contexto inicial y suspendidas) y se puede volver a la sesión', async () => {
    const { user } = await renderPanel('classify-and-route');
    await user.click(screen.getByRole('radio', { name: 'Ejecución única' }));
    expect(screen.getByRole('tab', { name: 'Eventos' })).toHaveAttribute('aria-selected', 'true');
    expect(screen.getByLabelText(/Entrada de la ejecución/)).toBeInTheDocument();
    expect(screen.getByText(/^Contexto inicial/)).toBeInTheDocument();
    await user.click(screen.getByRole('button', { name: 'Ejecutar' }));
    await waitFor(() => expect(status()).toHaveTextContent('completed'));
    await user.click(screen.getByRole('tab', { name: 'Resultado' }));
    expect(screen.getByLabelText('Resultado de la ejecución')).toBeInTheDocument();

    await user.click(screen.getByRole('radio', { name: 'Sesión' }));
    expect(screen.queryByLabelText(/Entrada de la ejecución/)).not.toBeInTheDocument();
    expect(screen.getByRole('group', { name: 'Sesión' })).toBeInTheDocument();
  });
});

describe('sin paquete abierto', () => {
  it('no deja enviar y lo explica', async () => {
    const api = createMockApi({ latencyMs: 0, eventDelayMs: 0 });
    render(
      <AppProviders api={api}>
        <RunPanel />
      </AppProviders>,
    );
    expect(await screen.findByRole('button', { name: 'Enviar' })).toBeDisabled();
    expect(screen.getByText(/Abre un paquete para iniciar una sesión/)).toBeInTheDocument();
  });
});
