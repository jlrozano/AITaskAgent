import { render, screen, waitFor, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { useEffect, type ReactNode } from 'react';
import { beforeEach, describe, expect, it } from 'vitest';
import type { WorkflowApi } from '../../api/client';
import { createMockApi, type MockApiOptions } from '../../api/mock';
import type { RunEventDto, WorkflowDocumentDto } from '../../api/types';
import { AppProviders } from '../../app/providers';
import { ToastProvider } from '../../shared/ui';
import { useWorkflow, usePackages } from '../../state';
import { EventLog } from './EventLog';
import { RunPanel } from './RunPanel';

/** Abre un workflow del mock (o carga un documento propio) y expone la selección. */
function Setup({ doc, children }: { doc?: WorkflowDocumentDto; children: ReactNode }) {
  const { open } = usePackages();
  const { actions, selection, fileName } = useWorkflow();
  useEffect(() => {
    void (async () => {
      await open('classify-and-route');
      if (doc) actions.load(doc, null, { fileName: 'custom' });
    })();
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, []);
  return (
    <>
      <span data-testid="selection">{selection ?? ''}</span>
      <span data-testid="file">{fileName ?? ''}</span>
      {children}
    </>
  );
}

function renderPanel(options: MockApiOptions = {}, doc?: WorkflowDocumentDto) {
  const api = createMockApi({ latencyMs: 0, eventDelayMs: 0, ...options });
  return render(
    <AppProviders api={api}>
      <Setup doc={doc}>
        <RunPanel initialMode="single" />
      </Setup>
    </AppProviders>,
  );
}

const run = (user: ReturnType<typeof userEvent.setup>) => user.click(screen.getByRole('button', { name: 'Ejecutar' }));
const status = () => screen.getByTestId('run-status');

async function replaceInput(user: ReturnType<typeof userEvent.setup>, text: string) {
  const box = screen.getByLabelText(/Entrada de la ejecución/);
  await user.clear(box);
  await user.click(box);
  await user.paste(text);
}

beforeEach(() => window.localStorage.clear());

describe('RunPanel con la API simulada', () => {
  it('muestra «reconectando…» mientras el flujo de eventos se corta y se retoma', async () => {
    const user = userEvent.setup();
    const real = createMockApi({ latencyMs: 0, eventDelayMs: 40 });
    const api: WorkflowApi = {
      ...real,
      subscribeRun: (runId, subscription) => {
        setTimeout(() => subscription.onStatus?.('reconnecting'), 30);
        setTimeout(() => subscription.onStatus?.('open'), 200);
        return real.subscribeRun(runId, subscription);
      },
    };
    render(
      <AppProviders api={api}>
        <Setup>
          <RunPanel initialMode="single" />
        </Setup>
      </AppProviders>,
    );
    await waitFor(() => expect(screen.getByTestId('file')).toHaveTextContent('classify-and-route'));
    await run(user);
    expect(await screen.findByText('reconectando…')).toBeInTheDocument();
    await waitFor(() => expect(screen.queryByText('reconectando…')).not.toBeInTheDocument());
    await waitFor(() => expect(status()).toHaveTextContent('completed'));
    expect(screen.queryByText('reconectando…')).not.toBeInTheDocument();
  });

  it('ejecutar → eventos → resumen, tabla de steps y resultado', async () => {
    const user = userEvent.setup();
    renderPanel();
    await waitFor(() => expect(screen.getByTestId('file')).toHaveTextContent('classify-and-route'));
    await run(user);
    await waitFor(() => expect(status()).toHaveTextContent('completed'));

    // Eventos en el registro.
    const log = screen.getByRole('log', { name: 'Eventos de la ejecución' });
    expect(within(log).getByRole('button', { name: /run\.completed/ })).toBeInTheDocument();
    expect(within(log).getAllByRole('button').length).toBeGreaterThan(5);

    // Resumen con tokens y coste acumulados (el mock emite llm.response).
    const summary = status().closest('dl')!;
    expect(within(summary).getByText('Tokens').nextElementSibling).toHaveTextContent(/^[1-9][0-9.]*$/);
    expect(within(summary).getByText('Coste').nextElementSibling).toHaveTextContent('$0.');

    // Tabla por step.
    await user.click(screen.getByRole('tab', { name: 'Steps' }));
    const table = screen.getByRole('table', { name: 'Steps de la ejecución' });
    const row = within(table).getByRole('button', { name: 'Seleccionar classify' }).closest('tr')!;
    expect(within(row).getByText('ok')).toBeInTheDocument();
    expect(within(row).getByText('1')).toBeInTheDocument();

    // Resultado final (GET /runs/{id}).
    await user.click(screen.getByRole('tab', { name: 'Resultado' }));
    expect(await screen.findByLabelText('Resultado de la ejecución')).toHaveTextContent('"ok": true');
  });

  it('pulsar una fila de la tabla selecciona el step; también un evento', async () => {
    const user = userEvent.setup();
    renderPanel();
    await waitFor(() => expect(screen.getByTestId('file')).toHaveTextContent('classify-and-route'));
    await run(user);
    await waitFor(() => expect(status()).toHaveTextContent('completed'));
    await user.click(screen.getByRole('tab', { name: 'Steps' }));
    await user.click(screen.getByRole('button', { name: 'Seleccionar totals' }));
    expect(screen.getByTestId('selection')).toHaveTextContent('totals');

    await user.click(screen.getByRole('tab', { name: 'Eventos' }));
    const log = screen.getByRole('log');
    await user.click(within(log).getAllByRole('button', { name: /step\.started.*classify/ })[0]!);
    expect(screen.getByTestId('selection')).toHaveTextContent('classify');
    expect(screen.getByRole('region', { name: /Detalle del evento/ })).toHaveTextContent('"type": "step.started"');
  });

  it('un step que falla deja la ejecución en failed con su error', async () => {
    const user = userEvent.setup();
    renderPanel();
    await waitFor(() => expect(screen.getByTestId('file')).toHaveTextContent('classify-and-route'));
    await replaceInput(user, '{ "$failAt": "classify" }');
    await run(user);
    await waitFor(() => expect(status()).toHaveTextContent('failed'));

    await user.click(screen.getByRole('tab', { name: 'Steps' }));
    const row = screen.getByRole('button', { name: 'Seleccionar classify' }).closest('tr')!;
    expect(within(row).getByText('fallido')).toBeInTheDocument();
    await user.click(screen.getByRole('tab', { name: 'Resultado' }));
    expect(await screen.findByLabelText('Error de la ejecución')).toHaveTextContent('Fallo simulado');
  });

  it('cancelar una ejecución en curso', async () => {
    const user = userEvent.setup();
    renderPanel({ eventDelayMs: 30 });
    await waitFor(() => expect(screen.getByTestId('file')).toHaveTextContent('classify-and-route'));
    const cancel = screen.getByRole('button', { name: 'Cancelar' });
    expect(cancel).toBeDisabled();
    await run(user);
    await waitFor(() => expect(status()).toHaveTextContent('running'));
    expect(screen.getByRole('button', { name: 'Ejecutar' })).toBeDisabled();
    await user.click(cancel);
    await waitFor(() => expect(status()).toHaveTextContent('cancelled'));
    expect(cancel).toBeDisabled();
  });

  it('una entrada que no es JSON se explica y no ejecuta', async () => {
    const user = userEvent.setup();
    renderPanel();
    await waitFor(() => expect(screen.getByTestId('file')).toHaveTextContent('classify-and-route'));
    await replaceInput(user, '{ roto');
    expect(screen.getByRole('alert')).toHaveTextContent('no es JSON válido');
    await run(user);
    expect(status()).toHaveTextContent('idle');
  });

  it('con errores de validación local no ejecuta y los explica', async () => {
    const user = userEvent.setup();
    const bad: WorkflowDocumentDto = {
      name: 'bad',
      steps: [{ id: 'a', type: 'ScriptStep', dependsOn: ['nadie'], properties: {} }],
    };
    renderPanel({}, bad);
    await waitFor(() => expect(screen.getByTestId('file')).toHaveTextContent('custom'));
    await run(user);
    const alert = await screen.findByRole('alert');
    expect(alert).toHaveTextContent('No se ejecuta');
    expect(status()).toHaveTextContent('idle');
    await user.click(within(alert).getByRole('button', { name: /nadie/ }));
    expect(screen.getByTestId('selection')).toHaveTextContent('a');
  });

  it('recuerda la última entrada por workflow', async () => {
    const user = userEvent.setup();
    const first = renderPanel();
    await waitFor(() => expect(screen.getByTestId('file')).toHaveTextContent('classify-and-route'));
    await replaceInput(user, '{ "text": "recordada" }');
    first.unmount();

    renderPanel();
    await waitFor(() => expect(screen.getByTestId('file')).toHaveTextContent('classify-and-route'));
    await waitFor(() => expect(screen.getByLabelText(/Entrada de la ejecución/)).toHaveValue('{ "text": "recordada" }'));
  });
});

describe('entrada derivada del schema del primer step', () => {
  const withSchema: WorkflowDocumentDto = {
    name: 'withSchema',
    steps: [{ id: 'first', type: 'ScriptStep', inputSchema: 'Review', properties: {} }],
  };
  const EXAMPLE_TEXT = JSON.stringify({ done: false, text: '' }, null, 2);
  const box = () => screen.getByLabelText(/Entrada de la ejecución/);

  it('sin entrada recordada usa el ejemplo del schema, explica las claves y lo ofrece primero en Ejemplos', async () => {
    renderPanel({}, withSchema);
    await waitFor(() => expect(box()).toHaveValue(EXAMPLE_TEXT));
    expect(screen.getByText(/Entrada esperada por/)).toHaveTextContent('first: done (boolean, obligatoria); text (string, obligatoria)');
    const options = within(screen.getByRole('combobox', { name: 'Ejemplos de entrada' })).getAllByRole('option');
    expect(options.map((o) => o.textContent).slice(0, 3)).toEqual(['Ejemplos…', 'Del schema', 'Texto']);
    expect(screen.queryByRole('group', { name: /no cumple el schema/ })).not.toBeInTheDocument();
  });

  it('una entrada recordada que no cumple no se sobrescribe: avisa, no ejecuta y ofrece el ejemplo', async () => {
    window.localStorage.setItem('workflowDesigner.runInput.custom', '{ "text": "hola" }');
    const user = userEvent.setup();
    renderPanel({}, withSchema);
    const warning = await screen.findByRole('group', { name: /no cumple el schema/ });
    expect(box()).toHaveValue('{ "text": "hola" }');
    expect(warning).toHaveTextContent('#/done: falta la propiedad obligatoria.');

    await run(user);
    expect(status()).toHaveTextContent('idle');

    await user.click(within(warning).getByRole('button', { name: 'Usar el ejemplo del schema' }));
    expect(box()).toHaveValue(EXAMPLE_TEXT);
    expect(screen.queryByRole('group', { name: /no cumple el schema/ })).not.toBeInTheDocument();
    await run(user);
    await waitFor(() => expect(status()).toHaveTextContent('completed'));
  });

  it('sin schema declarado no hay ayuda ni «Del schema» y la entrada por defecto sigue siendo la genérica', async () => {
    renderPanel();
    await waitFor(() => expect(screen.getByTestId('file')).toHaveTextContent('classify-and-route'));
    expect(box()).toHaveValue('{ "text": "hola" }');
    expect(screen.queryByText(/Entrada esperada por/)).not.toBeInTheDocument();
    expect(screen.queryByRole('option', { name: 'Del schema' })).not.toBeInTheDocument();
  });
});

describe('EventLog con listas largas', () => {
  const events: RunEventDto[] = Array.from({ length: 30_000 }, (_, i) => ({
    seq: i + 1,
    runId: 'r',
    ts: '2026-01-01T00:00:00Z',
    type: 'log',
    stepId: i % 2 === 0 ? 'a' : 'b',
    level: i % 1000 === 0 ? 'error' : 'info',
    message: `evento ${i + 1}`,
  }));

  it('solo pinta una ventana de filas y los filtros acotan la lista', async () => {
    const user = userEvent.setup();
    render(
      <ToastProvider>
        <EventLog events={events} onSelectStep={() => undefined} />
      </ToastProvider>,
    );
    const log = screen.getByRole('log');
    expect(within(log).getAllByRole('button').length).toBeLessThan(60);
    expect(screen.getByText('30000 eventos')).toBeInTheDocument();

    await user.click(screen.getByRole('checkbox', { name: 'Info' }));
    expect(screen.getByText('30 de 30000')).toBeInTheDocument();
    expect(within(log).getAllByRole('button').length).toBeLessThanOrEqual(30);

    await user.selectOptions(screen.getByRole('combobox', { name: 'Filtrar por step' }), 'b');
    expect(screen.getByText('0 de 30000')).toBeInTheDocument();
  });
});
