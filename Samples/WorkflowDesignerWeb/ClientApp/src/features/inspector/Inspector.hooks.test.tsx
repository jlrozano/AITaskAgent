// Pestaña «Hooks» del inspector (§14): slots filtrados por firma, validadores ordenables, nombres no registrados y aviso de reintentos.
import { render, screen, waitFor, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { useEffect, useRef } from 'react';
import { describe, expect, it } from 'vitest';
import { createMockApi } from '../../api/mock';
import type { StepNodeDto, WorkflowDocumentDto } from '../../api/types';
import { AppProviders } from '../../app/providers';
import { findStep } from '../../domain';
import { useCatalog, useEnvironment, usePackages, useWorkflow } from '../../state';
import { acceptEditor } from '../../test/gridDialog';
import { Inspector } from './Inspector';

const script: StepNodeDto = { id: 'calc', type: 'ScriptStep', properties: { script: 'return 1;' } };

function Boot({ doc, select }: { doc: WorkflowDocumentDto; select: string }) {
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
    actions.load(doc, null, { fileName: current!.name });
    actions.select(select);
  }, [ready, actions, current, doc, select]);
  return null;
}

function Probe({ onDoc }: { onDoc: (d: WorkflowDocumentDto) => void }) {
  const { document } = useWorkflow();
  onDoc(document);
  return null;
}

function renderInspector(step: StepNodeDto) {
  const doc: WorkflowDocumentDto = { name: 'hooks-doc', steps: [step] };
  const state = { current: doc };
  render(
    <AppProviders api={createMockApi({ latencyMs: 0, eventDelayMs: 0 })}>
      <Boot doc={doc} select={step.id} />
      <Probe onDoc={(d) => (state.current = d)} />
      <Inspector />
    </AppProviders>,
  );
  return { step: () => findStep(state.current, step.id) as StepNodeDto };
}

/** Abre la pestaña interna «Hooks» (no la lateral «Inspector»: ambas listas de pestañas tienen nombre propio). */
async function openHooks(user: ReturnType<typeof userEvent.setup>) {
  await user.click(await screen.findByRole('tab', { name: 'Hooks' }));
  return screen.findByRole('treegrid', { name: 'Hooks' });
}

/** Abre el diálogo de una fila de lista (`validators` / `resultValidators`) con su «…» y devuelve su grupo. */
async function openList(user: ReturnType<typeof userEvent.setup>, name: string) {
  await openHooks(user);
  await user.click(screen.getByRole('button', { name: `Editar ${name}` }));
  return within(screen.getByRole('dialog')).findByRole('group', { name });
}

