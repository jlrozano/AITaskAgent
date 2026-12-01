import { fireEvent, render, screen, waitFor, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { useEffect } from 'react';
import { describe, expect, it } from 'vitest';
import { createMockApi } from '../../api/mock';
import type { WorkflowDocumentDto } from '../../api/types';
import { AppProviders } from '../../app/providers';
import { usePackages, useWorkflow } from '../../state';
import { ValidationIndicator } from './ValidationIndicator';
import { YamlPreview } from './YamlPreview';

/** Abre el primer paquete del mock (o carga un documento sobre él) y expone estado y un botón para ensuciarlo. */
function Probe({ doc }: { doc?: WorkflowDocumentDto }) {
  const { open, current } = usePackages();
  const { actions, selection, fileName, dirty, document } = useWorkflow();
  useEffect(() => {
    void open('classify-and-route');
  }, [open]);
  useEffect(() => {
    if (doc && current) actions.load(doc, null, { fileName: current.name });
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [doc, current?.id]);
  return (
    <>
      <span data-testid="selection">{selection ?? ''}</span>
      <span data-testid="file">{fileName ?? ''}</span>
      <span data-testid="dirty">{String(dirty)}</span>
      <span data-testid="ids">{document.steps.map((s) => s.id).join(',')}</span>
      <button type="button" onClick={() => actions.setName('tocado')}>
        ensuciar
      </button>
    </>
  );
}

function renderUi(doc?: WorkflowDocumentDto) {
  const api = createMockApi({ latencyMs: 0, eventDelayMs: 0 });
  return render(
    <AppProviders api={api}>
      <Probe doc={doc} />
      <ValidationIndicator />
      <YamlPreview />
    </AppProviders>,
  );
}

const ready = () => waitFor(() => expect(screen.getByTestId('file')).not.toHaveTextContent(/^$/));
const button = (name: string | RegExp) => screen.getByRole('button', { name });

describe('ValidationIndicator', () => {
  it('los errores de validación son clicables y seleccionan el step', async () => {
    const user = userEvent.setup();
    renderUi({ name: 'bad', steps: [{ id: 'a', type: 'ScriptStep', dependsOn: ['nadie'], properties: {} }] });
    await ready();
    await waitFor(() => expect(screen.getByTestId('ids')).toHaveTextContent('a'));
    await user.click(button('Validar'));
    const panel = await screen.findByRole('region', { name: 'Errores de validación' });
    await user.click(within(panel).getByRole('button', { name: /nadie/ }));
    expect(screen.getByTestId('selection')).toHaveTextContent('a');
    expect(button(/1 error de validación/)).toBeInTheDocument();
  });

  it('muestra los avisos del servidor aparte, sin contarlos como errores', async () => {
    const user = userEvent.setup();
    renderUi({ name: 'legacy', steps: [{ id: 'a', type: 'ScriptStep', properties: {} }, { id: 'b', type: 'ScriptStep', dependsOn: ['a'], properties: {} }] });
    await ready();
    await waitFor(() => expect(screen.getByTestId('ids')).toHaveTextContent('a,b'));
    await user.click(button('Validar'));
    const panel = await screen.findByRole('region', { name: 'Errores de validación' });
    expect(within(panel).getByRole('list', { name: 'Avisos de validación' })).toHaveTextContent('dependsOn heredado');
    expect(button(/Sin errores de validación · 1 aviso/)).toBeInTheDocument();
  });

  it('sin paquete abierto el botón Validar está deshabilitado', async () => {
    render(
      <AppProviders api={createMockApi({ latencyMs: 0, eventDelayMs: 0 })}>
        <ValidationIndicator />
      </AppProviders>,
    );
    expect(button('Validar')).toBeDisabled();
  });
});

describe('YamlPreview', () => {
  it('muestra el YAML del documento con debounce y permite copiar y descargar', async () => {
    renderUi();
    await ready();
    const yaml = await screen.findByLabelText('YAML del workflow', {}, { timeout: 2000 });
    await waitFor(() => expect(yaml).toHaveTextContent('classify'));
    expect(yaml).toHaveTextContent('name');
    expect(button('Copiar')).toBeEnabled();
    expect(button('Descargar .yaml')).toBeEnabled();
  });

  it('importar YAML con error muestra línea y columna y no toca el documento', async () => {
    const user = userEvent.setup();
    renderUi();
    await ready();
    await user.click(button('Importar YAML…'));
    const dialog = screen.getByRole('dialog');
    await user.click(within(dialog).getByLabelText('YAML del workflow'));
    await user.paste('esto no es un documento');
    await user.click(within(dialog).getByRole('button', { name: 'Importar' }));
    expect(await within(dialog).findByRole('alert', { name: 'Errores de importación' })).toHaveTextContent('Línea 1, columna 1');
    expect(screen.getByTestId('ids')).toHaveTextContent('classify');
  });

  it('importar un documento válido pide confirmación antes de reemplazar', async () => {
    const user = userEvent.setup();
    renderUi();
    await ready();
    await user.click(button('Importar YAML…'));
    const dialog = screen.getByRole('dialog');
    fireEvent.change(within(dialog).getByLabelText('YAML del workflow'), {
      target: { value: JSON.stringify({ name: 'importado', steps: [{ id: 'nuevo', type: 'ScriptStep', properties: {} }] }) },
    });
    await user.click(within(dialog).getByRole('button', { name: 'Importar' }));
    expect(await within(dialog).findByRole('alert')).toHaveTextContent('se sustituirá');
    expect(screen.getByTestId('ids')).toHaveTextContent('classify');

    await user.click(within(dialog).getByRole('button', { name: 'Volver' }));
    expect(screen.getByTestId('ids')).toHaveTextContent('classify');
    await user.click(within(dialog).getByRole('button', { name: 'Importar' }));
    await user.click(await within(dialog).findByRole('button', { name: 'Reemplazar documento' }));
    await waitFor(() => expect(screen.getByTestId('ids')).toHaveTextContent('nuevo'));
    expect(screen.getByTestId('dirty')).toHaveTextContent('true');
    expect(screen.getByTestId('file')).toHaveTextContent('classify-and-route');
  });
});
