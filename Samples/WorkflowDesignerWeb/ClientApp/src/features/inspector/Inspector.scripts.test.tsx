// JavaScript del paquete (§18): «Librerías JS» y «Funciones del host» en los ajustes del workflow, los selectores `uses`/`allow` de un ScriptStep, el
// diálogo de confianza de un paquete que pide funciones del host y la fila «dinámico» de un step que otro creó al ejecutarse.
import { render, screen, waitFor, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { useEffect, useRef, useState } from 'react';
import { describe, expect, it, vi } from 'vitest';
import { createMockApi } from '../../api/mock';
import { mockPackageId } from '../../api/mockPackages';
import type { JsonValue, WorkflowDocumentDto } from '../../api/types';
import { AppProviders } from '../../app/providers';
import { PackagePrompts } from '../packages/PackagePrompts';
import { StepTable } from '../runs/StepTable';
import { useCatalog, useEnvironment, usePackages, useRun, useWorkflow } from '../../state';
import { acceptEditor, openEditor } from '../../test/gridDialog';
import { Inspector } from './Inspector';
import { ScriptNamesField } from './fields/ScriptNamesField';
import { schemaToFields } from './schemaToFields';

const FIRST = 'classify-and-route';
const DOC: WorkflowDocumentDto = { name: 'js-doc', steps: [{ id: 'go', type: 'ScriptStep', properties: { script: 'return 1;' } }] };

function Boot({ select }: { select?: string }) {
  const { actions } = useWorkflow();
  const { open, current } = usePackages();
  const catalog = useCatalog();
  const env = useEnvironment();
  const run = useRun();
  const started = useRef(false);
  useEffect(() => {
    void open(FIRST);
  }, [open]);
  const ready = !catalog.loading && current !== null && env.environment !== null;
  useEffect(() => {
    if (!ready || started.current) return;
    started.current = true;
    actions.load(DOC, null, { fileName: current!.name });
    if (select) actions.select(select);
  }, [ready, actions, current, select]);
  return (
    <>
      <button type="button" onClick={() => void run.start({})}>
        ejecutar
      </button>
    </>
  );
}

function mount(select?: string, api = createMockApi({ latencyMs: 0, eventDelayMs: 0 })) {
  const user = userEvent.setup();
  render(
    <AppProviders api={api}>
      <Boot select={select} />
      <Inspector />
      <PackagePrompts />
    </AppProviders>,
  );
  return { api, user };
}

describe('Inspector: librerías JS y funciones del host del paquete', () => {
  it('se añade una librería, se edita y se guarda; el servidor la tiene y se puede eliminar', async () => {
    const { api, user } = mount();
    const section = await screen.findByRole('region', { name: 'Librerías JS' });
    await user.type(within(section).getByLabelText('Nombre de la nueva librería'), 'text');

    await user.click(within(section).getByRole('button', { name: 'Añadir librería' }));

    await waitFor(async () => expect((await api.getPackageScripts(mockPackageId(FIRST))).libraries.map((l) => l.name)).toEqual(['text']));
    const editor = await within(section).findByLabelText('Librería text (scripts/text.js)');
    await user.clear(editor);
    await user.type(editor, 'exports.x = 1;');
    expect(within(section).getByText('Cambios sin guardar.')).toBeInTheDocument();

    await user.click(within(section).getByRole('button', { name: 'Guardar librería' }));

    await waitFor(async () => expect((await api.getPackageScripts(mockPackageId(FIRST))).libraries[0]!.text).toBe('exports.x = 1;'));
    await user.click(within(section).getByRole('button', { name: 'Eliminar librería' }));
    await waitFor(async () => expect((await api.getPackageScripts(mockPackageId(FIRST))).libraries).toEqual([]));
  });

  it('un nombre que no vale ni se deja crear', async () => {
    const { user } = mount();
    const section = await screen.findByRole('region', { name: 'Librerías JS' });

    await user.type(within(section).getByLabelText('Nombre de la nueva librería'), 'a b');

    expect(within(section).getByRole('alert')).toHaveTextContent('Solo letras');
    expect(within(section).getByRole('button', { name: 'Añadir librería' })).toBeDisabled();
  });

  it('las funciones del host se piden y se guardan en el paquete', async () => {
    const { api, user } = mount();
    const section = await screen.findByRole('region', { name: 'Funciones del host' });
    await within(section).findByLabelText('config.get');

    await user.click(within(section).getByLabelText('file.readText'));
    await user.click(within(section).getByLabelText('config.get'));
    expect(within(section).getByText('Cambios sin guardar.')).toBeInTheDocument();
    await user.click(within(section).getByRole('button', { name: 'Guardar petición' }));

    await waitFor(async () => expect((await api.getPackageScripts(mockPackageId(FIRST))).hostFunctions).toEqual(['config.get', 'file.readText']));
    expect(within(section).queryByText('Cambios sin guardar.')).not.toBeInTheDocument();
  });

  it('los métodos de un objeto de script de un plugin no salen en la petición (los concede el plugin)', async () => {
    const api = createMockApi({ latencyMs: 0, eventDelayMs: 0 });
    const catalog = api.getScriptCatalog.bind(api);
    vi.spyOn(api, 'getScriptCatalog').mockImplementation(async () => {
      const base = await catalog();
      return { ...base, hostFunctions: [...base.hostFunctions, { name: 'inventory.stock', description: 'Stock', grantable: true, object: 'inventory' }] };
    });
    mount(undefined, api);
    const section = await screen.findByRole('region', { name: 'Funciones del host' });
    await within(section).findByLabelText('config.get');

    expect(within(section).queryByLabelText('inventory.stock')).not.toBeInTheDocument();
    expect(within(screen.getByRole('region', { name: 'Librerías JS' })).getByText('validator js', { selector: 'code' })).toBeInTheDocument();
  });

  it('un ScriptStep elige sus librerías (`uses`) entre las del paquete y sus funciones (`allow`) entre las del servidor', async () => {
    const api = createMockApi({ latencyMs: 0, eventDelayMs: 0 });
    await api.openPackage(mockPackageId(FIRST));
    await api.savePackageScript(mockPackageId(FIRST), 'text', 'exports.x = 1;');
    const { user } = mount('go', api);

    // `uses` y `allow` son listas: un resumen en la fila y un diálogo con los selectores.
    const usesDialog = await openEditor(user, 'uses');
    const uses = within(usesDialog).getByRole('group', { name: 'uses' });
    await waitFor(() => expect(within(uses).getByLabelText('text')).toBeInTheDocument());
    await user.click(within(uses).getByLabelText('text'));
    await acceptEditor(user);
    const allowDialog = await openEditor(user, 'allow');
    await user.click(within(within(allowDialog).getByRole('group', { name: 'allow' })).getByLabelText('file.readText'));
    await acceptEditor(user);

    const rows = (name: string) => screen.getByRole('button', { name: `Editar ${name}` }).closest('[role="row"]');
    expect(rows('uses')).toHaveTextContent('[text]');
    expect(rows('allow')).toHaveTextContent('[file.readText]');
    const again = await openEditor(user, 'uses');
    expect(within(within(again).getByRole('group', { name: 'uses' })).getByLabelText('text')).toBeChecked();
  });
});

describe('ScriptNamesField', () => {
  function Harness({ name, initial }: { name: 'uses' | 'allow'; initial?: JsonValue }) {
    const [value, setValue] = useState<JsonValue | undefined>(initial);
    const descriptor = schemaToFields(
      { type: 'object', properties: { [name]: { type: 'array', items: { type: 'string' }, 'x-editor': name === 'uses' ? 'script-libraries' : 'script-host' } } },
      'ScriptStep',
    )[0]!;
    return (
      <>
        <ScriptNamesField
          descriptor={descriptor}
          value={value}
          onChange={setValue}
          control={{ id: name }}
          context={{
            profiles: [],
            prompts: [],
            tools: [],
            scriptLibraries: ['text'],
            scriptHostFunctions: [
              { name: 'config.get', description: 'Lee config', grantable: true },
              { name: 'file.readText', description: 'Lee ficheros', grantable: false },
            ],
          }}
        />
        <output data-testid="value">{value === undefined ? '<absent>' : JSON.stringify(value)}</output>
      </>
    );
  }
  const value = () => screen.getByTestId('value').textContent;

  it('el hint x-editor lo elige como campo de nombres', () => {
    expect(schemaToFields({ type: 'object', properties: { uses: { type: 'array', items: { type: 'string' }, 'x-editor': 'script-libraries' } } }, 'ScriptStep')[0]!.kind).toBe('scriptNames');
    expect(schemaToFields({ type: 'object', properties: { allow: { type: 'array', items: { type: 'string' }, 'x-editor': 'script-host' } } }, 'ScriptStep')[0]!.kind).toBe('scriptNames');
  });

  it('marca y desmarca; sin ninguno quita la propiedad', async () => {
    const user = userEvent.setup();
    render(<Harness name="uses" />);

    await user.click(screen.getByLabelText('text'));
    expect(value()).toBe('["text"]');
    await user.click(screen.getByLabelText('text'));
    expect(value()).toBe('<absent>');
  });

  it('una función que el host no concede avisa de que el step fallará', async () => {
    const user = userEvent.setup();
    render(<Harness name="allow" />);

    await user.click(screen.getByLabelText('file.readText'));

    expect(screen.getByRole('note')).toHaveTextContent('Este host no la concede');
    expect(value()).toBe('["file.readText"]');
  });

  it('un nombre que ya tenía el documento y que no se ofrece se conserva marcado como no disponible', async () => {
    const user = userEvent.setup();
    render(<Harness name="uses" initial={['ghost']} />);

    expect(screen.getByLabelText('ghost (no disponible)')).toBeChecked();
    await user.click(screen.getByLabelText('ghost (no disponible)'));
    expect(value()).toBe('<absent>');
  });
});

describe('Confianza de un paquete que pide funciones del host', () => {
  it('el diálogo lista lo que pide, si el servidor se lo concede y las librerías con su código y hash', async () => {
    const { api, user } = mount();
    await screen.findByRole('region', { name: 'Funciones del host' });
    const id = mockPackageId(FIRST);
    await api.saveWorkflow(id, { document: DOC, layout: { version: 1, positions: {} } });
    await api.savePackageScript(id, 'text', 'exports.x = 1;');
    await api.savePackageScriptHost(id, ['file.readText']);
    api.controls.setUntrusted(id, true);

    await user.click(screen.getByRole('button', { name: 'ejecutar' }));

    const dialog = await screen.findByRole('dialog', { name: /¿Confiar en/ });
    const section = within(dialog).getByRole('region', { name: 'JavaScript' });
    expect(section).toHaveTextContent('Pide funciones del servidor');
    expect(section).toHaveTextContent('file.readText');
    expect(section).toHaveTextContent('este servidor se la concede');
    expect(within(section).getByText('exports.x = 1;')).toBeInTheDocument();
    expect(section).toHaveTextContent(/1 línea\s+sha256 [0-9a-f]{12}/);
    expect(dialog).not.toHaveTextContent('No declara servidores MCP');
  });
});

describe('StepTable: steps dinámicos', () => {
  const rows = [
    { stepId: 'go', state: 'ok' as const, durationMs: 5, attempts: 1, tokens: null, costUsd: null },
    { stepId: 'child_a', state: 'ok' as const, durationMs: 3, attempts: 1, tokens: null, costUsd: null },
  ];

  it('una fila cuyo id no está en el workflow se marca como dinámica y sangrada', () => {
    render(<StepTable rows={rows as never} selection={null} onSelect={() => undefined} knownIds={new Set(['go'])} />);

    const dynamic = screen.getByRole('button', { name: 'Seleccionar child_a' }).closest('tr')!;
    expect(dynamic).toHaveAttribute('data-dynamic', 'true');
    expect(dynamic).toHaveTextContent('dinámico');
    expect(screen.getByRole('button', { name: 'Seleccionar go' }).closest('tr')).not.toHaveAttribute('data-dynamic');
  });

  it('sin la lista de ids todas las filas son del workflow', () => {
    render(<StepTable rows={rows as never} selection={null} onSelect={() => undefined} />);

    expect(screen.queryByText('dinámico')).not.toBeInTheDocument();
  });
});
