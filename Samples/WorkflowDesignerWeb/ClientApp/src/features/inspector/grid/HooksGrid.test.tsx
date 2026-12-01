// HooksGrid: filtro de hooks por firma del slot, valores no registrados, listas ordenables y edición de varios steps.
import { render, screen, waitFor, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { useState } from 'react';
import { describe, expect, it, vi } from 'vitest';
import type { HookInfoDto, HookSlotDto } from '../../../api/types';
import { HooksGrid, type HookCodeDialogProps, type HooksGridChange, type HooksGridPatch, type HooksGridProps, type HooksGridValue } from './HooksGrid';

const POST = 'HookAround<PostProcessArgs, IStepResult>';
const FINAL = 'Func<FinalizeArgs, Task>';

const slots: HookSlotDto[] = [
  { name: 'postProcess', signature: POST, description: 'Tras ejecutar.' },
  { name: 'onFinalize', signature: FINAL, description: 'Al terminar.' },
];

const registered: HookInfoDto[] = [
  { name: 'Audit.Tag', kind: 'hook', signature: POST, source: 'host' },
  { name: 'Audit.End', kind: 'hook', signature: FINAL, source: 'host' },
  { name: 'Limits.Final', kind: 'hook', signature: 'Func<ToolLimitArgs, Task<ToolLimitDecision>>', source: 'host' },
  { name: 'Findings.NoDuplicates', kind: 'stepValidator', signature: 'Func<ValidateArgs, Task<(bool IsValid, string? Error)>>', source: 'host' },
  { name: 'Len.Limit', kind: 'stepValidator', signature: 'IStepValidator', source: 'di' },
  { name: 'Findings.Check', kind: 'resultValidator', signature: 'Func<ResultValidateArgs, Task<(bool IsValid, string? Error)>>', source: 'host' },
];

function apply(value: HooksGridValue, patch: HooksGridPatch): HooksGridValue {
  const next = { ...value };
  for (const key of ['hooks', 'validators', 'resultValidators'] as const) {
    if (!(key in patch)) continue;
    const v = patch[key];
    if (v === null || v === undefined) delete next[key];
    else (next as Record<string, unknown>)[key] = v;
  }
  return next;
}

function Harness({
  initial = [{}],
  spy,
  ...rest
}: { initial?: HooksGridValue[]; spy?: (changes: HooksGridChange[]) => void } & Partial<HooksGridProps>) {
  const [values, setValues] = useState(initial);
  return (
    <HooksGrid
      slots={slots}
      registered={registered}
      schemas={['Classification']}
      values={values}
      {...rest}
      onChange={(changes) => {
        spy?.(changes);
        setValues((prev) => prev.map((v, i) => changes.reduce((acc, c) => (c.index === i ? apply(acc, c.patch) : acc), v)));
      }}
    />
  );
}

/** Sustituye al diálogo real (que necesita los proveedores de estado): enseña lo que recibe y permite enlazar y cerrar. */
function FakeCodeDialog({ slot, hookName, info, language, validatorKind, onBind, onClose }: HookCodeDialogProps) {
  return (
    <div data-testid="code-dialog">
      {`hook=${hookName ?? '-'} slot=${slot?.name ?? '-'}${info ? ` info=${info.source}` : ''}${language ? ` lang=${language}` : ''}${validatorKind ? ` kind=${validatorKind}` : ''}`}
      {onBind && <button onClick={() => onBind('Hooks.Nuevo')}>Enlazar Hooks.Nuevo</button>}
      <button onClick={onClose}>Cerrar</button>
    </div>
  );
}

const select = (name: string) => screen.getByLabelText(name, { selector: 'select, button' }) as HTMLSelectElement;
const optionsOf = (el: HTMLElement) => within(el).getAllByRole('option').map((o) => o.textContent);
const listRow = (name: string) => document.querySelector<HTMLElement>(`[data-list="${name}"]`)!;
const slotRow = (name: string) => document.querySelector<HTMLElement>(`[data-slot="${name}"]`)!;

describe('HooksGrid: slots y compatibilidad de firma', () => {
  it('una fila por slot, en un treegrid, con las listas de validadores antes', () => {
    render(<Harness />);
    expect(screen.getByRole('treegrid', { name: 'Hooks' })).toBeInTheDocument();
    const keys = [...document.querySelectorAll('[data-row-key]')].map((r) => r.getAttribute('data-row-key'));
    expect(keys).toEqual(['list:validators', 'list:resultValidators', 'slot:postProcess', 'slot:onFinalize']);
  });

  it('cada desplegable ofrece solo los hooks con la firma del slot', () => {
    render(<Harness />);
    expect(optionsOf(select('postProcess'))).toEqual(['(ninguno)', 'Audit.Tag']);
    expect(optionsOf(select('onFinalize'))).toEqual(['(ninguno)', 'Audit.End']);
  });

  it('la firma se compara ignorando espacios', () => {
    render(
      <Harness
        registered={[{ name: 'Spaced', kind: 'hook', signature: 'Func<FinalizeArgs,Task>', source: 'host' }]}
      />,
    );
    expect(optionsOf(select('onFinalize'))).toEqual(['(ninguno)', 'Spaced']);
    expect(optionsOf(select('postProcess'))).toEqual(['(ninguno)']);
  });

  it('un validador no aparece como hook aunque tenga la firma', () => {
    render(<Harness registered={[{ name: 'V', kind: 'stepValidator', signature: FINAL, source: 'host' }]} />);
    expect(optionsOf(select('onFinalize'))).toEqual(['(ninguno)']);
  });

  it('elegir un hook escribe el slot; (ninguno) lo quita y deja hooks a null', async () => {
    const user = userEvent.setup();
    const spy = vi.fn();
    render(<Harness spy={spy} />);
    await user.selectOptions(select('postProcess'), 'Audit.Tag');
    expect(spy).toHaveBeenLastCalledWith([{ index: 0, patch: { hooks: { postProcess: 'Audit.Tag' } } }]);
    expect(slotRow('postProcess')).toHaveClass('pgrid__row--modified');
    await user.selectOptions(select('postProcess'), '');
    expect(spy).toHaveBeenLastCalledWith([{ index: 0, patch: { hooks: null } }]);
    expect(slotRow('postProcess')).not.toHaveClass('pgrid__row--modified');
  });

  it('conserva los demás slots al cambiar uno', async () => {
    const user = userEvent.setup();
    const spy = vi.fn();
    render(<Harness initial={[{ hooks: { onFinalize: 'Audit.End' } }]} spy={spy} />);
    await user.selectOptions(select('postProcess'), 'Audit.Tag');
    expect(spy).toHaveBeenLastCalledWith([{ index: 0, patch: { hooks: { onFinalize: 'Audit.End', postProcess: 'Audit.Tag' } } }]);
  });

  it('un nombre guardado que el servidor ya no tiene sale «(no registrado)» y se conserva', () => {
    render(<Harness initial={[{ hooks: { postProcess: 'Gone.Hook' } }]} />);
    expect(select('postProcess')).toHaveValue('Gone.Hook');
    expect(optionsOf(select('postProcess'))).toEqual(['(ninguno)', 'Gone.Hook (no registrado)', 'Audit.Tag']);
  });

  it('un hook registrado con otra firma sale «(firma incompatible)»', () => {
    render(<Harness initial={[{ hooks: { postProcess: 'Audit.End' } }]} />);
    expect(optionsOf(select('postProcess'))).toContain('Audit.End (firma incompatible)');
    expect(select('postProcess')).toHaveValue('Audit.End');
  });

  it('«Quitar slot» solo con hook y lo deja sin él', async () => {
    const user = userEvent.setup();
    render(<Harness initial={[{ hooks: { postProcess: 'Audit.Tag' } }]} />);
    expect(screen.queryByRole('button', { name: 'Quitar onFinalize' })).toBeNull();
    await user.click(screen.getByRole('button', { name: 'Quitar postProcess' }));
    expect(select('postProcess')).toHaveValue('');
  });

  it('la barra inferior muestra la descripción, la firma y cuántos hooks encajan', async () => {
    const user = userEvent.setup();
    render(<Harness />);
    await user.click(select('postProcess'));
    const bar = screen.getByRole('status');
    expect(bar).toHaveTextContent('postProcess');
    expect(bar).toHaveTextContent('Tras ejecutar.');
    expect(bar).toHaveTextContent(POST);
    expect(bar).toHaveTextContent('Hooks con esa firma: 1 de 3 registrados.');
  });

  it('el filtro reduce los slots y también las listas', async () => {
    const user = userEvent.setup();
    render(<Harness />);
    await user.type(screen.getByRole('searchbox', { name: 'Filtrar hooks' }), 'final');
    expect(slotRow('onFinalize')).not.toBeNull();
    expect(slotRow('postProcess')).toBeNull();
    expect(listRow('validators')).toBeNull();
    await user.clear(screen.getByRole('searchbox'));
    await user.type(screen.getByRole('searchbox'), 'result');
    expect(listRow('resultValidators')).not.toBeNull();
    expect(listRow('validators')).toBeNull();
  });

  it('las listas se ocultan con showValidators/showResultValidators y sin slots ni listas sale el aviso', () => {
    const { unmount } = render(<Harness showValidators={false} showResultValidators={false} />);
    expect(listRow('validators')).toBeNull();
    expect(slotRow('postProcess')).not.toBeNull();
    unmount();
    render(<Harness slots={[]} showValidators={false} showResultValidators={false} />);
    expect(screen.getByText('Este step no tiene hooks.')).toBeInTheDocument();
  });

  it('tiene divisor accesible, como PropertyGrid', async () => {
    const user = userEvent.setup();
    render(<Harness />);
    const sep = screen.getByRole('separator');
    sep.focus();
    await user.keyboard('{ArrowRight}');
    expect(sep).toHaveAttribute('aria-valuenow', '40');
  });
});

describe('HooksGrid: listas validators y resultValidators', () => {
  const edit = async (user: ReturnType<typeof userEvent.setup>, name: string) => {
    await user.click(within(listRow(name)).getByRole('button', { name: `Editar ${name}` }));
    return screen.getByRole('dialog');
  };
  const accept = (user: ReturnType<typeof userEvent.setup>) => user.click(within(screen.getByRole('dialog')).getByRole('button', { name: 'Aceptar' }));

  it('son una fila de una línea: resumen («2 validadores») y «…»; el diálogo se abre con el botón, Enter y el doble clic', async () => {
    const user = userEvent.setup();
    render(<Harness initial={[{ validators: ['Findings.NoDuplicates', 'Len.Limit'] }]} />);
    const row = listRow('validators');
    expect(row).toHaveTextContent('2 validadores');
    expect(screen.queryByRole('group', { name: 'validators' })).toBeNull();
    await edit(user, 'validators');
    expect(screen.getByRole('group', { name: 'validators' })).toBeInTheDocument();
    await user.click(screen.getByRole('button', { name: 'Cancelar' }));
    expect(screen.queryByRole('dialog')).toBeNull();
    row.focus();
    await user.keyboard('{Enter}');
    expect(screen.getByRole('dialog')).toBeInTheDocument();
    await user.click(screen.getByRole('button', { name: 'Cancelar' }));
    await user.dblClick(within(row).getByText('validators'));
    expect(screen.getByRole('dialog')).toBeInTheDocument();
  });

  it('vacía muestra «(ninguno)» y no está en negrita ni tiene «Quitar»', () => {
    render(<Harness />);
    expect(listRow('validators')).toHaveTextContent('(ninguno)');
    expect(listRow('validators')).not.toHaveClass('pgrid__row--modified');
    expect(screen.queryByRole('button', { name: 'Quitar validators' })).toBeNull();
  });

  it('añadir ofrece solo los validadores de su clase y no los ya añadidos; Aceptar escribe una vez', async () => {
    const user = userEvent.setup();
    const spy = vi.fn();
    render(<Harness spy={spy} />);
    await edit(user, 'validators');
    const add = screen.getByLabelText('Añadir a validators');
    expect(optionsOf(add)).toEqual(['Añadir…', 'Findings.NoDuplicates', 'Len.Limit']);
    await user.selectOptions(add, 'Len.Limit');
    expect(optionsOf(screen.getByLabelText('Añadir a validators'))).toEqual(['Añadir…', 'Findings.NoDuplicates']);
    expect(spy).not.toHaveBeenCalled();
    await accept(user);
    expect(spy).toHaveBeenCalledTimes(1);
    expect(spy).toHaveBeenLastCalledWith([{ index: 0, patch: { validators: ['Len.Limit'] } }]);
    expect(listRow('validators')).toHaveClass('pgrid__row--modified');
    expect(listRow('validators')).toHaveTextContent('1 validador');
  });

  it('Cancelar descarta los cambios de la lista', async () => {
    const user = userEvent.setup();
    const spy = vi.fn();
    render(<Harness spy={spy} initial={[{ validators: ['Len.Limit'] }]} />);
    await edit(user, 'validators');
    await user.click(screen.getByRole('button', { name: 'Quitar Len.Limit' }));
    await user.click(screen.getByRole('button', { name: 'Cancelar' }));
    expect(spy).not.toHaveBeenCalled();
    expect(listRow('validators')).toHaveTextContent('1 validador');
  });

  it('resultValidators ofrece los de su clase y un schema:<Nombre> por cada schema del paquete', async () => {
    const user = userEvent.setup();
    render(<Harness />);
    await edit(user, 'resultValidators');
    expect(optionsOf(screen.getByLabelText('Añadir a resultValidators'))).toEqual(['Añadir…', 'Findings.Check', 'schema:Classification']);
  });

  it('subir, bajar y quitar elementos reordenan la lista; vaciarla deja el campo a null', async () => {
    const user = userEvent.setup();
    const spy = vi.fn();
    render(<Harness initial={[{ validators: ['a', 'b', 'c'] }]} spy={spy} />);
    await edit(user, 'validators');
    expect(screen.getByRole('button', { name: 'Subir a' })).toBeDisabled();
    expect(screen.getByRole('button', { name: 'Bajar c' })).toBeDisabled();
    await user.click(screen.getByRole('button', { name: 'Subir c' }));
    await user.click(screen.getByRole('button', { name: 'Bajar a' }));
    await accept(user);
    expect(spy).toHaveBeenLastCalledWith([{ index: 0, patch: { validators: ['c', 'a', 'b'] } }]);
    await edit(user, 'validators');
    await user.click(screen.getByRole('button', { name: 'Quitar c' }));
    await user.click(screen.getByRole('button', { name: 'Quitar a' }));
    await user.click(screen.getByRole('button', { name: 'Quitar b' }));
    await accept(user);
    expect(spy).toHaveBeenLastCalledWith([{ index: 0, patch: { validators: null } }]);
  });

  it('un nombre no registrado sale marcado y se conserva', async () => {
    const user = userEvent.setup();
    render(<Harness initial={[{ resultValidators: ['schema:Old', 'Findings.Check'] }]} />);
    const dialog = await edit(user, 'resultValidators');
    const group = within(dialog).getByRole('group', { name: 'resultValidators' });
    expect(within(group).getByText('schema:Old (no registrado)')).toBeInTheDocument();
    expect(within(group).getByText('Findings.Check')).toBeInTheDocument();
  });

  it('las dos listas ofrecen las funciones JS en el grupo «JavaScript», con su origen', async () => {
    const user = userEvent.setup();
    const scriptFunctions = [
      { name: 'js:stock.inStock', library: 'stock', function: 'inStock', source: 'package' },
      { name: 'js:inv.check', library: 'inv', function: 'check', source: 'plugin:Inv' },
    ];
    const spy = vi.fn();
    render(<Harness scriptFunctions={scriptFunctions} spy={spy} />);
    for (const name of ['validators', 'resultValidators']) {
      await edit(user, name);
      // El selector de lenguaje decide qué se ofrece: en C# no salen las funciones JS.
      expect(within(screen.getByLabelText(`Añadir a ${name}`)).queryByRole('group', { name: 'JavaScript' })).toBeNull();
      await user.click(within(screen.getByRole('radiogroup', { name: `Lenguaje de ${name}` })).getByRole('radio', { name: 'JS' }));
      const add = screen.getByLabelText(`Añadir a ${name}`);
      const group = within(add).getByRole('group', { name: 'JavaScript' });
      expect(optionsOf(group)).toEqual(['js:stock.inStock (paquete)', 'js:inv.check (plugin:Inv)']);
      await user.click(screen.getByRole('button', { name: 'Cancelar' }));
    }
    await edit(user, 'resultValidators');
    await user.click(within(screen.getByRole('radiogroup', { name: 'Lenguaje de resultValidators' })).getByRole('radio', { name: 'JS' }));
    await user.selectOptions(screen.getByLabelText('Añadir a resultValidators'), 'js:inv.check');
    await accept(user);
    expect(spy).toHaveBeenLastCalledWith([{ index: 0, patch: { resultValidators: ['js:inv.check'] } }]);
  });

  it('un js: que el servidor no lista sale «(no encontrada)» y se conserva', async () => {
    const user = userEvent.setup();
    render(<Harness scriptFunctions={[{ name: 'js:stock.inStock', library: 'stock', function: 'inStock', source: 'package' }]} initial={[{ validators: ['js:stock.gone', 'js:stock.inStock'] }]} />);
    const dialog = await edit(user, 'validators');
    const group = within(dialog).getByRole('group', { name: 'validators' });
    expect(within(group).getByText('js:stock.gone (no encontrada)')).toBeInTheDocument();
    expect(within(group).getByText('js:stock.inStock')).toBeInTheDocument();
  });

  it('«Quitar validators» de la fila vacía la lista entera', async () => {
    const user = userEvent.setup();
    const spy = vi.fn();
    render(<Harness initial={[{ validators: ['a', 'b'] }]} spy={spy} />);
    await user.click(screen.getByRole('button', { name: 'Quitar validators' }));
    expect(spy).toHaveBeenLastCalledWith([{ index: 0, patch: { validators: null } }]);
    expect(listRow('validators')).toHaveTextContent('(ninguno)');
  });

  it('la barra inferior muestra la ayuda de la lista enfocada', async () => {
    const user = userEvent.setup();
    render(<Harness />);
    listRow('resultValidators').focus();
    await waitFor(() => expect(screen.getByRole('status')).toHaveTextContent('Contrato de la respuesta'));
    await user.keyboard('{ArrowUp}');
    expect(screen.getByRole('status')).toHaveTextContent('Validación semántica');
  });

  it('con diálogo de código, cada validador de la unidad ofrece «Código» y abre el diálogo de código con su nombre', async () => {
    const user = userEvent.setup();
    const info: HookInfoDto = { name: 'Checks.NotEmpty', kind: 'stepValidator', signature: 'Func<ValidateArgs, Task<(bool IsValid, string? Error)>>', source: 'unit:demo' };
    render(<Harness codeDialog={FakeCodeDialog} registered={[...registered, info]} initial={[{ validators: ['Checks.NotEmpty', 'Len.Limit'] }]} />);
    const dialog = await edit(user, 'validators');
    expect(within(dialog).queryByRole('button', { name: 'Código de Len.Limit' })).toBeNull();
    await user.click(within(dialog).getByRole('button', { name: 'Código de Checks.NotEmpty' }));
    expect(screen.getByTestId('code-dialog')).toHaveTextContent('hook=Checks.NotEmpty slot=-');
  });
});

describe('HooksGrid: teclado', () => {
  it('↑/↓ cambian de fila y Enter entra al desplegable y lo confirma', async () => {
    const user = userEvent.setup();
    render(<Harness />);
    listRow('validators').focus();
    await user.keyboard('{ArrowDown}{ArrowDown}');
    expect(slotRow('postProcess')).toHaveFocus();
    await user.keyboard('{Enter}');
    expect(select('postProcess')).toHaveFocus();
    await user.keyboard('{Enter}');
    expect(slotRow('postProcess')).toHaveFocus();
    await user.keyboard('{End}');
    expect(slotRow('onFinalize')).toHaveFocus();
  });

  it('Esc revierte el slot al valor que tenía al entrar en la fila', async () => {
    const user = userEvent.setup();
    render(<Harness initial={[{ hooks: { postProcess: 'Audit.Tag' } }]} />);
    await user.click(select('postProcess'));
    await user.selectOptions(select('postProcess'), '');
    expect(select('postProcess')).toHaveValue('');
    await user.keyboard('{Escape}');
    expect(select('postProcess')).toHaveValue('Audit.Tag');
    expect(slotRow('postProcess')).toHaveFocus();
  });
});

describe('HooksGrid: varios steps', () => {
  it('slot con el mismo hook en todos: lo muestra; con hooks distintos: «(varios valores)»', () => {
    render(
      <Harness
        initial={[
          { hooks: { postProcess: 'Audit.Tag', onFinalize: 'Audit.End' } },
          { hooks: { postProcess: 'Audit.Tag' } },
        ]}
      />,
    );
    expect(select('postProcess')).toHaveValue('Audit.Tag');
    expect(select('onFinalize')).toHaveTextContent('(varios valores)');
    expect(slotRow('onFinalize')).toHaveAttribute('data-mixed', 'true');
  });

  it('activar la celda mixta y elegir un hook lo escribe en todos', async () => {
    const user = userEvent.setup();
    const spy = vi.fn();
    render(<Harness initial={[{ hooks: { onFinalize: 'Audit.End' } }, { hooks: { postProcess: 'Audit.Tag' } }]} spy={spy} />);
    await user.click(select('postProcess'));
    await waitFor(() => expect(select('postProcess').tagName).toBe('SELECT'));
    expect(spy).not.toHaveBeenCalled();
    expect(select('postProcess')).toHaveValue('');
    await user.selectOptions(select('postProcess'), 'Audit.Tag');
    // El segundo ya lo tenía: solo cambia el primero, y conserva su otro slot.
    expect(spy).toHaveBeenCalledWith([{ index: 0, patch: { hooks: { onFinalize: 'Audit.End', postProcess: 'Audit.Tag' } } }]);
    expect(select('postProcess')).toHaveValue('Audit.Tag');
  });

  it('«Quitar» un slot lo quita solo en los steps que lo tienen', async () => {
    const user = userEvent.setup();
    const spy = vi.fn();
    render(<Harness initial={[{ hooks: { postProcess: 'Audit.Tag', onFinalize: 'Audit.End' } }, {}, { hooks: { postProcess: 'Gone' } }]} spy={spy} />);
    await user.click(screen.getByRole('button', { name: 'Quitar postProcess' }));
    expect(spy).toHaveBeenCalledWith([
      { index: 0, patch: { hooks: { onFinalize: 'Audit.End' } } },
      { index: 2, patch: { hooks: null } },
    ]);
  });

  it('lista uniforme: se edita en el diálogo y escribe en todos', async () => {
    const user = userEvent.setup();
    const spy = vi.fn();
    render(<Harness initial={[{ validators: ['Len.Limit'] }, { validators: ['Len.Limit'] }]} spy={spy} />);
    expect(listRow('validators')).toHaveTextContent('1 validador');
    await user.click(screen.getByRole('button', { name: 'Editar validators' }));
    await user.selectOptions(screen.getByLabelText('Añadir a validators'), 'Findings.NoDuplicates');
    await user.click(screen.getByRole('button', { name: 'Aceptar' }));
    expect(spy).toHaveBeenLastCalledWith([
      { index: 0, patch: { validators: ['Len.Limit', 'Findings.NoDuplicates'] } },
      { index: 1, patch: { validators: ['Len.Limit', 'Findings.NoDuplicates'] } },
    ]);
  });

  it('lista mixta: resumen «(varios valores)»; el diálogo avisa, parte vacío y escribe en todos', async () => {
    const user = userEvent.setup();
    const spy = vi.fn();
    render(<Harness initial={[{ validators: ['Len.Limit'] }, {}]} spy={spy} />);
    expect(listRow('validators')).toHaveTextContent('(varios valores)');
    await user.click(screen.getByRole('button', { name: 'Editar validators' }));
    expect(within(screen.getByRole('dialog')).getByRole('note')).toHaveTextContent('difiere');
    expect(within(screen.getByRole('group', { name: 'validators' })).queryByText('Len.Limit', { selector: 'span' })).toBeNull();
    await user.selectOptions(screen.getByLabelText('Añadir a validators'), 'Findings.NoDuplicates');
    await user.click(screen.getByRole('button', { name: 'Aceptar' }));
    expect(spy).toHaveBeenLastCalledWith([
      { index: 0, patch: { validators: ['Findings.NoDuplicates'] } },
      { index: 1, patch: { validators: ['Findings.NoDuplicates'] } },
    ]);
  });

  it('«Quitar» una lista mixta la vacía en los steps que la tienen', async () => {
    const user = userEvent.setup();
    const spy = vi.fn();
    render(<Harness initial={[{ resultValidators: ['Findings.Check'] }, {}, { resultValidators: ['schema:Classification'] }]} spy={spy} />);
    await user.click(screen.getByRole('button', { name: 'Quitar resultValidators' }));
    expect(spy).toHaveBeenCalledWith([
      { index: 0, patch: { resultValidators: null } },
      { index: 2, patch: { resultValidators: null } },
    ]);
  });
});

describe('HooksGrid: código del hook de un slot', () => {
  it('sin diálogo de código no hay «…» en los slots', () => {
    render(<Harness />);
    expect(screen.queryByRole('button', { name: 'Código de postProcess' })).toBeNull();
  });

  it('«…» y el doble clic en la fila abren el diálogo de código con el slot y el hook enlazado', async () => {
    const user = userEvent.setup();
    render(<Harness codeDialog={FakeCodeDialog} initial={[{ hooks: { postProcess: 'Audit.Tag' } }]} />);
    await user.click(screen.getByRole('button', { name: 'Código de postProcess' }));
    expect(screen.getByTestId('code-dialog')).toHaveTextContent('hook=Audit.Tag slot=postProcess info=host');
    await user.click(screen.getByRole('button', { name: 'Cerrar' }));
    expect(screen.queryByTestId('code-dialog')).toBeNull();
    await user.dblClick(within(slotRow('onFinalize')).getByText('onFinalize'));
    expect(screen.getByTestId('code-dialog')).toHaveTextContent('hook=- slot=onFinalize');
  });

  it('el doble clic sobre el desplegable no abre el diálogo', async () => {
    const user = userEvent.setup();
    render(<Harness codeDialog={FakeCodeDialog} />);
    await user.dblClick(select('postProcess'));
    expect(screen.queryByTestId('code-dialog')).toBeNull();
  });

  it('enlazar desde el diálogo escribe el slot, también con varios steps', async () => {
    const user = userEvent.setup();
    const spy = vi.fn();
    render(<Harness codeDialog={FakeCodeDialog} spy={spy} initial={[{}, {}]} />);
    await user.click(screen.getByRole('button', { name: 'Código de onFinalize' }));
    await user.click(screen.getByRole('button', { name: 'Enlazar Hooks.Nuevo' }));
    expect(spy).toHaveBeenLastCalledWith([
      { index: 0, patch: { hooks: { onFinalize: 'Hooks.Nuevo' } } },
      { index: 1, patch: { hooks: { onFinalize: 'Hooks.Nuevo' } } },
    ]);
  });

  it('Enter en la fila entra al desplegable (no abre el código)', async () => {
    const user = userEvent.setup();
    render(<Harness codeDialog={FakeCodeDialog} />);
    slotRow('postProcess').focus();
    await user.keyboard('{Enter}');
    expect(select('postProcess')).toHaveFocus();
    expect(screen.queryByTestId('code-dialog')).toBeNull();
  });
});

describe('HooksGrid: lenguaje de cada slot y de las listas (2026-10-23)', () => {
  const after: HookSlotDto[] = [
    {
      name: 'postProcess',
      signature: 'Func<PostProcessArgs, Task>',
      signatures: ['Func<PostProcessArgs, Task>', POST],
      languages: ['csharp', 'javascript'],
      description: 'Tras ejecutar.',
    },
    { name: 'onConversationCreated', signature: 'Func<ConversationCreatedArgs, Task>', languages: ['csharp'], jsUnsupported: 'su argumento es la conversación.' },
  ];
  const withAfter: HookInfoDto[] = [...registered, { name: 'Hooks.Mio', kind: 'hook', signature: 'Func<PostProcessArgs, Task>', source: 'unit:main' }];
  const functions = [{ name: 'js:pedidos.total', library: 'pedidos', function: 'total', source: 'package' }];
  const radio = (slot: string, name: 'C#' | 'JS') => within(within(slotRow(slot)).getByRole('radiogroup', { name: `Lenguaje de ${slot}` })).getByRole('radio', { name });

  it('en C# se ofrecen los hooks de cualquiera de las firmas del slot (la sin next y la antigua); en JS, las funciones', async () => {
    const user = userEvent.setup();
    render(<Harness slots={after} registered={withAfter} scriptFunctions={functions} />);
    const combo = within(slotRow('postProcess')).getByRole('combobox');
    expect(optionsOf(combo)).toEqual(['(ninguno)', 'Audit.Tag', 'Hooks.Mio']);
    expect(radio('postProcess', 'C#')).toHaveAttribute('aria-checked', 'true');
    await user.click(radio('postProcess', 'JS'));
    expect(optionsOf(within(slotRow('postProcess')).getByRole('combobox'))).toEqual(['(ninguno)', 'js:pedidos.total (paquete)']);
  });

  it('un nombre js: enlazado pone el slot en JS; elegir una función la enlaza', async () => {
    const user = userEvent.setup();
    const spy = vi.fn();
    render(<Harness slots={after} registered={withAfter} scriptFunctions={functions} spy={spy} initial={[{ hooks: { postProcess: 'js:pedidos.total' } }]} />);
    expect(radio('postProcess', 'JS')).toHaveAttribute('aria-checked', 'true');
    await user.click(radio('postProcess', 'C#'));
    // El enlace sigue (se ve marcado) hasta elegir otro.
    expect(within(slotRow('postProcess')).getByRole('combobox')).toHaveValue('js:pedidos.total');
    expect(within(slotRow('postProcess')).getByRole('option', { name: 'js:pedidos.total (JavaScript)' })).toBeInTheDocument();
    await user.selectOptions(within(slotRow('postProcess')).getByRole('combobox'), 'Hooks.Mio');
    expect(spy).toHaveBeenLastCalledWith([{ index: 0, patch: { hooks: { postProcess: 'Hooks.Mio' } } }]);
  });

  it('un slot solo C# tiene JS apagado con el motivo', () => {
    render(<Harness slots={after} registered={withAfter} scriptFunctions={functions} />);
    expect(radio('onConversationCreated', 'JS')).toBeDisabled();
    expect(radio('onConversationCreated', 'JS')).toHaveAttribute('title', 'Solo C#: su argumento es la conversación.');
    // El motivo también se lee al lado del selector (2026-10-24), y un slot que admite JS no lleva ninguno.
    expect(within(slotRow('onConversationCreated')).getByText('solo C#')).toHaveAttribute('title', 'Solo C#: su argumento es la conversación.');
    expect(radio('postProcess', 'JS')).toBeEnabled();
    expect(within(slotRow('postProcess')).queryByText(/Solo C#/)).toBeNull();
  });

  it('el diálogo de código se abre en el lenguaje elegido', async () => {
    const user = userEvent.setup();
    render(<Harness slots={after} registered={withAfter} scriptFunctions={functions} codeDialog={FakeCodeDialog} />);
    await user.click(radio('postProcess', 'JS'));
    await user.click(within(slotRow('postProcess')).getByRole('button', { name: 'Código de postProcess' }));
    expect(screen.getByTestId('code-dialog')).toHaveTextContent('hook=- slot=postProcess lang=javascript');
  });

  it('«Crear stub» de una lista abre el diálogo del validador en su lenguaje y lo que se enlaza se añade a la lista', async () => {
    const user = userEvent.setup();
    const spy = vi.fn();
    render(<Harness slots={after} registered={withAfter} scriptFunctions={functions} codeDialog={FakeCodeDialog} spy={spy} />);
    await user.click(within(listRow('validators')).getByRole('button', { name: 'Editar validators' }));
    await user.click(within(screen.getByRole('radiogroup', { name: 'Lenguaje de validators' })).getByRole('radio', { name: 'JS' }));
    await user.click(screen.getByRole('button', { name: 'Crear stub' }));
    expect(screen.getByTestId('code-dialog')).toHaveTextContent('slot=- lang=javascript kind=stepValidator');
    await user.click(screen.getByRole('button', { name: 'Enlazar Hooks.Nuevo' }));
    await user.click(within(screen.getByTestId('code-dialog')).getByRole('button', { name: 'Cerrar' }));
    expect(within(screen.getByRole('group', { name: 'validators' })).getByText('Hooks.Nuevo (no registrado)')).toBeInTheDocument();
    await user.click(screen.getByRole('button', { name: 'Aceptar' }));
    expect(spy).toHaveBeenLastCalledWith([{ index: 0, patch: { validators: ['Hooks.Nuevo'] } }]);
  });
});
