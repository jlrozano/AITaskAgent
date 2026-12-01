// Confianza con plugins (§25.9): el diálogo enseña el plugin que usa el paquete (versión, origen, carpeta, SHA-512 y los steps que lo usan)
// antes de ejecutar; un paquete que solo usa steps integrados no lo muestra.
import { render, screen, waitFor, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { useEffect } from 'react';
import { describe, expect, it } from 'vitest';
import { createMockApi } from '../../api/mock';
import { mockPackageId } from '../../api/mockPackages';
import type { WorkflowDocumentDto } from '../../api/types';
import { AppProviders } from '../../app/providers';
import { useEnvironment, usePackages, useRun, useWorkflow } from '../../state';
import { PackagePrompts } from './PackagePrompts';

const FIRST = 'classify-and-route';

const pluginDocument = (): WorkflowDocumentDto => ({
  name: 'ext',
  steps: [
    { id: 'outer', type: 'GroupStep', properties: {}, containers: { steps: [{ id: 'up', type: 'ExampleUppercase', properties: { text: 'hola' } }] } },
    { id: 'again', type: 'ExampleUppercase', properties: {} },
  ],
});

function Probe({ document }: { document: WorkflowDocumentDto }) {
  const packages = usePackages();
  const { actions } = useWorkflow();
  const env = useEnvironment();
  const run = useRun();
  useEffect(() => {
    void packages.open(FIRST);
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, []);
  return (
    <>
      <span data-testid="env-loaded">{String(env.environment !== null)}</span>
      <span data-testid="run-status">{run.status}</span>
      <button type="button" onClick={() => actions.load(document, null, { fileName: FIRST })}>
        cargar en el editor
      </button>
      <button type="button" onClick={() => void packages.refreshTrust()}>
        refrescar confianza
      </button>
      <button type="button" onClick={() => void run.start({})}>
        ejecutar
      </button>
    </>
  );
}

function mount(document: WorkflowDocumentDto) {
  const api = createMockApi({ latencyMs: 0, eventDelayMs: 0 });
  const user = userEvent.setup();
  render(
    <AppProviders api={api}>
      <Probe document={document} />
      <PackagePrompts />
    </AppProviders>,
  );
  return { api, user };
}

const ready = () => waitFor(() => expect(screen.getByTestId('env-loaded')).toHaveTextContent('true'));

describe('confianza con plugins', () => {
  it('el diálogo enseña el plugin con su hash, su carpeta y los steps del paquete que lo usan', async () => {
    const { api, user } = mount(pluginDocument());
    await ready();
    const id = mockPackageId(FIRST);
    await api.saveWorkflow(id, { document: pluginDocument(), layout: { version: 1, positions: {} } });
    api.controls.setUntrusted(id, true);
    await user.click(screen.getByRole('button', { name: 'cargar en el editor' }));
    await user.click(screen.getByRole('button', { name: 'refrescar confianza' }));

    await user.click(screen.getByRole('button', { name: 'ejecutar' }));

    const dialog = await screen.findByRole('dialog', { name: /¿Confiar en/ });
    const section = within(dialog).getByRole('region', { name: 'Plugins' });
    expect(section).toHaveTextContent('se ejecuta en el proceso del backend');
    const item = within(section).getByRole('listitem');
    expect(within(item).getByText('ExamplePlugin')).toBeInTheDocument();
    expect(item).toHaveTextContent(/1\.0\.0\s+Carpeta\s+sha512-[0-9a-zA-Z]{12}/);
    expect(item).toHaveTextContent('C:/plugins/ExamplePlugin');
    expect(item).toHaveTextContent('indicada en la configuración');
    expect(within(item).getByText('up, again')).toBeInTheDocument();
    expect(section).toHaveTextContent('no está revisado por el diseñador');
    expect(dialog).not.toHaveTextContent('No declara servidores MCP');
    expect(screen.getByTestId('run-status')).toHaveTextContent('idle');
  });

  it('un paquete que solo usa steps integrados no enseña la sección', async () => {
    const { api, user } = mount({ name: 'plain', steps: [{ id: 'calc', type: 'ScriptStep', properties: { script: 'return 1;' } }] });
    await ready();
    const id = mockPackageId(FIRST);
    api.controls.setUntrusted(id, true);
    await user.click(screen.getByRole('button', { name: 'cargar en el editor' }));
    await user.click(screen.getByRole('button', { name: 'refrescar confianza' }));
    await user.click(screen.getByRole('button', { name: 'ejecutar' }));

    await waitFor(() => expect(screen.getByTestId('run-status')).toHaveTextContent(/completed|running|idle/));
    expect(screen.queryByRole('region', { name: 'Plugins' })).not.toBeInTheDocument();
  });
});
