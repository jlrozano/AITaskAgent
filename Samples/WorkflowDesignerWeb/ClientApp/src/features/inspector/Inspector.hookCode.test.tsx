// Diálogo de código de un hook (doble clic o «…» en un slot de «Hooks»), desde 2026-10-24: un slot libre abre ya el `shared.cs` (o la librería
// JS) completo con el stub insertado y editable; el nombre renombra el stub; un stub que ya había del slot se reutiliza; el editor bloqueado
// dice por qué y qué lo desbloquea; la ayuda está acoplada a la derecha; «Comprobar» compila sin guardar (y solo, tras dejar de escribir).
import { act, render, screen, waitFor, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { useEffect, useRef } from 'react';
import { beforeEach, describe, expect, it } from 'vitest';
import { createMockApi, type MockApi, type MockApiOptions } from '../../api/mock';
import { mockPackageId } from '../../api/mockPackages';
import type { HookSlotDto, StepNodeDto, WorkflowDocumentDto } from '../../api/types';
import { AppProviders } from '../../app/providers';
import { findStep } from '../../domain';
import { useCatalog, useEnvironment, usePackages, useWorkflow } from '../../state';
import { PackagePrompts } from '../packages/PackagePrompts';
import { HookCodeDialog } from './HookCodeDialog';
import { codeLockOf } from './HookCodeParts';
import { Inspector } from './Inspector';

const FIRST = 'classify-and-route';
const calc: StepNodeDto = { id: 'calc', type: 'ScriptStep', properties: { script: 'return 1;' } };
const SHARED_LABEL = 'C# compartido (csharp/shared.cs)';

function Boot({ doc }: { doc: WorkflowDocumentDto }) {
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
    actions.select('calc');
  }, [ready, actions, current, doc]);
  return null;
}

async function mount(options: { step?: StepNodeDto; shared?: string; scripts?: Record<string, string>; api?: MockApiOptions } = {}) {
  const step = options.step ?? calc;
  const api: MockApi = createMockApi({ latencyMs: 0, eventDelayMs: 0, ...options.api });
  if (options.shared !== undefined || options.scripts !== undefined) await api.openPackage(mockPackageId(FIRST));
  if (options.shared !== undefined) await api.saveSharedCSharp(mockPackageId(FIRST), options.shared);
  for (const [name, text] of Object.entries(options.scripts ?? {})) await api.savePackageScript(mockPackageId(FIRST), name, text);
  const doc: WorkflowDocumentDto = { name: 'doc', steps: [step] };
  const state = { current: doc };
  const Probe = () => {
    state.current = useWorkflow().document;
    return null;
  };
  render(
    <AppProviders api={api}>
      <Boot doc={doc} />
      <Probe />
      <Inspector />
      <PackagePrompts />
    </AppProviders>,
  );
  const user = userEvent.setup();
  await user.click(await screen.findByRole('tab', { name: 'Hooks' }));
  await screen.findByRole('treegrid', { name: 'Hooks' });
  return { api, user, step: () => findStep(state.current, step.id) as StepNodeDto };
}

const slotRow = (name: string) => document.querySelector<HTMLElement>(`[data-slot="${name}"]`)!;
const codeDialog = () => within(screen.getAllByRole('dialog').at(-1)!);
const area = async (label = SHARED_LABEL) => (await codeDialog().findByLabelText(label)) as HTMLTextAreaElement;

async function openSlot(user: ReturnType<typeof userEvent.setup>, slot: string) {
  await user.click(within(slotRow(slot)).getByRole('button', { name: `Código de ${slot}` }));
  return within(await screen.findByRole('dialog'));
}

beforeEach(() => {
  window.localStorage.clear();
});

