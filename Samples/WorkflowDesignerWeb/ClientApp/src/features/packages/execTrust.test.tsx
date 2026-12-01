// Confianza con ExecStep: el diálogo lista cada comando (ejecutable, argumentos dinámicos, directorio, NOMBRES de variables, herencia
// del entorno), nunca los valores; una confirmación de lo que se mostró con otro documento es obsoleta y enseña lo vigente.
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
const SECRET = 'valor-secreto-del-entorno';

const execDocument = (args: string[] = ['--out', '{{ input.dir }}']): WorkflowDocumentDto => ({
  name: 'execs',
  steps: [
    {
      id: 'outer',
      type: 'GroupStep',
      properties: {},
      containers: {
        steps: [
          {
            id: 'go',
            type: 'ExecStep',
            properties: {
              executable: 'C:\\tools\\build.cmd',
              args,
              workingDirectory: '{{ context.dir }}',
              env: { API_TOKEN: SECRET },
              inheritEnvironment: 'all',
              stdin: SECRET,
            },
          },
        ],
      },
    },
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
      <span data-testid="run-status">{run.status}</span>
      <span data-testid="env-loaded">{String(env.environment !== null)}</span>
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

describe('confianza con comandos externos (ExecStep)', () => {
  it('el diálogo lista cada comando sin valores de entorno ni stdin', async () => {
    const { api, user } = mount(execDocument());
    await ready();
    const id = mockPackageId(FIRST);
    // El workflow de la copia de trabajo ya trae el comando; el paquete es ajeno y la UI lo sabe.
    await api.saveWorkflow(id, { document: execDocument(), layout: { version: 1, positions: {} } });
    api.controls.setUntrusted(id, true);
    await user.click(screen.getByRole('button', { name: 'cargar en el editor' }));
    await user.click(screen.getByRole('button', { name: 'refrescar confianza' }));

    await user.click(screen.getByRole('button', { name: 'ejecutar' }));
    const dialog = await screen.findByRole('dialog', { name: /¿Confiar en/ });
    const exec = within(dialog).getByRole('region', { name: 'Comandos externos' });
    expect(within(exec).getByText('go')).toBeInTheDocument();
    expect(within(exec).getByText('C:\\tools\\build.cmd')).toBeInTheDocument();
    const args = within(exec).getByRole('list', { name: 'Argumentos de go' });
    expect(within(args).getAllByRole('listitem').map((li) => li.textContent)).toEqual(['--out', '{{ input.dir }} (dinámico: se conoce al ejecutar)']);
    expect(within(exec).getByText('{{ context.dir }}')).toBeInTheDocument();
    expect(within(exec).getByText(/Directorio de trabajo/)).toHaveTextContent('(dinámico)');
    expect(within(exec).getByText('API_TOKEN')).toBeInTheDocument();
    expect(within(exec).getByText(/solo nombres/)).toBeInTheDocument();
    expect(within(exec).getByRole('note')).toHaveTextContent('Hereda TODO el entorno del backend');
    expect(dialog).not.toHaveTextContent(SECRET);
    expect(screen.getByTestId('run-status')).toHaveTextContent('idle');
  });

  it('con comandos sin guardar, lo mostrado queda obsoleto: enseña lo vigente y pide confirmar de nuevo', async () => {
    const { api, user } = mount(execDocument());
    await ready();
    api.controls.setUntrusted(mockPackageId(FIRST), true);
    await user.click(screen.getByRole('button', { name: 'refrescar confianza' }));
    await user.click(screen.getByRole('button', { name: 'cargar en el editor' }));
    await user.click(screen.getByRole('button', { name: 'ejecutar' }));

    // La confianza que conocía la UI es la de la copia de trabajo (sin el comando): confirmarla con el documento del editor es obsoleta.
    const dialog = await screen.findByRole('dialog', { name: /¿Confiar en/ });
    expect(within(dialog).queryByRole('region', { name: 'Comandos externos' })).not.toBeInTheDocument();
    await user.click(within(dialog).getByRole('button', { name: 'Confiar y ejecutar' }));
    expect(await within(dialog).findByRole('region', { name: 'Comandos externos' })).toBeInTheDocument();
    expect(screen.getByTestId('run-status')).toHaveTextContent('idle');

    await user.click(within(dialog).getByRole('button', { name: 'Confiar y ejecutar' }));
    await waitFor(() => expect(screen.getByTestId('run-status')).toHaveTextContent('completed'));
  });
});
