// Integración del inspector con los proveedores reales, la API simulada y el catálogo mock.
import { render, screen, waitFor, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { useEffect, useRef } from 'react';
import { describe, expect, it } from 'vitest';
import { createMockApi } from '../../api/mock';
import type { StepNodeDto, WorkflowDocumentDto } from '../../api/types';
import { findStep } from '../../domain';
import { AppProviders } from '../../app/providers';
import { acceptEditor, editInDialog, openEditor } from '../../test/gridDialog';
import { useCatalog, useEnvironment, useWorkflow, usePackages } from '../../state';
import { Inspector } from './Inspector';

interface BootProps {
  file?: string;
  doc?: WorkflowDocumentDto;
  select?: string;
}

/** Abre un paquete (el del mock o el primero), carga el documento dado y selecciona un step, cuando el catálogo y la configuración ya cargaron. */
function Boot({ file, doc, select }: BootProps) {
  const { open, current } = usePackages();
  const { actions } = useWorkflow();
  const catalog = useCatalog();
  const env = useEnvironment();
  const started = useRef(false);
  useEffect(() => {
    void open(file ?? 'classify-and-route');
  }, [open, file]);
  const ready = !catalog.loading && current !== null && env.environment !== null;
  useEffect(() => {
    if (!ready || started.current) return;
    started.current = true;
    if (doc) actions.load(doc, null, { fileName: current!.name });
    if (select) actions.select(select);
  }, [ready, doc, select, actions, current]);
  return null;
}

/** Expone el documento y la selección para aserciones. */
function Probe({ onState }: { onState: (doc: WorkflowDocumentDto, selection: string | null) => void }) {
  const { document, selection } = useWorkflow();
  onState(document, selection);
  return null;
}

function setup(props: BootProps) {
  const state = { doc: { name: '', steps: [] } as WorkflowDocumentDto, selection: null as string | null };
  const api = createMockApi({ latencyMs: 0, eventDelayMs: 0 });
  render(
    <AppProviders api={api}>
      <Boot {...props} />
      <Probe
        onState={(d, s) => {
          state.doc = d;
          state.selection = s;
        }}
      />
      <Inspector />
    </AppProviders>,
  );
  return { step: (id: string): StepNodeDto => findStep(state.doc, id)!, state };
}

const field = (name: string) => screen.getByLabelText(name, { selector: 'input, select, textarea' });

describe('Inspector: LlmStep del catálogo mock', () => {
  it('muestra tag, descripción, formulario y estructurales; edita y quita propiedades', async () => {
    const user = userEvent.setup();
    const { step } = setup({ file: 'classify-and-route', select: 'classify' });
    expect(await screen.findByRole('heading', { name: 'classify' })).toBeInTheDocument();
    expect(await screen.findByText('LlmStep')).toBeInTheDocument();
    expect(screen.getByText(/Llamada a un LLM con un perfil/)).toBeInTheDocument();

    // profileName: selector de perfiles del entorno.
    await waitFor(() => expect(field('profileName')).toHaveValue('Classifier'));
    expect(within(field('profileName')).getAllByRole('option').map((o) => o.textContent)).toEqual(['(perfil por defecto)', 'Classifier', 'Writer']);
    await user.selectOptions(field('profileName'), 'Writer');
    expect(step('classify').properties.profileName).toBe('Writer');

    // userPrompt: texto en línea → plantilla del workspace → quitar.
    expect(screen.getByRole('button', { name: 'Editar userPrompt' }).closest('[role="row"]')).toHaveTextContent('Classify the request: {{input.text}}');
    await editInDialog(user, 'userPrompt', async (dialog) => user.selectOptions(within(dialog).getByLabelText('Plantilla de userPrompt'), 'classify'));
    expect(step('classify').properties.userPrompt).toBe('classify');
    await user.click(screen.getByRole('button', { name: 'Quitar userPrompt' }));
    expect('userPrompt' in step('classify').properties).toBe(false);

    // Booleano con valor por defecto true.
    expect(field('useConversationHistory')).toBeChecked();
    await user.click(field('useConversationHistory'));
    expect(step('classify').properties.useConversationHistory).toBe(false);

    // outputSchema: selector de schemas del workspace; «(ninguno)» lo quita del step.
    expect(field('outputSchema')).toHaveValue('Classification');
    expect(within(field('outputSchema')).getAllByRole('option').map((o) => o.textContent)).toEqual(['(ninguno)', 'Classification', 'Message', 'Review', 'Verdict']);
    await user.selectOptions(field('outputSchema'), 'Review');
    expect(step('classify').outputSchema).toBe('Review');
    await user.selectOptions(field('outputSchema'), '(ninguno)');
    expect(step('classify').outputSchema).toBeUndefined();
    expect(field('inputSchema')).toHaveValue('');
  });

  it('conserva las propiedades desconocidas al editar y permite quitarlas', async () => {
    const user = userEvent.setup();
    const doc: WorkflowDocumentDto = {
      name: 'w',
      steps: [{ id: 'llm', type: 'LlmStep', properties: { userPrompt: 'hola', legacyFlag: true, extra: { a: [1, 2] }, note: 'x' } }],
    };
    const { step } = setup({ doc, select: 'llm' });
    const others = await screen.findByRole('treegrid', { name: 'Propiedades' });
    expect(within(others).getByRole('row', { name: 'Otras propiedades (3)' })).toBeInTheDocument();
    expect(within(others).getByLabelText('legacyFlag')).toBeChecked();
    expect(within(others).getByRole('button', { name: 'Editar extra' }).closest('[role="row"]')).toHaveTextContent('{…} 1 clave');

    await editInDialog(user, 'userPrompt', async (dialog) => user.type(within(dialog).getByRole('textbox'), ' mundo'));
    expect(step('llm').properties).toEqual({ userPrompt: 'hola mundo', legacyFlag: true, extra: { a: [1, 2] }, note: 'x' });

    await user.click(screen.getByRole('button', { name: 'Quitar note' }));
    expect(step('llm').properties).toEqual({ userPrompt: 'hola mundo', legacyFlag: true, extra: { a: [1, 2] } });
  });

  it('un tipo que no está en el catálogo conserva todo y avisa', async () => {
    const doc: WorkflowDocumentDto = { name: 'w', steps: [{ id: 'x', type: 'FooStep', properties: { a: 1 } }] };
    const { step } = setup({ doc, select: 'x' });
    expect(await screen.findByRole('note')).toHaveTextContent('FooStep');
    expect(field('a')).toHaveValue('1');
    expect(step('x').properties).toEqual({ a: 1 });
  });
});

describe('Inspector: ScriptStep del catálogo mock', () => {
  it('Code con sangría por Tab, números con límites y dependsOn', async () => {
    const user = userEvent.setup();
    const { step } = setup({ file: 'classify-and-route', select: 'totals' });
    expect(await screen.findByRole('heading', { name: 'totals' })).toBeInTheDocument();
    let dialog = await openEditor(user, 'script');
    let script = within(dialog).getByRole('textbox');
    expect(script).toHaveValue('return { ok: true, input };');
    expect(script).toHaveClass('inspector-mono');
    await user.click(script);
    await user.keyboard('{Control>}{End}{/Control}{Tab}// fin');
    // Hasta que se acepta no se escribe nada en el documento.
    expect(step('totals').properties.script).toBe('return { ok: true, input };');
    await acceptEditor(user);
    expect(step('totals').properties.script).toBe('return { ok: true, input };  // fin');

    // timeoutMs entero; maxHeapMb por debajo del mínimo (8) no se escribe y avisa.
    expect(field('timeoutMs')).toHaveValue('2000');
    await user.clear(field('timeoutMs'));
    await user.type(field('timeoutMs'), '3000');
    expect(step('totals').properties.timeoutMs).toBe(3000);
    await user.type(field('maxHeapMb'), '1');
    expect('maxHeapMb' in step('totals').properties).toBe(false);
    expect(field('maxHeapMb')).toHaveAttribute('aria-invalid', 'true');

    // El script es obligatorio: sin «Quitar» no hay forma de dejarlo ausente al vaciarlo.
    dialog = await openEditor(user, 'script');
    script = within(dialog).getByRole('textbox');
    await user.clear(script);
    await acceptEditor(user);
    expect(step('totals').properties.script).toBe('');
    expect(screen.queryByLabelText('inputSchema')).not.toBeInTheDocument();
  });
});

describe('Inspector: timeout del step (segundos)', () => {
  it('es un entero ≥ 1 con la ayuda en segundos; vacío lo quita; un valor inválido no llega al documento', async () => {
    const user = userEvent.setup();
    const doc: WorkflowDocumentDto = { name: 'w', steps: [{ id: 'g', type: 'GroupStep', properties: { timeout: 3200 }, containers: { steps: [] } }] };
    const { step } = setup({ doc, select: 'g' });
    await screen.findByRole('heading', { name: 'g' });

    expect(field('timeout')).toHaveValue('3200');
    // La ayuda sale en la barra de descripción de la fila enfocada.
    await user.click(field('timeout'));
    expect(screen.getByText(/en segundos/)).toBeInTheDocument();

    await user.clear(field('timeout'));
    // Vacío = sin valor propio: la propiedad desaparece y rige la pestaña «Tiempos».
    expect('timeout' in step('g').properties).toBe(false);

    await user.type(field('timeout'), '90');
    expect(step('g').properties.timeout).toBe(90);

    // 0 y decimales no se escriben y el campo avisa (de «1.5» llega el «1» ya válido, no el 1.5).
    await user.clear(field('timeout'));
    await user.type(field('timeout'), '0');
    expect('timeout' in step('g').properties).toBe(false);
    expect(field('timeout')).toHaveAttribute('aria-invalid', 'true');
    await user.clear(field('timeout'));
    await user.type(field('timeout'), '1.5');
    expect(step('g').properties.timeout).toBe(1);
    expect(field('timeout')).toHaveAttribute('aria-invalid', 'true');
  });
});

describe('Inspector: id', () => {
  it('renombra y actualiza las referencias dependsOn heredadas; la selección sigue al step', async () => {
    const user = userEvent.setup();
    const { step, state } = setup({ file: 'legacy-depends-on', select: 'fetch' });
    await screen.findByRole('heading', { name: 'fetch' });
    const id = field('Id');
    await user.clear(id);
    await user.type(id, 'trae{Enter}');
    expect(step('summarize').dependsOn).toEqual(['trae']);
    expect(step('trae').type).toBe('ScriptStep');
    expect(state.selection).toBe('trae');
    expect(screen.getByRole('heading', { name: 'trae' })).toBeInTheDocument();
    expect(field('Id')).toHaveValue('trae');
  });

  it('rechaza ids repetidos o con «/» sin tocar el documento', async () => {
    const user = userEvent.setup();
    const { step } = setup({ file: 'classify-and-route', select: 'classify' });
    await screen.findByRole('heading', { name: 'classify' });
    const id = field('Id');
    await user.clear(id);
    await user.type(id, 'route');
    expect(id).toHaveAttribute('aria-invalid', 'true');
    expect(screen.getByRole('alert')).toHaveTextContent('Ya existe un step con id «route»');
    await user.keyboard('{Enter}');
    expect(step('classify')).toBeDefined();
    await user.clear(id);
    await user.type(id, 'a/b');
    expect(screen.getByRole('alert')).toHaveTextContent('«/»');
    await user.tab();
    expect(step('classify')).toBeDefined();
    await user.keyboard('{Escape}');
  });
});

describe('Inspector: dependsOn (solo lectura)', () => {
  it('no se edita: un step con dependsOn heredado lo muestra como nota', async () => {
    setup({ file: 'legacy-depends-on', select: 'summarize' });
    await screen.findByRole('heading', { name: 'summarize' });
    expect(screen.queryByRole('group', { name: 'dependsOn' })).not.toBeInTheDocument();
    expect(screen.getByRole('note', { name: 'dependsOn heredado' })).toHaveTextContent('Depende de: fetch — heredado, ver aviso del lienzo.');
  });

  it('sin dependsOn no hay nota', async () => {
    setup({ file: 'classify-and-route', select: 'route' });
    await screen.findByRole('heading', { name: 'route' });
    expect(screen.queryByRole('note', { name: 'dependsOn heredado' })).not.toBeInTheDocument();
  });
});

describe('Inspector: orden del primer nivel', () => {
  it('sin selección lista los steps raíz en orden con subir/bajar', async () => {
    const user = userEvent.setup();
    const { state } = setup({ file: 'classify-and-route' });
    const list = await screen.findByRole('list', { name: 'Primer nivel' });
    const order = () => state.doc.steps.map((s) => s.id);
    await waitFor(() => expect(order()).toEqual(['classify', 'route', 'totals']));
    expect(within(list).getByRole('button', { name: 'Subir classify' })).toBeDisabled();
    expect(within(list).getByRole('button', { name: 'Bajar totals' })).toBeDisabled();
    await user.click(within(list).getByRole('button', { name: 'Bajar classify' }));
    expect(order()).toEqual(['route', 'classify', 'totals']);
    await user.click(within(list).getByRole('button', { name: 'Subir totals' }));
    expect(order()).toEqual(['route', 'totals', 'classify']);
  });
});

describe('Inspector: reubicar con «Mover a…»', () => {
  const moveTo = (user: ReturnType<typeof userEvent.setup>, list: HTMLElement, id: string, label: string) =>
    user.selectOptions(within(list).getByRole('combobox', { name: `Mover ${id} a…` }), label);

  it('sin selección, cada step raíz se puede mover dentro de un contenedor (al final de su lista)', async () => {
    const user = userEvent.setup();
    const { state, step } = setup({ file: 'classify-and-route' });
    const list = await screen.findByRole('list', { name: 'Primer nivel' });
    await waitFor(() => expect(state.doc.steps.map((s) => s.id)).toEqual(['classify', 'route', 'totals']));
    const options = within(within(list).getByRole('combobox', { name: 'Mover classify a…' })).getAllByRole('option').map((o) => o.textContent);
    // En la raíz no se ofrece «Raíz»; sí cada hueco de otros steps, y el propio step y su contenido quedan fuera.
    expect(options).toEqual(['Mover a…', 'route › cases: invoice', 'route › cases: report', 'route › default']);
    await moveTo(user, list, 'classify', 'route › default');
    expect(state.doc.steps.map((s) => s.id)).toEqual(['route', 'totals']);
    expect((step('route').containers!.default as { id: string }[]).map((s) => s.id)).toContain('classify');
  });

  it('un contenedor seleccionado lista sus hijos y deja sacarlos a la raíz', async () => {
    const user = userEvent.setup();
    const { state, step } = setup({ file: 'refine-loop', select: 'refine' });
    const list = await screen.findByRole('list', { name: 'steps' });
    expect(within(within(list).getByRole('combobox', { name: 'Mover improve a…' })).getAllByRole('option').map((o) => o.textContent)).toContain('Raíz');
    await moveTo(user, list, 'improve', 'Raíz');
    expect(state.doc.steps.map((s) => s.id)).toContain('improve');
    expect(step('refine').containers!.steps).toMatchObject([{ id: 'stop' }]);
  });
});

describe('Inspector: contenedores', () => {
  it('lista hijos con id y tag; sube, baja, quita y selecciona', async () => {
    const user = userEvent.setup();
    const { step, state } = setup({ file: 'refine-loop', select: 'refine' });
    const list = await screen.findByRole('list', { name: 'steps' });
    const names = () => within(list).getAllByRole('listitem').map((li) => li.querySelector('.inspector-children__name')?.textContent?.replace(/\s+/g, ' ').trim());
    expect(names()).toEqual(['improve LlmStep', 'stop BreakStep']);
    await user.click(within(list).getByRole('button', { name: 'Bajar improve' }));
    expect(step('refine').containers!.steps).toMatchObject([{ id: 'stop' }, { id: 'improve' }]);
    expect(within(list).getByRole('button', { name: 'Subir stop' })).toBeDisabled();
    await user.click(within(list).getByRole('button', { name: 'Subir improve' }));
    expect(step('refine').containers!.steps).toMatchObject([{ id: 'improve' }, { id: 'stop' }]);
    await user.click(within(list).getByRole('button', { name: 'Quitar stop' }));
    expect(step('refine').containers!.steps).toMatchObject([{ id: 'improve' }]);
    await user.click(within(list).getByRole('button', { name: /^improve/ }));
    expect(state.selection).toBe('improve');
    expect(await screen.findByRole('heading', { name: 'improve' })).toBeInTheDocument();
  });

  it('SwitchStep: propiedad on, claves de cases con alta, renombrado y baja, y default', async () => {
    const user = userEvent.setup();
    const { step } = setup({ file: 'classify-and-route', select: 'route' });
    await screen.findByRole('heading', { name: 'route' });
    expect(field('on *')).toHaveValue('input.type');
    expect(within(screen.getByRole('list', { name: 'default' })).getByText('other')).toBeInTheDocument();

    const invoice = screen.getByRole('group', { name: 'cases: invoice' });
    expect(within(invoice).getByText('extract_invoice')).toBeInTheDocument();

    // Alta.
    await user.type(screen.getByLabelText('Nueva clave'), 'refund');
    await user.click(screen.getByRole('button', { name: 'Añadir clave' }));
    expect(Object.keys(step('route').containers!.cases as object)).toEqual(['invoice', 'report', 'refund']);
    // Duplicada sin mayúsculas: avisa y no deja añadir.
    await user.type(screen.getByLabelText('Nueva clave'), 'INVOICE');
    expect(screen.getByRole('alert')).toHaveTextContent('ya existe');
    expect(screen.getByRole('button', { name: 'Añadir clave' })).toBeDisabled();
    await user.clear(screen.getByLabelText('Nueva clave'));

    // Renombrado: conserva el contenido.
    const keyInput = within(invoice).getByLabelText('Clave');
    await user.clear(keyInput);
    await user.type(keyInput, 'factura{Enter}');
    expect(Object.keys(step('route').containers!.cases as object)).toEqual(['factura', 'report', 'refund']);
    expect((step('route').containers!.cases as Record<string, StepNodeDto[]>).factura).toMatchObject([{ id: 'extract_invoice' }]);

    // Baja: quita la clave y sus steps.
    await user.click(screen.getByRole('button', { name: 'Quitar clave refund' }));
    expect(Object.keys(step('route').containers!.cases as object)).toEqual(['factura', 'report']);
    await user.click(screen.getByRole('button', { name: 'Quitar clave report' }));
    expect(Object.keys(step('route').containers!.cases as object)).toEqual(['factura']);
  });
});

describe('Inspector: workflow sin selección', () => {
  it('edita el nombre y resume steps y errores; un error lleva al step', async () => {
    const user = userEvent.setup();
    const doc: WorkflowDocumentDto = {
      name: 'mi-flujo',
      steps: [
        { id: 'a', type: 'ScriptStep', dependsOn: ['ghost'], properties: {} },
        { id: 'g', properties: {}, containers: { steps: [{ id: 'g1', type: 'BreakStep', properties: {} }] } },
      ],
    };
    const { state } = setup({ doc });
    const name = await screen.findByLabelText('Nombre');
    await waitFor(() => expect(name).toHaveValue('mi-flujo'));
    expect(screen.getByText(/3 steps \(2 de primer nivel\)/)).toBeInTheDocument();
    await user.type(name, '-2');
    expect(state.doc.name).toBe('mi-flujo-2');

    const region = screen.getByRole('region', { name: 'Errores del workflow' });
    expect(within(region).getByRole('heading', { name: '1 error' })).toBeInTheDocument();
    await user.click(within(region).getByRole('button', { name: /depende de «ghost»/ }));
    expect(state.selection).toBe('a');
    expect(await screen.findByRole('heading', { name: 'a' })).toBeInTheDocument();
  });

  it('sin errores lo dice', async () => {
    setup({ file: 'refine-loop' });
    expect(await screen.findByText('Sin errores de validación.')).toBeInTheDocument();
  });
});

describe('Inspector: errores de validación del step', () => {
  it('muestra los errores del step al que apuntan (el ciclo se atribuye a su primer step)', async () => {
    const doc: WorkflowDocumentDto = {
      name: 'w',
      steps: [
        { id: 'a', type: 'ScriptStep', dependsOn: ['b'], properties: {} },
        { id: 'b', type: 'ScriptStep', dependsOn: ['a'], properties: {} },
        { id: 'c', type: 'ScriptStep', properties: {} },
      ],
    };
    setup({ doc, select: 'a' });
    await screen.findByRole('heading', { name: 'a' });
    const list = screen.getByRole('list', { name: 'Errores de validación' });
    expect(within(list).getAllByRole('alert')).toHaveLength(1);
    expect(list).toHaveTextContent('ciclo de dependencias');
  });
});