describe('Inspector: hooks, validadores y validadores de resultado', () => {
  it('asigna un hook a un slot y lo quita; sin ninguno la clave desaparece del documento', async () => {
    const user = userEvent.setup();
    const view = renderInspector(script);
    const section = await openHooks(user);
    // Los hooks registrados llegan de GET /api/hooks: se espera a que estén en el selector.
    const select = within(section).getByLabelText('onFinalize');
    await waitFor(() => expect(within(select).getByRole('option', { name: 'Audit.End' })).toBeInTheDocument());
    // Solo se ofrecen los de tipo hook en un slot.
    expect(within(select).queryByRole('option', { name: 'Findings.Check' })).not.toBeInTheDocument();

    await user.selectOptions(select, 'Audit.End');
    expect(view.step().hooks).toEqual({ onFinalize: 'Audit.End' });

    // Al dejarlo en «(ninguno)» la clave se va.
    await user.selectOptions(within(section).getByLabelText('onFinalize'), '');
    expect(view.step().hooks).toBeUndefined();
  });

  it('un step que no es LLM no ofrece los slots de LLM', async () => {
    const user = userEvent.setup();
    renderInspector(script);
    const section = await openHooks(user);
    expect(within(section).getByLabelText('postProcess')).toBeInTheDocument();
    expect(within(section).queryByLabelText('onToolLimit')).not.toBeInTheDocument();
  });

  it('un step LLM sí ofrece onToolLimit', async () => {
    const user = userEvent.setup();
    renderInspector({ id: 'ask', type: 'LlmStep', properties: { userPrompt: 'hi' } });
    const section = await openHooks(user);
    expect(within(section).getByLabelText('onToolLimit')).toBeInTheDocument();
  });

  it('añade, ordena y quita validadores; solo ofrece los de su tipo', async () => {
    const user = userEvent.setup();
    const view = renderInspector(script);
    const group = await openList(user, 'validators');
    const add = within(group).getByLabelText('Añadir a validators');
    await waitFor(() => expect(within(add).getByRole('option', { name: 'Findings.NoDuplicates' })).toBeInTheDocument());
    expect(within(add).queryByRole('option', { name: 'Findings.Check' })).not.toBeInTheDocument();

    await user.selectOptions(add, 'Findings.NoDuplicates');
    await user.selectOptions(within(group).getByLabelText('Añadir a validators'), 'Len.Limit');
    // La lista del diálogo es una copia: el documento no cambia hasta Aceptar, y cambia de una vez.
    expect(view.step().validators).toBeUndefined();

    await user.click(within(group).getByRole('button', { name: 'Subir Len.Limit' }));
    expect(within(group).getByRole('button', { name: 'Subir Len.Limit' })).toBeDisabled();
    expect(within(group).getByRole('button', { name: 'Bajar Findings.NoDuplicates' })).toBeDisabled();
    await acceptEditor(user);
    expect(view.step().validators).toEqual(['Len.Limit', 'Findings.NoDuplicates']);
    expect(screen.getByText('2 validadores')).toBeInTheDocument();

    const again = await openList(user, 'validators');
    await user.click(within(again).getByRole('button', { name: 'Quitar Len.Limit' }));
    await user.click(within(again).getByRole('button', { name: 'Quitar Findings.NoDuplicates' }));
    await acceptEditor(user);
    expect(view.step().validators).toBeUndefined();
  });

  it('los validadores de resultado incluyen schema:<Nombre> de los schemas del paquete', async () => {
    const user = userEvent.setup();
    const view = renderInspector(script);
    const group = await openList(user, 'resultValidators');
    const add = within(group).getByLabelText('Añadir a resultValidators');
    await waitFor(() => expect(within(add).getByRole('option', { name: 'Findings.Check' })).toBeInTheDocument());
    const schemaOption = within(add).getAllByRole('option').find((o) => o.textContent?.startsWith('schema:'));
    expect(schemaOption).toBeDefined();

    await user.selectOptions(add, schemaOption!.textContent!);
    await acceptEditor(user);
    expect(view.step().resultValidators).toEqual([schemaOption!.textContent]);
  });

  it('un nombre que el servidor no tiene se muestra «no registrado» y se conserva hasta quitarlo', async () => {
    const user = userEvent.setup();
    const view = renderInspector({ ...script, validators: ['Ya.No.Existe'], hooks: { onFinalize: 'Tampoco' } });
    const group = await openList(user, 'validators');
    await waitFor(() => expect(within(group).getByText('Ya.No.Existe (no registrado)')).toBeInTheDocument());
    expect(view.step().validators).toEqual(['Ya.No.Existe']);

    await user.click(within(group).getByRole('button', { name: 'Quitar Ya.No.Existe' }));
    await acceptEditor(user);
    expect(view.step().validators).toBeUndefined();
    const section = screen.getByRole('treegrid', { name: 'Hooks' });
    expect(within(section).getByRole('option', { name: 'Tampoco (no registrado)' })).toBeInTheDocument();
  });

  it('avisa del reintento del step entero en ExecStep/ScriptStep con maxRetries > 1, y solo entonces', async () => {
    const user = userEvent.setup();
    renderInspector({ ...script, validators: ['Len.Limit'], properties: { script: 'return 1;', maxRetries: 3 } });
    await openHooks(user);
    expect(await screen.findByRole('note', { name: 'Aviso de reintentos' })).toHaveTextContent('maxRetries: 1');
  });

  it('sin maxRetries explícito no avisa', async () => {
    const user = userEvent.setup();
    renderInspector({ ...script, validators: ['Len.Limit'] });
    await openHooks(user);
    expect(screen.queryByRole('note', { name: 'Aviso de reintentos' })).not.toBeInTheDocument();
  });
});
