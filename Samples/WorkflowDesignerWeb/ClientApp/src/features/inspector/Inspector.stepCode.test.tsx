// El código de un step de código (ScriptStep / CSharpStep) se edita en el mismo diálogo que los hooks: «Editar código…» en el Inspector (o «…» en
// la fila): ayuda acoplada del tema `step.<Tipo>` («Ayuda» y F1), «Comprobar» (propuesta `/code/check-step`) con marcas, avisos de bloqueo y un
// solo paso de deshacer por edición aceptada.
import { act, render, screen, waitFor, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { useEffect, useRef } from 'react';
import { beforeEach, describe, expect, it, vi } from 'vitest';
import { ApiError } from '../../api/client';
import { createMockApi, type MockApi, type MockApiOptions } from '../../api/mock';
import type { StepNodeDto, WorkflowDocumentDto } from '../../api/types';
import { AppProviders } from '../../app/providers';
import { findStep } from '../../domain';
import { useCatalog, useEnvironment, usePackages, useWorkflow } from '../../state';
import { PackagePrompts } from '../packages/PackagePrompts';
import { Inspector } from './Inspector';

const FIRST = 'classify-and-route';
const script: StepNodeDto = { id: 'calc', type: 'ScriptStep', properties: { script: 'return 1;' } };
const csharp: StepNodeDto = { id: 'norm', type: 'CSharpStep', properties: { code: 'return call.Ok(1);' } };

type Workflow = ReturnType<typeof useWorkflow>;

function Boot({ doc, select }: { doc: WorkflowDocumentDto; select: string }) {
  const { actions } = useWorkflow();
  const { open, current } = usePackages();
  const catalog = useCatalog();
  const env = useEnvironment();
  const started = useRef(false);
  useEffect(() => {
    void open(FIRST);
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

async function mount(step: StepNodeDto, options: { api?: MockApiOptions } = {}) {
  const api: MockApi = createMockApi({ latencyMs: 0, eventDelayMs: 0, ...options.api });
  const doc: WorkflowDocumentDto = { name: 'doc', steps: [step] };
  const probe: { workflow: Workflow | null } = { workflow: null };
  const Probe = () => {
    probe.workflow = useWorkflow();
    return null;
  };
  render(
    <AppProviders api={api}>
      <Boot doc={doc} select={step.id} />
      <Probe />
      <Inspector />
      <PackagePrompts />
    </AppProviders>,
  );
  const user = userEvent.setup();
  await screen.findByRole('region', { name: 'Código del step' });
  return { api, user, probe, step: () => findStep(probe.workflow!.document, step.id) as StepNodeDto };
}

const dialog = () => within(screen.getByRole('dialog'));
const openFromSection = async (user: ReturnType<typeof userEvent.setup>) => {
  await user.click(await screen.findByRole('button', { name: 'Editar código…' }));
  return dialog();
};

beforeEach(() => window.localStorage.clear());

describe('Inspector: el código de un step se edita en el diálogo de los hooks', () => {
  it('ScriptStep: «Editar código…» abre el diálogo de JavaScript con el código, y la vista previa se queda en el Inspector', async () => {
    const { user } = await mount(script);
    expect(screen.getByLabelText('Vista previa del código')).toHaveTextContent('return 1;');
    const d = await openFromSection(user);
    expect(screen.getByRole('dialog')).toHaveClass('hook-dialog');
    expect(screen.getByRole('dialog')).toHaveAccessibleName(/Código de «calc» \(JavaScript\)/);
    const editor = (await d.findByLabelText('script')) as HTMLTextAreaElement;
    expect(editor).toHaveAttribute('data-language', 'javascript');
    expect(editor.value).toBe('return 1;');
    expect(d.getByRole('button', { name: 'Comprobar' })).toBeInTheDocument();
  });

  it('CSharpStep: abre el de C#, y también lo abre el «…» de la fila del código', async () => {
    const { user } = await mount(csharp);
    await user.click(await screen.findByRole('button', { name: 'Editar code' }));
    const d = dialog();
    expect(screen.getByRole('dialog')).toHaveAccessibleName(/Código de «norm» \(C#\)/);
    expect(((await d.findByLabelText('code')) as HTMLTextAreaElement).value).toBe('return call.Ok(1);');
  });

  it('pide la ayuda del tema de su tipo: step.ScriptStep', async () => {
    const js = await mount(script);
    const spy = vi.spyOn(js.api, 'getHelp');
    const d = await openFromSection(js.user);
    expect(await d.findByRole('heading', { name: 'ScriptStep (JavaScript)' })).toBeInTheDocument();
    expect(spy).toHaveBeenCalledWith('step.ScriptStep');
  });

  it('pide la ayuda del tema de su tipo: step.CSharpStep', async () => {
    const cs = await mount(csharp);
    const spy = vi.spyOn(cs.api, 'getHelp');
    const d = await openFromSection(cs.user);
    expect(await d.findByRole('heading', { name: 'CSharpStep (C#)' })).toBeInTheDocument();
    expect(spy).toHaveBeenCalledWith('step.CSharpStep');
  });

  it('un tema de ayuda que no existe (404) enseña el aviso de siempre', async () => {
    const { api, user } = await mount(script);
    vi.spyOn(api, 'getHelp').mockRejectedValue(new ApiError(404, 'no existe'));
    const d = await openFromSection(user);
    expect(await d.findByText(/No se pudo leer la ayuda: no existe/)).toBeInTheDocument();
  });

  it('«Ayuda» oculta el panel y se recuerda (la misma clave que los hooks); F1 lo muestra y lo enfoca', async () => {
    const { user } = await mount(script);
    let d = await openFromSection(user);
    expect(await d.findByRole('region', { name: 'Ayuda' })).toBeInTheDocument();
    expect(d.getByRole('button', { name: 'Ayuda' })).toHaveAttribute('aria-pressed', 'true');
    await user.click(d.getByRole('button', { name: 'Ayuda' }));
    expect(d.queryByRole('region', { name: 'Ayuda' })).toBeNull();
    expect(window.localStorage.getItem('wd.hookCode.help')).toBe('0');
    await user.click(d.getByRole('button', { name: 'Cancelar' }));

    d = await openFromSection(user);
    expect(d.getByRole('button', { name: 'Ayuda' })).toHaveAttribute('aria-pressed', 'false');
    await user.click(await d.findByLabelText('script'));
    await act(async () => {
      await user.keyboard('{F1}');
    });
    expect(await d.findByRole('region', { name: 'Ayuda' })).toBeInTheDocument();
    await waitFor(() => expect(document.activeElement).toBe(d.getByRole('complementary', { name: 'Panel de ayuda' })));
  });

  it('Aceptar escribe el código en el step (un solo paso de deshacer) y deshacer lo revierte; Cancelar no toca nada', async () => {
    const { user, probe, step } = await mount(script);
    let d = await openFromSection(user);
    let editor = (await d.findByLabelText('script')) as HTMLTextAreaElement;
    await user.type(editor, ' // a');
    await user.type(editor, 'b');
    expect(step().properties.script).toBe('return 1;');
    await user.click(d.getByRole('button', { name: 'Cancelar' }));
    expect(step().properties.script).toBe('return 1;');
    expect(probe.workflow!.canUndo).toBe(false);

    d = await openFromSection(user);
    editor = (await d.findByLabelText('script')) as HTMLTextAreaElement;
    await user.type(editor, ' // a');
    await user.type(editor, 'b');
    await user.click(d.getByRole('button', { name: 'Aceptar' }));
    expect(step().properties.script).toBe('return 1; // ab');
    expect(screen.getByLabelText('Vista previa del código')).toHaveTextContent('return 1; // ab');
    act(() => probe.workflow!.actions.undo());
    expect(step().properties.script).toBe('return 1;');
    expect(probe.workflow!.canUndo).toBe(false);
  });

  it('JavaScript: «Comprobar» manda el cuerpo del step a /code/check-step y lista y marca los errores', async () => {
    const { api, user } = await mount(script);
    const spy = vi.spyOn(api, 'checkStepCode');
    const d = await openFromSection(user);
    const editor = (await d.findByLabelText('script')) as HTMLTextAreaElement;
    await user.click(editor);
    await user.keyboard('{Control>}{End}{/Control}');
    await user.type(editor, '\nnope');
    await user.click(d.getByRole('button', { name: 'Comprobar' }));
    const problems = await d.findByRole('list', { name: 'Problemas del código' });
    expect(spy).toHaveBeenLastCalledWith(expect.any(String), { language: 'javascript', stepType: 'ScriptStep', stepId: 'calc', text: 'return 1;\nnope' }, expect.anything());
    expect(within(problems).getByRole('button', { name: /^Línea 2, columna 1: Falla al cargar/ })).toBeInTheDocument();
    expect(d.getByRole('status')).toHaveTextContent('1 error');
  });

  it('C#: se comprueba solo un segundo después de abrir/escribir, con language csharp', async () => {
    const { api, user } = await mount(csharp);
    const spy = vi.spyOn(api, 'checkStepCode');
    const d = await openFromSection(user);
    await waitFor(() => expect(d.getByRole('status')).toHaveTextContent('Sin errores'), { timeout: 3000 });
    expect(spy).toHaveBeenCalledWith(expect.any(String), { language: 'csharp', stepType: 'CSharpStep', stepId: 'norm', text: 'return call.Ok(1);' }, expect.anything());
  });

  it('un servidor sin /code/check-step (404): esconde «Comprobar» y dice por qué', async () => {
    const { api, user } = await mount(script);
    vi.spyOn(api, 'checkStepCode').mockRejectedValue(new ApiError(404, 'Not found'));
    const d = await openFromSection(user);
    await waitFor(() => expect(d.getByRole('status')).toHaveTextContent(/no comprueba el código de un step/), { timeout: 3000 });
    expect(d.queryByRole('button', { name: 'Comprobar' })).toBeNull();
  });

  it('el botón «Línea N» de los errores de «Compilar» abre el diálogo y selecciona la línea en su editor', async () => {
    const { user } = await mount({ id: 'norm', type: 'CSharpStep', properties: { code: 'var a = 1;\nreturn call.Ok(nope);' } });
    await user.click(await screen.findByRole('button', { name: 'Compilar' }));
    const list = await screen.findByRole('list', { name: 'Errores del compilador' });
    await user.click(within(list).getByRole('button', { name: 'Línea 2, columna 16' }));
    const editor = (await dialog().findByLabelText('code')) as HTMLTextAreaElement;
    await waitFor(() => expect(editor.selectionStart).toBe('var a = 1;\n'.length + 15));
  });

  it('el C# de un paquete sin confiar: aviso con el motivo y «Confiar…», editor bloqueado', async () => {
    const cs = await mount(csharp, { api: { untrusted: [FIRST] } });
    const d = await openFromSection(cs.user);
    expect(await d.findByText(/no es de confianza/)).toBeInTheDocument();
    expect(await d.findByLabelText('code')).toBeDisabled();
    expect(d.getByRole('button', { name: 'Confiar…' })).toBeInTheDocument();
  });

  it('JavaScript en un paquete sin confiar se edita sin aviso', async () => {
    const js = await mount(script, { api: { untrusted: [FIRST] } });
    const d = await openFromSection(js.user);
    expect(await d.findByLabelText('script')).not.toBeDisabled();
    expect(d.queryByText(/no es de confianza/)).toBeNull();
  });
});
