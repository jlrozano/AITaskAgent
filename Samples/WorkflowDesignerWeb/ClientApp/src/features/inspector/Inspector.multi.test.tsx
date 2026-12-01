// Inspector con varios steps seleccionados: cabecera, intersección de propiedades y de hooks, y edición en un solo paso de historial.
import { render, screen, waitFor, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { useEffect, useRef } from 'react';
import { describe, expect, it } from 'vitest';
import { createMockApi } from '../../api/mock';
import type { StepNodeDto, WorkflowDocumentDto } from '../../api/types';
import { AppProviders } from '../../app/providers';
import { findStep } from '../../domain';
import { useCatalog, useEnvironment, usePackages, useWorkflow } from '../../state';
import { acceptEditor, openEditor } from '../../test/gridDialog';
import { Inspector } from './Inspector';

const doc = (steps: StepNodeDto[]): WorkflowDocumentDto => ({ name: 'multi-doc', steps });

function Boot({ document, ids }: { document: WorkflowDocumentDto; ids: string[] }) {
  const { actions } = useWorkflow();
  const { open, current } = usePackages();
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
    actions.load(document, null, { fileName: current!.name });
    actions.selectSteps(ids);
  }, [ready, actions, current, document, ids]);
  return null;
}

function Probe({ state }: { state: { doc: WorkflowDocumentDto; past: () => void } }) {
  const { document, actions } = useWorkflow();
  state.doc = document;
  state.past = actions.undo;
  return null;
}

function setup(steps: StepNodeDto[], ids: string[]) {
  const state = { doc: doc(steps), past: () => undefined as void };
  render(
    <AppProviders api={createMockApi({ latencyMs: 0, eventDelayMs: 0 })}>
      <Boot document={state.doc} ids={ids} />
      <Probe state={state} />
      <Inspector />
    </AppProviders>,
  );
  return { step: (id: string) => findStep(state.doc, id) as StepNodeDto, undo: () => state.past() };
}

const llm = (id: string, properties: StepNodeDto['properties'] = {}): StepNodeDto => ({ id, type: 'LlmStep', properties: { userPrompt: 'hola', ...properties } });
const script: StepNodeDto = { id: 'calc', type: 'ScriptStep', properties: { script: 'return 1;' } };

describe('Inspector: multiselección', () => {
  it('muestra «N steps seleccionados» con sus ids y tipos, y sin renombrar, borrar ni contenedores', async () => {
    setup([llm('a'), llm('b'), script], ['a', 'b']);
    expect(await screen.findByRole('heading', { name: '2 steps seleccionados' })).toBeInTheDocument();
    const list = screen.getByRole('list', { name: 'Steps seleccionados' });
    expect(within(list).getAllByRole('listitem')).toHaveLength(2);
    expect(screen.queryByRole('button', { name: 'Eliminar step' })).not.toBeInTheDocument();
    expect(screen.queryByLabelText('Id')).not.toBeInTheDocument();
    expect(screen.queryByRole('region', { name: 'Contenedores' })).not.toBeInTheDocument();
    expect(screen.queryByRole('region', { name: 'Estructura' })).not.toBeInTheDocument();
  });

  it('con tipos distintos solo ofrece las propiedades comunes', async () => {
    setup([llm('a'), script], ['a', 'calc']);
    await screen.findByRole('heading', { name: '2 steps seleccionados' });
    const grid = await screen.findByRole('treegrid', { name: 'Propiedades comunes' });
    expect(within(grid).queryByLabelText('userPrompt')).not.toBeInTheDocument();
    expect(within(grid).queryByLabelText(/^script/)).not.toBeInTheDocument();
  });

  it('editar una propiedad común la escribe en todos y deshacer los revierte a la vez', async () => {
    const user = userEvent.setup();
    const { step, undo } = setup([llm('a'), llm('b'), llm('c')], ['a', 'b']);
    await screen.findByRole('heading', { name: '2 steps seleccionados' });
    const dialog = await openEditor(user, 'systemPrompt');
    await user.click(within(dialog).getByRole('textbox'));
    await user.paste('Sé breve');
    // Un solo paso: nada se escribe hasta Aceptar.
    expect(step('a').properties.systemPrompt).toBeUndefined();
    await acceptEditor(user);
    await waitFor(() => expect(step('a').properties.systemPrompt).toBe('Sé breve'));
    expect(step('b').properties.systemPrompt).toBe('Sé breve');
    expect(step('c').properties.systemPrompt).toBeUndefined();

    undo();
    await waitFor(() => expect(step('a').properties.systemPrompt).toBeUndefined());
    expect(step('b').properties.systemPrompt).toBeUndefined();
  });

  it('un valor distinto en cada step sale «(varios valores)» y editarlo escribe en todos con un solo paso de historial', async () => {
    const user = userEvent.setup();
    const { step, undo } = setup([llm('a', { userPrompt: 'uno' }), llm('b', { userPrompt: 'dos' })], ['a', 'b']);
    await screen.findByRole('heading', { name: '2 steps seleccionados' });
    expect(await screen.findByText('(varios valores)')).toBeInTheDocument();
    const dialog = await openEditor(user, 'userPrompt');
    expect(within(dialog).getByRole('note')).toHaveTextContent('difiere entre los 2');
    await user.type(within(dialog).getByRole('textbox'), 'x');
    await acceptEditor(user);
    await waitFor(() => expect(step('a').properties.userPrompt).toBe('x'));
    expect(step('b').properties.userPrompt).toBe('x');
    undo();
    await waitFor(() => expect(step('a').properties.userPrompt).toBe('uno'));
    expect(step('b').properties.userPrompt).toBe('dos');
  });

  it('la pestaña Hooks ofrece los slots comunes y escribe el hook en todos', async () => {
    const user = userEvent.setup();
    const { step, undo } = setup([llm('a'), script], ['a', 'calc']);
    await screen.findByRole('heading', { name: '2 steps seleccionados' });
    await user.click(screen.getByRole('tab', { name: 'Hooks' }));
    const grid = await screen.findByRole('treegrid', { name: 'Hooks comunes' });
    // onToolLimit es solo de LlmStep: no es común.
    expect(within(grid).queryByLabelText('onToolLimit')).not.toBeInTheDocument();
    const select = within(grid).getByLabelText('onFinalize');
    await waitFor(() => expect(within(select).getByRole('option', { name: 'Audit.End' })).toBeInTheDocument());
    await user.selectOptions(select, 'Audit.End');
    expect(step('a').hooks).toEqual({ onFinalize: 'Audit.End' });
    expect(step('calc').hooks).toEqual({ onFinalize: 'Audit.End' });
    undo();
    await waitFor(() => expect(step('a').hooks).toBeUndefined());
    expect(step('calc').hooks).toBeUndefined();
  });

  it('con un solo step vuelve la cabecera con id y «Eliminar step»', async () => {
    setup([llm('a'), llm('b')], ['a']);
    expect(await screen.findByRole('heading', { name: 'a' })).toBeInTheDocument();
    expect(screen.getByRole('button', { name: 'Eliminar step' })).toBeInTheDocument();
  });
});