describe('Inspector: código de un hook en «Hooks» (editable desde el principio)', () => {
  it('slot libre: abre shared.cs completo con el stub ya insertado y editable; Aceptar lo guarda y lo enlaza', async () => {
    const { api, user, step } = await mount();
    await user.dblClick(within(slotRow('postProcess')).getByText('postProcess'));
    const d = within(await screen.findByRole('dialog'));
    const editor = await area();
    await waitFor(() => expect(editor.value).toContain('public static Task calc_PostProcess(PostProcessArgs args)'));
    expect(editor).not.toBeDisabled();
    expect(editor).not.toHaveAttribute('readonly');
    expect(d.queryByLabelText('Vista previa del stub')).toBeNull();
    expect(d.queryByRole('button', { name: /Crear stub/ })).toBeNull();
    expect(d.getByLabelText(/Nombre del método/)).toHaveValue('calc_PostProcess');
    // La cabecera del servidor va delante del método (solo la estructura de args); sin next.
    expect(editor.value).toContain('public static class Hooks');
    expect(editor.value).toContain('// args: PostProcessArgs\n        //   Step: StepBase — solo lectura'.replace(/ {8}/, '    '));
    expect(editor.value).toContain('//   Result: IStepResult — lectura/escritura');
    expect(editor.value).not.toContain('next');
    expect(editor.value).toContain('return Task.CompletedTask;');
    // Se escribe en el editor sin pasos previos.
    await user.type(editor, '// mío');
    expect(editor.value).toContain('// mío');
    // Aún no está guardado ni enlazado.
    expect(step().hooks).toBeUndefined();
    expect((await api.getSharedCSharp(mockPackageId(FIRST))).text).toBeNull();

    await user.click(d.getByRole('button', { name: 'Aceptar y enlazar' }));
    await waitFor(() => expect(screen.queryByRole('dialog')).toBeNull());
    expect(step().hooks).toEqual({ postProcess: 'Hooks.calc_PostProcess' });
    const saved = (await api.getSharedCSharp(mockPackageId(FIRST))).text!;
    expect(saved).toContain('calc_PostProcess(PostProcessArgs args');
    expect(saved).toContain('// mío');
    await waitFor(() => expect(within(slotRow('postProcess')).getByRole('combobox')).toHaveValue('Hooks.calc_PostProcess'));
  });

  it('el nombre del método renombra el stub insertado; uno inválido o repetido se explica y no deja aceptar', async () => {
    const { user, step } = await mount({ shared: 'public static class Hooks\n{\n    public static void calc_PostProcess() { }\n}\n' });
    const d = await openSlot(user, 'postProcess');
    const name = await d.findByLabelText(/Nombre del método/);
    await waitFor(() => expect(name).toHaveValue('calc_PostProcess2'));
    const editor = await area();
    expect(editor.value).toContain('Task calc_PostProcess2(PostProcessArgs args)');

    await user.clear(name);
    await user.type(name, 'Limpia');
    expect(editor.value).toContain('Task Limpia(PostProcessArgs args)');
    expect(editor.value).not.toContain('calc_PostProcess2');

    await user.clear(name);
    await user.type(name, '1mal');
    expect(d.getByRole('alert')).toHaveTextContent('identificador');
    expect(d.getByRole('button', { name: 'Aceptar y enlazar' })).toBeDisabled();
    await user.clear(name);
    await user.type(name, 'calc_PostProcess');
    expect(d.getByRole('alert')).toHaveTextContent('Ya hay un método');
    expect(d.getByRole('button', { name: 'Aceptar y enlazar' })).toBeDisabled();

    await user.clear(name);
    await user.type(name, 'Final');
    await user.click(d.getByRole('button', { name: 'Aceptar y enlazar' }));
    await waitFor(() => expect(screen.queryByRole('dialog')).toBeNull());
    expect(step().hooks).toEqual({ postProcess: 'Hooks.Final' });
  });

  it('si la unidad ya tiene un stub de ese slot, abre ese y lo enlaza sin insertar otro', async () => {
    const shared = 'public static class Hooks\n{\n    [Hook]\n    public static Task calc_PostProcess(PostProcessArgs args)\n    {\n        return Task.CompletedTask;\n    }\n}\n';
    const { api, user, step } = await mount({ shared });
    const d = await openSlot(user, 'postProcess');
    expect(await d.findByText(/ya tiene un método para este slot/)).toBeInTheDocument();
    const editor = await area();
    expect(editor.value).toBe(shared);
    expect(d.queryByLabelText(/Nombre del método/)).toBeNull();
    await user.click(d.getByRole('button', { name: 'Aceptar y enlazar' }));
    await waitFor(() => expect(screen.queryByRole('dialog')).toBeNull());
    expect(step().hooks).toEqual({ postProcess: 'Hooks.calc_PostProcess' });
    expect((await api.getSharedCSharp(mockPackageId(FIRST))).text).toBe(shared);
  });

  it('con un hook de la unidad enlazado, abre el código posicionado en su método', async () => {
    const shared = 'public static class Hooks\n{\n    public static string Otro = "x";\n\n    [Hook]\n    public static Task Mine(PostProcessArgs args) => Task.CompletedTask;\n}\n';
    const { user } = await mount({ shared, step: { ...calc, hooks: { postProcess: 'Hooks.Mine' } } });
    await user.click(within(slotRow('postProcess')).getByRole('button', { name: 'Código de postProcess' }));
    const editor = await area();
    await waitFor(() => expect(editor.selectionStart).toBe(shared.indexOf('    [Hook]')));
    expect(editor.value).toBe(shared);
  });

  it('un hook enlazado que la unidad declara pero no registra (no compila) abre su código, no un stub nuevo', async () => {
    const shared = 'public static class Hooks\n{\n    [Hook]\n    public static Task Mine(PostProcessArgs args) => Task.CompletedTask;\n';
    const { user } = await mount({ shared, step: { ...calc, hooks: { postProcess: 'Hooks.Mine' } } });
    const d = await openSlot(user, 'postProcess');
    const editor = await area();
    await waitFor(() => expect(editor.value).toBe(shared));
    expect(editor).not.toBeDisabled();
    expect(d.queryByLabelText(/Nombre del método/)).toBeNull();
    await waitFor(() => expect(editor.selectionStart).toBe(shared.indexOf('    [Hook]')));
  });

  it('un hook de otro origen enseña su firma y origen en solo lectura, sin editor', async () => {
    const { user } = await mount({ step: { ...calc, hooks: { postProcess: 'Audit.Tag' } } });
    await waitFor(() => expect(within(slotRow('postProcess')).getByRole('option', { name: 'Audit.Tag' })).toBeInTheDocument());
    const d = await openSlot(user, 'postProcess');
    expect(await d.findByText(/no es de la unidad C# del paquete/)).toBeInTheDocument();
    expect(d.getByText('host')).toBeInTheDocument();
    expect(d.queryByLabelText(SHARED_LABEL)).toBeNull();
  });

  it('un slot de LLM: el stub insertado importa el espacio de nombres de sus tipos y no deja global::', async () => {
    const { user } = await mount({ step: { id: 'calc', type: 'LlmStep', properties: { userPrompt: 'hi' } } });
    const d = await openSlot(user, 'onToolLimit');
    const editor = await area();
    await waitFor(() => expect(editor.value).toContain('public static Task<ToolLimitDecision> calc_OnToolLimit(ToolLimitArgs args)'));
    expect(editor.value.startsWith('using AITaskAgent.LLM.Steps;\n')).toBe(true);
    expect(editor.value).not.toContain('global::');
    expect(d.queryByText(/no lo referencia la unidad C#/)).toBeNull();
  });

  it('Cancelar no guarda ni enlaza nada', async () => {
    const { api, user, step } = await mount();
    await user.dblClick(within(slotRow('onFinalize')).getByText('onFinalize'));
    const d = within(await screen.findByRole('dialog'));
    await waitFor(async () => expect((await area()).value).toContain('calc_OnFinalize'));
    await user.click(d.getByRole('button', { name: 'Cancelar' }));
    expect(screen.queryByRole('dialog')).toBeNull();
    expect(step().hooks).toBeUndefined();
    expect((await api.getSharedCSharp(mockPackageId(FIRST))).text).toBeNull();
  });
});

describe('Inspector: editor bloqueado, con el motivo y la acción', () => {
  it('codeLockOf: sin paquete, solo lectura y C# sin confianza; JavaScript no pide confianza', () => {
    expect(codeLockOf(null, 'csharp', true)).toEqual({ kind: 'noPackage' });
    expect(codeLockOf({ readOnly: true, lockedBy: 'cli' }, 'javascript', true)).toEqual({ kind: 'readOnly', lockedBy: 'cli' });
    expect(codeLockOf({ readOnly: false }, 'csharp', false)).toEqual({ kind: 'untrusted' });
    expect(codeLockOf({ readOnly: false }, 'javascript', false)).toBeNull();
    expect(codeLockOf({ readOnly: false }, 'csharp', true)).toBeNull();
  });

  it('paquete de solo lectura: aviso arriba con el motivo, editor sin edición y Aceptar apagado', async () => {
    const { user } = await mount({ api: { locked: [FIRST] } });
    const d = await openSlot(user, 'postProcess');
    const notice = await d.findByText(/abierto en solo lectura/);
    expect(notice.closest('[data-lock="readOnly"]')).toHaveAttribute('role', 'alert');
    expect(notice.closest('[data-lock]')).toHaveTextContent(/vuelve a abrir el paquete/);
    const editor = await area();
    expect(editor).toBeDisabled();
    expect(d.getByRole('button', { name: 'Aceptar y enlazar' })).toBeDisabled();
  });

  it('paquete sin confiar: aviso con «Confiar…»; al confiar el editor se desbloquea con el stub ya puesto', async () => {
    const { user } = await mount({ shared: 'public static class Hooks { }\n', api: { untrusted: [FIRST] } });
    const d = await openSlot(user, 'postProcess');
    expect(await d.findByText(/no es de confianza/)).toBeInTheDocument();
    const editor = await area();
    expect(editor).toBeDisabled();
    await waitFor(() => expect(editor.value).toContain('calc_PostProcess'));
    await user.click(d.getByRole('button', { name: 'Confiar…' }));
    const trust = await screen.findByRole('dialog', { name: /Confiar en/ });
    await user.click(within(trust).getByRole('button', { name: 'Confiar y ejecutar' }));
    await waitFor(() => expect(editor).not.toBeDisabled());
    expect(d.queryByText(/no es de confianza/)).toBeNull();
    await user.type(editor, '// ya');
    expect(editor.value).toContain('// ya');
  });

  it('sin paquete abierto: lo dice y cómo resolverlo, y enseña el stub en solo lectura', async () => {
    const api = createMockApi({ latencyMs: 0, eventDelayMs: 0 });
    const slot: HookSlotDto = { name: 'onFinalize', signature: 'Func<FinalizeArgs, Task>', description: 'Al final.', returnType: 'Task', parameters: [{ type: 'FinalizeArgs', name: 'args' }] };
    render(
      <AppProviders api={api}>
        <HookCodeDialog slot={slot} baseName="calc" onClose={() => undefined} />
      </AppProviders>,
    );
    const d = within(await screen.findByRole('dialog'));
    const notice = await d.findByText(/No hay ningún paquete abierto/);
    expect(notice.closest('[data-lock]')).toHaveTextContent(/Abre o crea un paquete/);
    const preview = d.getByLabelText('Vista previa del stub') as HTMLTextAreaElement;
    expect(preview).toHaveAttribute('readonly');
    expect(preview.value).toContain('calc_OnFinalize(FinalizeArgs args)');
  });
});

describe('Inspector: «Comprobar» compila sin guardar', () => {
  it('el botón da «Sin errores» o la lista de errores con línea y columna; el error lleva a su línea', async () => {
    const { api, user } = await mount();
    const d = await openSlot(user, 'onFinalize');
    const editor = await area();
    await waitFor(() => expect(editor.value).toContain('calc_OnFinalize'));
    await user.click(d.getByRole('button', { name: 'Comprobar' }));
    await waitFor(() => expect(d.getByRole('status')).toHaveTextContent('Sin errores'));

    await user.click(editor);
    await user.keyboard('{Control>}{End}{/Control}');
    await user.type(editor, '\n// nope');
    await user.click(d.getByRole('button', { name: 'Comprobar' }));
    const problems = await d.findByRole('list', { name: 'Problemas del código' });
    const line = editor.value.split('\n').length;
    const item = within(problems).getByRole('button', { name: new RegExp(`^Línea ${line}, columna 4: CS0103`) });
    expect(d.getByRole('status')).toHaveTextContent('1 error');
    await user.click(item);
    expect(editor.selectionStart).toBe(editor.value.lastIndexOf('\n') + 4);
    // Comprobar no guarda nada.
    expect((await api.getSharedCSharp(mockPackageId(FIRST))).text).toBeNull();
  });

  it('se comprueba solo un segundo después de dejar de escribir', async () => {
    const { user } = await mount();
    const d = await openSlot(user, 'onFinalize');
    const editor = await area();
    await waitFor(() => expect(d.getByRole('status')).toHaveTextContent('Sin errores'), { timeout: 3000 });
    await user.type(editor, '{{');
    expect(d.getByRole('status')).toHaveTextContent(/ha cambiado/);
    await waitFor(() => expect(d.getByRole('status')).toHaveTextContent('1 error'), { timeout: 3000 });
  });
});

describe('Inspector: hooks y validadores en JavaScript, stubs de validadores y ayuda', () => {
  const radio = (row: HTMLElement, label: string, name: 'C#' | 'JS') => within(within(row).getByRole('radiogroup', { name: label })).getByRole('radio', { name });

  it('JS en un slot: la función ya está en una librería nueva, editable; el nombre la renombra; Aceptar guarda y enlaza js:', async () => {
    const { api, user, step } = await mount();
    await user.click(radio(slotRow('postProcess'), 'Lenguaje de postProcess', 'JS'));
    const d = await openSlot(user, 'postProcess');
    const editor = await area('Librería JavaScript (scripts/hooks.js)');
    await waitFor(() => expect(editor.value).toContain('exports.calc_postProcess = function (args) {\n};'));
    expect(editor.value.startsWith('// args\n//   step: { name: string } — solo lectura')).toBe(true);
    expect(editor.value).toContain('//   result: JSON — lectura/escritura');
    expect(editor).not.toBeDisabled();
    expect(d.queryByLabelText('Vista previa del stub')).toBeNull();

    const name = d.getByLabelText('Nombre de la función');
    await user.clear(name);
    await user.type(name, 'retoca');
    expect(editor.value).toContain('exports.retoca = function (args)');
    await user.click(d.getByRole('button', { name: 'Aceptar y enlazar' }));
    await waitFor(() => expect(screen.queryByRole('dialog')).toBeNull());
    expect(step().hooks).toEqual({ postProcess: 'js:hooks.retoca' });
    const scripts = await api.getPackageScripts(mockPackageId(FIRST));
    expect(scripts.libraries.find((l) => l.name === 'hooks')?.text).toContain('exports.retoca');
  });

  it('JS: una función de una librería del paquete se abre en su librería; uno nuevo va a esa librería y un nombre repetido no deja aceptar', async () => {
    const { user } = await mount({ step: { ...calc, hooks: { onFinalize: 'js:util.fin' } }, scripts: { util: '// util\nexports.fin = function (args) {\n  args.vars.fin = true;\n};\n' } });
    let d = await openSlot(user, 'onFinalize');
    const util = await area('Librería JavaScript (scripts/util.js)');
    await waitFor(() => expect(util.value).toContain('args.vars.fin = true'));
    await user.click(d.getAllByRole('button', { name: 'Cerrar' }).at(-1)!);
    await waitFor(() => expect(screen.queryByRole('dialog')).toBeNull());

    await user.click(radio(slotRow('postProcess'), 'Lenguaje de postProcess', 'JS'));
    d = await openSlot(user, 'postProcess');
    const editor = await area('Librería JavaScript (scripts/util.js)');
    await waitFor(() => expect(editor.value).toContain('exports.calc_postProcess = function (args)'));
    expect(editor.value).toContain('exports.fin =');
    const name = d.getByLabelText('Nombre de la función');
    await user.clear(name);
    await user.type(name, 'fin');
    expect(d.getByRole('alert')).toHaveTextContent('ya exporta');
    expect(d.getByRole('button', { name: 'Aceptar y enlazar' })).toBeDisabled();
  });

  it('JS: «Comprobar» compila la librería del editor y exige la función enlazada', async () => {
    const { user } = await mount();
    await user.click(radio(slotRow('onFinalize'), 'Lenguaje de onFinalize', 'JS'));
    const d = await openSlot(user, 'onFinalize');
    const editor = await area('Librería JavaScript (scripts/hooks.js)');
    await waitFor(() => expect(editor.value).toContain('exports.calc_onFinalize'));
    await user.click(d.getByRole('button', { name: 'Comprobar' }));
    await waitFor(() => expect(d.getByRole('status')).toHaveTextContent('Sin errores'));
    await user.type(editor, '(');
    await user.click(d.getByRole('button', { name: 'Comprobar' }));
    expect(await d.findByRole('list', { name: 'Problemas del código' })).toHaveTextContent('SyntaxError');
  });

  it('«Crear stub» de validators en C#: el método [Validator] ya insertado, y se añade a la lista', async () => {
    const { api, user, step } = await mount();
    await user.click(within(document.querySelector<HTMLElement>('[data-list="validators"]')!).getByRole('button', { name: 'Editar validators' }));
    await user.click(screen.getByRole('button', { name: 'Crear stub' }));
    const d = within(await screen.findByRole('dialog', { name: 'Validador (C#)' }));
    const editor = (await d.findByLabelText(SHARED_LABEL)) as HTMLTextAreaElement;
    await waitFor(() => expect(editor.value).toContain('public static Task<(bool IsValid, string? Error)> calc_Validator(ValidateArgs args)'));
    expect(editor.value).toContain('// args: ValidateArgs');
    await user.click(d.getByRole('button', { name: 'Aceptar y enlazar' }));
    await waitFor(() => expect(screen.queryByRole('dialog', { name: 'Validador (C#)' })).toBeNull());
    expect((await api.getSharedCSharp(mockPackageId(FIRST))).text).toContain('[Validator(');
    const list = within(screen.getByRole('dialog', { name: 'validators' }));
    expect(list.getByText(/Hooks\.calc_Validator/)).toBeInTheDocument();
    await user.click(list.getByRole('button', { name: 'Aceptar' }));
    expect(step().validators).toEqual(['Hooks.calc_Validator']);
  });

  it('«Crear stub» de resultValidators en JavaScript: la función devuelve true y se enlaza como js:', async () => {
    const { user, step } = await mount();
    await user.click(within(document.querySelector<HTMLElement>('[data-list="resultValidators"]')!).getByRole('button', { name: 'Editar resultValidators' }));
    await user.click(within(screen.getByRole('radiogroup', { name: 'Lenguaje de resultValidators' })).getByRole('radio', { name: 'JS' }));
    await user.click(screen.getByRole('button', { name: 'Crear stub' }));
    const d = within(await screen.findByRole('dialog', { name: 'Validador de resultado (JavaScript)' }));
    const editor = (await d.findByLabelText('Librería JavaScript (scripts/hooks.js)')) as HTMLTextAreaElement;
    await waitFor(() =>
      expect(editor.value).toBe('// args\n//   result: JSON — solo lectura\n//   vars: objeto — lectura/escritura\nexports.calc_resultValidator = function (args) {\n  return true;\n};\n'),
    );
    await user.click(d.getByRole('button', { name: 'Aceptar y enlazar' }));
    const list = within(await screen.findByRole('dialog', { name: 'resultValidators' }));
    await waitFor(() => expect(list.getByText(/js:hooks\.calc_resultValidator/)).toBeInTheDocument());
    await user.click(list.getByRole('button', { name: 'Aceptar' }));
    expect(step().resultValidators).toEqual(['js:hooks.calc_resultValidator']);
  });

  it('la ayuda está acoplada y visible al abrir; «Ayuda» la oculta (y se recuerda) y F1 la muestra y la enfoca', async () => {
    const { user } = await mount();
    let d = await openSlot(user, 'postProcess');
    const help = within(await d.findByRole('region', { name: 'Ayuda' }));
    expect(await help.findByRole('heading', { name: 'postProcess' })).toBeInTheDocument();
    expect(help.getByRole('table')).toBeInTheDocument();
    expect(help.getByRole('link', { name: 'la guía' })).toHaveAttribute('href', 'https://example.org/guia');
    expect(d.getByRole('button', { name: 'Ayuda' })).toHaveAttribute('aria-pressed', 'true');

    await user.click(d.getByRole('button', { name: 'Ayuda' }));
    expect(d.queryByRole('region', { name: 'Ayuda' })).toBeNull();
    expect(window.localStorage.getItem('wd.hookCode.help')).toBe('0');
    await user.click(d.getByRole('button', { name: 'Cancelar' }));
    d = await openSlot(user, 'postProcess');
    expect(d.getByRole('button', { name: 'Ayuda' })).toHaveAttribute('aria-pressed', 'false');
    expect(d.queryByRole('region', { name: 'Ayuda' })).toBeNull();

    await user.click(await area());
    await act(async () => {
      await user.keyboard('{F1}');
    });
    expect(await d.findByRole('region', { name: 'Ayuda' })).toBeInTheDocument();
    await waitFor(() => expect(document.activeElement).toBe(d.getByRole('complementary', { name: 'Panel de ayuda' })));
  });
});

describe('Inspector: selectConversation y los slots síncronos en JavaScript (2026-10-24)', () => {
  const llm: StepNodeDto = { id: 'calc', type: 'LlmStep', properties: { userPrompt: 'hi' } };
  const radio = (slot: string, name: 'C#' | 'JS') =>
    within(within(slotRow(slot)).getByRole('radiogroup', { name: `Lenguaje de ${slot}` })).getByRole('radio', { name });

  it('solo onConversationCreated queda en C#, con su motivo; selectConversation, enrich* y configureRequest admiten JS', async () => {
    await mount({ step: llm });
    for (const slot of ['selectConversation', 'enrichActivityBefore', 'enrichActivityAfter', 'enrichStarted', 'enrichCompleted', 'configureRequest']) {
      expect(radio(slot, 'JS')).toBeEnabled();
    }
    expect(radio('onConversationCreated', 'JS')).toBeDisabled();
    expect(radio('onConversationCreated', 'JS').getAttribute('title')).toMatch(/^Solo C#: the slot 'onConversationCreated' is C#-only: its arguments \(ConversationCreatedArgs\) are objects with behaviour/);
  });

  it('selectConversation en C#: el stub es Task Nombre(SelectConversationArgs args) con la estructura de args', async () => {
    const { user } = await mount({ step: llm });
    const d = await openSlot(user, 'selectConversation');
    const editor = await area();
    await waitFor(() => expect(editor.value).toContain('public static Task calc_SelectConversation(SelectConversationArgs args)'));
    expect(editor.value).toContain('//   UseHistory: bool — lectura/escritura');
    expect(editor.value).toContain('//   History: IReadOnlyList<Message> — solo lectura');
    expect(editor.value).not.toContain('global::');
    const help = within(await d.findByRole('region', { name: 'Ayuda' }));
    expect(await help.findByRole('heading', { name: 'selectConversation' })).toBeInTheDocument();
  });

  it('selectConversation en JS: la función lleva useHistory de escritura e history de solo lectura; Aceptar la enlaza', async () => {
    const { user, step } = await mount({ step: llm });
    await user.click(radio('selectConversation', 'JS'));
    const d = await openSlot(user, 'selectConversation');
    const editor = await area('Librería JavaScript (scripts/hooks.js)');
    await waitFor(() => expect(editor.value).toContain('exports.calc_selectConversation = function (args) {\n};'));
    expect(editor.value).toContain('//   useHistory: boolean — lectura/escritura');
    expect(editor.value).toContain('//   history: JSON — solo lectura');
    await user.click(d.getByRole('button', { name: 'Aceptar y enlazar' }));
    await waitFor(() => expect(screen.queryByRole('dialog')).toBeNull());
    expect(step().hooks).toEqual({ selectConversation: 'js:hooks.calc_selectConversation' });
  });

  it('un slot síncrono en JS (enrichStarted): la cabecera trae el evento de solo lectura y additionalData de escritura', async () => {
    const { user } = await mount({ step: llm });
    await user.click(radio('enrichStarted', 'JS'));
    await openSlot(user, 'enrichStarted');
    const editor = await area('Librería JavaScript (scripts/hooks.js)');
    await waitFor(() => expect(editor.value).toContain('exports.calc_enrichStarted = function (args) {\n};'));
    expect(editor.value).toMatch(/\/\/ {3}event: \{ eventType: string, .* \} — solo lectura/);
    expect(editor.value).toContain('//   additionalData: JSON — lectura/escritura');
    expect(editor.value).toContain('//   suppressFromUser: boolean — lectura/escritura');
  });
});
