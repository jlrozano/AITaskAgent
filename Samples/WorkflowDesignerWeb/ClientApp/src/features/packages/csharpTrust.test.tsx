// Confianza con C# (§15.5): el diálogo enseña el código de cada step y del fichero compartido con su hash; cambiar el código por fuera del
// editor pide confirmar otra vez; un paquete sin C# no lo muestra.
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

const csharpDocument = (code = 'return call.Ok(Strings.Shout("x"));'): WorkflowDocumentDto => ({
  name: 'cs',
  steps: [{ id: 'shout', type: 'CSharpStep', properties: { code } }],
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

describe('confianza con código C#', () => {
  it('el diálogo lista el código de cada step y el del fichero compartido con su hash antes de ejecutar', async () => {
    const { api, user } = mount(csharpDocument());
    await ready();
    const id = mockPackageId(FIRST);
    await api.saveWorkflow(id, { document: csharpDocument(), layout: { version: 1, positions: {} } });
    await api.saveSharedCSharp(id, 'public static class Strings\n{\n    public static string Shout(string t) => t.ToUpperInvariant();\n}\n');
    api.controls.setUntrusted(id, true);
    await user.click(screen.getByRole('button', { name: 'cargar en el editor' }));
    await user.click(screen.getByRole('button', { name: 'refrescar confianza' }));

    await user.click(screen.getByRole('button', { name: 'ejecutar' }));

    const dialog = await screen.findByRole('dialog', { name: /¿Confiar en/ });
    const section = within(dialog).getByRole('region', { name: 'Código C#' });
    expect(section).toHaveTextContent('se ejecuta en el proceso del backend');
    const items = within(section).getAllByRole('listitem');
    expect(within(items[0]!).getByText('shout')).toBeInTheDocument();
    expect(within(items[0]!).getByText('return call.Ok(Strings.Shout("x"));')).toBeInTheDocument();
    expect(items[0]).toHaveTextContent(/1 línea\s+sha256 [0-9a-f]{12}/);
    expect(within(items[1]!).getByText('csharp/shared.cs')).toBeInTheDocument();
    expect(items[1]).toHaveTextContent(/4 líneas\s+sha256 [0-9a-f]{12}/);
    expect(within(items[1]!).getByText(/public static string Shout/)).toBeInTheDocument();
    expect(screen.getByTestId('run-status')).toHaveTextContent('idle');

    // El texto vacío de «no declara nada» no sale cuando hay C#.
    expect(dialog).not.toHaveTextContent('No declara servidores MCP');
  });

  it('confiar y ejecutar lo lleva a cabo', async () => {
    const { api, user } = mount(csharpDocument());
    await ready();
    const id = mockPackageId(FIRST);
    await api.saveWorkflow(id, { document: csharpDocument(), layout: { version: 1, positions: {} } });
    api.controls.setUntrusted(id, true);
    await user.click(screen.getByRole('button', { name: 'cargar en el editor' }));
    await user.click(screen.getByRole('button', { name: 'refrescar confianza' }));
    await user.click(screen.getByRole('button', { name: 'ejecutar' }));

    const dialog = await screen.findByRole('dialog', { name: /¿Confiar en/ });
    await user.click(within(dialog).getByRole('button', { name: 'Confiar y ejecutar' }));

    await waitFor(() => expect(screen.getByTestId('run-status')).toHaveTextContent('completed'));
  });

  it('un paquete ajeno sin C# no enseña la sección', async () => {
    const { api, user } = mount({ name: 'plain', steps: [{ id: 'calc', type: 'ScriptStep', properties: { script: 'return 1;' } }] });
    await ready();
    const id = mockPackageId(FIRST);
    api.controls.setUntrusted(id, true);
    await user.click(screen.getByRole('button', { name: 'refrescar confianza' }));
    await user.click(screen.getByRole('button', { name: 'cargar en el editor' }));

    await user.click(screen.getByRole('button', { name: 'ejecutar' }));

    await waitFor(() => expect(screen.getByTestId('run-status')).toHaveTextContent(/completed|running|idle/));
    expect(screen.queryByRole('region', { name: 'Código C#' })).not.toBeInTheDocument();
  });
});
