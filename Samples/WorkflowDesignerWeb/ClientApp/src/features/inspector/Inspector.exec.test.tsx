// ExecStep en el inspector: args como lista de textos, okExitCodes como lista de enteros, env como mapa nombre → valor,
// inheritEnvironment como selector minimal|all, executable con aviso de que no admite plantillas, y la descripción del step.
import { render, screen, waitFor, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { useEffect, useRef } from 'react';
import { describe, expect, it } from 'vitest';
import { createMockApi } from '../../api/mock';
import { mockCatalog } from '../../api/mockData';
import type { StepNodeDto, WorkflowDocumentDto } from '../../api/types';
import { AppProviders } from '../../app/providers';
import { findStep } from '../../domain';
import { useCatalog, useEnvironment, usePackages, useWorkflow } from '../../state';
import { acceptEditor, openEditor } from '../../test/gridDialog';
import { Inspector } from './Inspector';
import { schemaToFields } from './schemaToFields';

const DOC: WorkflowDocumentDto = {
  name: 'execs',
  steps: [{ id: 'go', type: 'ExecStep', properties: { executable: 'C:\\tools\\build.cmd', args: ['--out', 'dist'], env: { MODE: 'ci' } } }],
};

function Boot() {
  const { open, current } = usePackages();
  const { actions } = useWorkflow();
  const catalog = useCatalog();
  const env = useEnvironment();
  const started = useRef(false);
  useEffect(() => {
    void open('classify-and-route');
  }, [open]);
  const ready = !catalog.loading && current !== null && env.environment !== null;
  useEffect(() => {
    if (!ready || started.current) return;
    started.current = true;
    actions.load(DOC, null, { fileName: current!.name });
    actions.select('go');
  }, [ready, actions, current]);
  return null;
}

function setup() {
  const state = { doc: DOC };
  const Probe = () => {
    state.doc = useWorkflow().document;
    return null;
  };
  render(
    <AppProviders api={createMockApi({ latencyMs: 0, eventDelayMs: 0 })}>
      <Boot />
      <Probe />
      <Inspector />
    </AppProviders>,
  );
  return (): StepNodeDto => findStep(state.doc, 'go')!;
}

const field = (name: string | RegExp) => screen.getByLabelText(name, { selector: 'input, select, textarea' });
// Las propiedades obligatorias llevan « *» en la etiqueta.
const required = (name: string) => new RegExp(`^${name}`);

describe('schemaToFields: ExecStep', () => {
  const fields = schemaToFields(mockCatalog.steps.find((s) => s.tag === 'ExecStep')!.parameters, 'ExecStep');
  const kind = (name: string) => fields.find((f) => f.name === name)!;

  it('elige el editor por tipo: lista de textos, lista de enteros, mapa y selector', () => {
    expect(kind('args').kind).toBe('stringList');
    expect(kind('okExitCodes').kind).toBe('intList');
    expect(kind('env').kind).toBe('stringMap');
    expect(kind('inheritEnvironment')).toMatchObject({ kind: 'enum', options: ['minimal', 'all'], defaultValue: 'minimal' });
    expect(kind('executable')).toMatchObject({ kind: 'string', literal: true, required: true });
    expect(kind('args').literal).toBeUndefined();
    expect(kind('timeoutMs').kind).toBe('number');
  });
});

describe('Inspector: ExecStep', () => {
  it('muestra la descripción del step y el aviso de que el ejecutable es literal', async () => {
    const user = userEvent.setup();
    setup();
    expect(await screen.findByRole('heading', { name: 'go' })).toBeInTheDocument();
    expect(screen.getByText('ExecStep')).toBeInTheDocument();
    expect(screen.getByText(/Runs an external executable or batch file/)).toBeInTheDocument();
    expect(field(required('executable'))).toHaveValue('C:\\tools\\build.cmd');
    // El aviso de «literal» sale en la barra de descripción de la fila enfocada, no en una línea fija bajo cada campo.
    await user.click(field(required('executable')));
    expect(within(screen.getByRole('status')).getByText(/Valor literal: no admite plantillas/)).toBeInTheDocument();
  });

  it('avisa con más fuerza si el ejecutable lleva una plantilla', async () => {
    const user = userEvent.setup();
    const step = setup();
    await screen.findByRole('heading', { name: 'go' });
    await user.type(field(required('executable')), '{{{{x');
    await waitFor(() => expect(step().properties.executable).toBe('C:\\tools\\build.cmd{{x'));
    expect(screen.getByRole('alert')).toHaveTextContent(/lleva \{\{ \}\} y no se sustituirá/);
  });

  it('edita args como lista de textos, uno por argumento, en un diálogo', async () => {
    const user = userEvent.setup();
    const step = setup();
    await screen.findByRole('heading', { name: 'go' });
    expect(screen.getByRole('button', { name: 'Editar args' }).closest('[role="row"]')).toHaveTextContent('[--out, dist]');
    const dialog = await openEditor(user, 'args');
    expect(within(dialog).getByLabelText('args 1')).toHaveValue('--out');
    expect(within(dialog).getByLabelText('args 2')).toHaveValue('dist');
    await user.clear(within(dialog).getByLabelText('args 2'));
    await user.type(within(dialog).getByLabelText('args 2'), '{{{{ input.dir }}');
    await user.click(within(dialog).getByRole('button', { name: 'Quitar args 1' }));
    // Nada llega al documento hasta Aceptar, y llega de una vez.
    expect(step().properties.args).toEqual(['--out', 'dist']);
    await acceptEditor(user);
    expect(step().properties.args).toEqual(['{{ input.dir }}']);
  });

  it('edita okExitCodes como lista de enteros y rechaza lo que no lo es', async () => {
    const user = userEvent.setup();
    const step = setup();
    await screen.findByRole('heading', { name: 'go' });
    const dialog = await openEditor(user, 'okExitCodes');
    const group = within(dialog).getByRole('group', { name: 'okExitCodes' });
    await user.click(within(group).getByRole('button', { name: 'Añadir elemento' }));
    expect(within(group).getByRole('alert')).toHaveTextContent('Escribe un entero.');
    // Con un valor que no se puede escribir, Aceptar queda deshabilitado.
    expect(within(dialog).getByRole('button', { name: 'Aceptar' })).toBeDisabled();
    await user.type(within(dialog).getByLabelText('okExitCodes 1'), '3');
    await user.click(within(group).getByRole('button', { name: 'Añadir elemento' }));
    await user.type(within(dialog).getByLabelText('okExitCodes 2'), '1.5');
    expect(within(group).getByRole('alert')).toHaveTextContent('Debe ser un entero.');
    await user.clear(within(dialog).getByLabelText('okExitCodes 2'));
    await user.type(within(dialog).getByLabelText('okExitCodes 2'), '10');
    await user.click(within(group).getByRole('button', { name: 'Quitar okExitCodes 1' }));
    expect(within(dialog).getByRole('button', { name: 'Aceptar' })).toBeEnabled();
    await acceptEditor(user);
    expect(step().properties.okExitCodes).toEqual([10]);
  });

  it('edita env como mapa nombre → valor y no deja nombres repetidos ni vacíos', async () => {
    const user = userEvent.setup();
    const step = setup();
    await screen.findByRole('heading', { name: 'go' });
    expect(screen.getByRole('button', { name: 'Editar env' }).closest('[role="row"]')).toHaveTextContent('{…} 1 clave');
    const dialog = await openEditor(user, 'env');
    expect(within(dialog).getByLabelText('env nombre 1')).toHaveValue('MODE');
    expect(within(dialog).getByLabelText('env valor 1')).toHaveValue('ci');
    const group = within(dialog).getByRole('group', { name: 'env' });

    await user.click(within(group).getByRole('button', { name: 'Añadir entrada' }));
    expect(within(group).getByRole('alert')).toHaveTextContent('Falta el nombre.');
    expect(within(dialog).getByRole('button', { name: 'Aceptar' })).toBeDisabled();
    await user.type(within(dialog).getByLabelText('env nombre 2'), 'MODE');
    expect(within(group).getByRole('alert')).toHaveTextContent('Nombre repetido.');
    await user.clear(within(dialog).getByLabelText('env nombre 2'));
    await user.type(within(dialog).getByLabelText('env nombre 2'), 'TOKEN');
    await user.type(within(dialog).getByLabelText('env valor 2'), '{{{{ input.token }}');
    await user.click(within(group).getByRole('button', { name: 'Quitar env 1' }));
    expect(step().properties.env).toEqual({ MODE: 'ci' });
    await acceptEditor(user);
    expect(step().properties.env).toEqual({ TOKEN: '{{ input.token }}' });

    // Vaciar el mapa quita la propiedad.
    const again = await openEditor(user, 'env');
    await user.click(within(again).getByRole('button', { name: 'Quitar env 1' }));
    await acceptEditor(user);
    expect('env' in step().properties).toBe(false);
  });

  it('elige inheritEnvironment entre minimal y all', async () => {
    const user = userEvent.setup();
    const step = setup();
    await screen.findByRole('heading', { name: 'go' });
    const select = field('inheritEnvironment');
    expect(within(select).getAllByRole('option').map((o) => o.textContent)).toEqual(['(por defecto: minimal)', 'minimal', 'all']);
    await user.selectOptions(select, 'all');
    expect(step().properties.inheritEnvironment).toBe('all');
    await user.selectOptions(select, 'minimal');
    expect(step().properties.inheritEnvironment).toBe('minimal');
  });
});
