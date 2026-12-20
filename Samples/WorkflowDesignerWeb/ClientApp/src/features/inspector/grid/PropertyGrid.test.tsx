// PropertyGrid: categorías, filtro, negrita, «Quitar», teclado, divisor, descripción, registro de editores y edición de varios objetos.
import { act, fireEvent, render, screen, waitFor, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { useState } from 'react';
import { describe, expect, it, vi } from 'vitest';
import type { JsonValue } from '../../../api/types';
import type { FieldContext } from '../fields';
import type { FieldDescriptor } from '../schemaToFields';
import { PropertyGrid, type GridEditors, type PropertyChange, type PropertyGridProps } from './PropertyGrid';

const context: FieldContext = { profiles: ['analyst'], prompts: [], tools: [] };

const FIELDS: FieldDescriptor[] = [
  { name: 'name', kind: 'string', required: true, known: true, description: 'Nombre del objeto.' },
  { name: 'timeout', kind: 'number', integer: true, min: 1, required: false, defaultValue: 30, known: true, description: 'Segundos.' },
  { name: 'mode', kind: 'enum', options: ['fast', 'slow'], required: false, defaultValue: 'fast', known: true },
  { name: 'note', kind: 'string', required: false, known: true, description: 'Una nota.' },
  { name: 'legacy', kind: 'string', required: false, known: false },
];

type Props = Record<string, JsonValue>;

function Harness({
  initial = [{}],
  fields = FIELDS,
  spy,
  ...rest
}: { initial?: Props[]; fields?: FieldDescriptor[]; spy?: (name: string, changes: PropertyChange[]) => void } & Partial<PropertyGridProps>) {
  const [values, setValues] = useState<Props[]>(initial);
  return (
    <PropertyGrid
      fields={fields}
      values={values}
      context={context}
      {...rest}
      onChange={(name, changes) => {
        spy?.(name, changes);
        setValues((prev) =>
          prev.map((v, i) => {
            const c = changes.find((x) => x.index === i);
            if (!c) return v;
            const next = { ...v };
            if (c.value === undefined) delete next[name];
            else next[name] = c.value;
            return next;
          }),
        );
      }}
    />
  );
}

/** Esc en un `<dialog>`: el navegador lanza `cancel`; jsdom no lo hace con la tecla. */
const pressEscape = (dialog: HTMLElement) => act(() => void dialog.dispatchEvent(new Event('cancel', { cancelable: true })));
const row = (name: string) => document.querySelector<HTMLElement>(`[data-property="${name}"]`);
const control = (name: string) => screen.getByLabelText(new RegExp(`^${name}`), { selector: 'input, select, textarea, button' });
const category = (id: string) => document.querySelector<HTMLElement>(`[data-category="${id}"]`);

describe('PropertyGrid: estructura y categorías', () => {
  it('es un treegrid con las propiedades repartidas por obligatorias, opcionales, con defecto y otras', () => {
    render(<Harness />);
    expect(screen.getByRole('treegrid', { name: 'Propiedades' })).toBeInTheDocument();
    const groupOf = (name: string) => row(name)!.closest('[role="rowgroup"]')!.querySelector('[data-category]')!.getAttribute('data-category');
    expect(groupOf('name')).toBe('required');
    expect(groupOf('note')).toBe('optional');
    expect(groupOf('timeout')).toBe('default');
    expect(groupOf('mode')).toBe('default');
    expect(groupOf('legacy')).toBe('other');
    expect(screen.getByRole('row', { name: 'Obligatorias (1)' })).toBeInTheDocument();
    expect(screen.getByRole('row', { name: 'Con valor por defecto (2)' })).toBeInTheDocument();
    expect(screen.getByRole('row', { name: 'Otras propiedades (1)' })).toBeInTheDocument();
  });

  it('una categoría sin propiedades no aparece', () => {
    render(<Harness fields={[FIELDS[3]!]} />);
    expect(category('required')).toBeNull();
    expect(category('optional')).not.toBeNull();
  });

  it('los editores son los de FIELD_COMPONENTS y llevan su etiqueta, también la obligatoria', () => {
    render(<Harness />);
    expect(control('name')).toHaveAttribute('aria-required', 'true');
    expect(control('mode').tagName).toBe('SELECT');
    expect(control('timeout')).toHaveAttribute('inputmode', 'numeric');
  });

  it('una categoría se pliega con clic y con Enter, y vuelve a desplegarse', async () => {
    const user = userEvent.setup();
    render(<Harness />);
    const header = category('default')!;
    expect(header).toHaveAttribute('aria-expanded', 'true');
    await user.click(header);
    expect(header).toHaveAttribute('aria-expanded', 'false');
    expect(row('timeout')).toBeNull();
    header.focus();
    await user.keyboard('{Enter}');
    expect(row('timeout')).not.toBeNull();
    await user.keyboard('{ArrowLeft}');
    expect(row('timeout')).toBeNull();
    await user.keyboard('{ArrowRight}');
    expect(row('timeout')).not.toBeNull();
  });

  it('defaultCollapsed deja categorías plegadas al empezar', () => {
    render(<Harness defaultCollapsed={['default']} />);
    expect(row('timeout')).toBeNull();
    expect(row('note')).not.toBeNull();
  });

  it('sin campos o sin valores muestra el mensaje', () => {
    render(<Harness fields={[]} emptyMessage="Nada que editar." />);
    expect(screen.getByText('Nada que editar.')).toBeInTheDocument();
  });
});

describe('PropertyGrid: filtro', () => {
  it('filtra por nombre sin distinguir mayúsculas y oculta las categorías vacías', async () => {
    const user = userEvent.setup();
    render(<Harness />);
    await user.type(screen.getByRole('searchbox', { name: 'Filtrar propiedades' }), 'TIM');
    expect(row('timeout')).not.toBeNull();
    expect(row('note')).toBeNull();
    expect(category('required')).toBeNull();
    expect(category('default')).not.toBeNull();
  });

  it('con filtro activo muestra también lo que estaba plegado, y avisa si nada coincide', async () => {
    const user = userEvent.setup();
    render(<Harness defaultCollapsed={['default']} />);
    const box = screen.getByRole('searchbox', { name: 'Filtrar propiedades' });
    await user.type(box, 'mod');
    expect(row('mode')).not.toBeNull();
    await user.clear(box);
    await user.type(box, 'zzz');
    expect(screen.getByText('Ninguna propiedad coincide con el filtro.')).toBeInTheDocument();
  });

  it('Esc en el filtro lo vacía y ↓ pasa a la primera fila', async () => {
    const user = userEvent.setup();
    render(<Harness />);
    const box = screen.getByRole('searchbox', { name: 'Filtrar propiedades' });
    await user.type(box, 'note');
    await user.keyboard('{Escape}');
    expect(box).toHaveValue('');
    await user.keyboard('{ArrowDown}');
    expect(category('required')).toHaveFocus();
  });
});

describe('PropertyGrid: valores, negrita y «Quitar»', () => {
  it('negrita solo con un valor presente y distinto del defecto', () => {
    render(<Harness initial={[{ name: 'x', timeout: 30, mode: 'slow' }]} />);
    expect(row('name')).toHaveClass('pgrid__row--modified');
    expect(row('timeout')).not.toHaveClass('pgrid__row--modified');
    expect(row('mode')).toHaveClass('pgrid__row--modified');
    expect(row('note')).not.toHaveClass('pgrid__row--modified');
  });

  it('editar escribe el valor y pone la fila en negrita; devolverlo al defecto la quita', async () => {
    const user = userEvent.setup();
    const spy = vi.fn();
    render(<Harness spy={spy} />);
    await user.selectOptions(control('mode'), 'slow');
    expect(spy).toHaveBeenCalledWith('mode', [{ index: 0, value: 'slow' }]);
    expect(row('mode')).toHaveClass('pgrid__row--modified');
    await user.selectOptions(control('mode'), 'fast');
    expect(row('mode')).not.toHaveClass('pgrid__row--modified');
  });

  it('«Quitar X» solo existe con valor y deja la propiedad ausente', async () => {
    const user = userEvent.setup();
    const spy = vi.fn();
    render(<Harness initial={[{ note: 'hola' }]} spy={spy} />);
    expect(screen.queryByRole('button', { name: 'Quitar name' })).toBeNull();
    await user.click(screen.getByRole('button', { name: 'Quitar note' }));
    expect(spy).toHaveBeenCalledWith('note', [{ index: 0, value: undefined }]);
    expect(control('note')).toHaveValue('');
    expect(screen.queryByRole('button', { name: 'Quitar note' })).toBeNull();
  });

  it('una propiedad que el esquema no declara se puede quitar igual', async () => {
    const user = userEvent.setup();
    render(<Harness initial={[{ legacy: 'viejo' }]} />);
    await user.click(screen.getByRole('button', { name: 'Quitar legacy' }));
    expect(control('legacy')).toHaveValue('');
  });

  it('el error externo se pinta en la fila con role=alert y no impide editar otra fila', async () => {
    const user = userEvent.setup();
    render(<Harness errors={{ name: 'El nombre es obligatorio.' }} />);
    expect(screen.getByRole('alert')).toHaveTextContent('El nombre es obligatorio.');
    expect(control('name')).toHaveAttribute('aria-invalid', 'true');
    await user.type(control('note'), 'x');
    expect(control('note')).toHaveValue('x');
  });

  it('el error local de un editor (número fuera de rango) sale en línea y no bloquea el paso a otra fila', async () => {
    const user = userEvent.setup();
    render(<Harness />);
    await user.type(control('timeout'), '0');
    expect(within(row('timeout')!).getByRole('alert')).toHaveTextContent('Mínimo 1.');
    await user.click(control('note'));
    expect(control('note')).toHaveFocus();
  });

  it('un valor literal con plantilla avisa con role=alert', () => {
    render(<Harness fields={[{ name: 'exe', kind: 'string', required: false, known: true, literal: true }]} initial={[{ exe: '{{x}}' }]} />);
    expect(screen.getByRole('alert')).toHaveTextContent('no se sustituirá');
  });
});

describe('PropertyGrid: descripción de la fila enfocada', () => {
  it('la barra inferior muestra nombre, descripción y defecto de la fila con foco', async () => {
    const user = userEvent.setup();
    render(<Harness />);
    const bar = screen.getByRole('status');
    expect(bar).toHaveTextContent('Selecciona una propiedad');
    await user.click(control('timeout'));
    expect(bar).toHaveTextContent('timeout');
    expect(bar).toHaveTextContent('Segundos.');
    expect(bar).toHaveTextContent('Por defecto: 30.');
    await user.click(control('note'));
    expect(bar).toHaveTextContent('Una nota.');
    expect(bar).not.toHaveTextContent('Segundos.');
  });

  it('avisa de las propiedades no declaradas, de las literales y del número de objetos', async () => {
    const user = userEvent.setup();
    render(
      <Harness
        fields={[
          { name: 'legacy', kind: 'string', required: false, known: false },
          { name: 'exe', kind: 'string', required: false, known: true, literal: true },
        ]}
        initial={[{}, {}]}
      />,
    );
    await user.click(control('legacy'));
    expect(screen.getByRole('status')).toHaveTextContent('el esquema no declara');
    expect(screen.getByRole('status')).toHaveTextContent('2 elementos');
    await user.click(control('exe'));
    expect(screen.getByRole('status')).toHaveTextContent('Valor literal: no admite plantillas');
  });
});

describe('PropertyGrid: teclado', () => {
  it('solo una fila está en el orden de tabulación y es la enfocada', async () => {
    const user = userEvent.setup();
    render(<Harness />);
    const rows = [...document.querySelectorAll<HTMLElement>('[data-row-key]')];
    expect(rows.filter((r) => r.tabIndex === 0)).toEqual([rows[0]]);
    row('note')!.focus();
    await waitFor(() => expect(row('note')!.tabIndex).toBe(0));
    expect(rows[0]!.tabIndex).toBe(-1);
    await user.tab();
  });

  it('↑/↓ mueven la fila, Inicio/Fin van a los extremos', async () => {
    const user = userEvent.setup();
    render(<Harness />);
    row('name')!.focus();
    await user.keyboard('{ArrowDown}');
    expect(category('optional')).toHaveFocus();
    await user.keyboard('{ArrowDown}');
    expect(row('note')).toHaveFocus();
    await user.keyboard('{ArrowUp}{ArrowUp}');
    expect(row('name')).toHaveFocus();
    await user.keyboard('{End}');
    expect(row('legacy')).toHaveFocus();
    await user.keyboard('{Home}');
    expect(category('required')).toHaveFocus();
  });

  it('desde un campo de una línea, ↑/↓ también cambian de fila; desde un desplegable no', async () => {
    const user = userEvent.setup();
    render(<Harness />);
    control('note').focus();
    await user.keyboard('{ArrowUp}');
    expect(category('optional')).toHaveFocus();
    control('mode').focus();
    await user.keyboard('{ArrowDown}');
    expect(control('mode')).toHaveFocus();
  });

  it('Enter en la fila entra al editor y Enter en el editor devuelve el foco a la fila', async () => {
    const user = userEvent.setup();
    render(<Harness />);
    row('note')!.focus();
    await user.keyboard('{Enter}');
    expect(control('note')).toHaveFocus();
    await user.keyboard('abc{Enter}');
    expect(row('note')).toHaveFocus();
    expect(control('note')).toHaveValue('abc');
  });

  it('Esc devuelve la fila al valor que tenía al entrar', async () => {
    const user = userEvent.setup();
    const spy = vi.fn();
    render(<Harness initial={[{ note: 'original' }]} spy={spy} />);
    await user.click(control('note'));
    await user.type(control('note'), 'XYZ');
    expect(control('note')).toHaveValue('originalXYZ');
    await user.keyboard('{Escape}');
    expect(control('note')).toHaveValue('original');
    expect(row('note')).toHaveFocus();
  });

  it('Esc revierte también una propiedad que no existía, y tras Enter solo lo posterior', async () => {
    const user = userEvent.setup();
    render(<Harness />);
    await user.click(control('note'));
    await user.type(control('note'), 'ab');
    await user.keyboard('{Escape}');
    expect(control('note')).toHaveValue('');
    expect(screen.queryByRole('button', { name: 'Quitar note' })).toBeNull();
    await user.click(control('note'));
    await user.type(control('note'), 'ab{Enter}');
    await user.click(control('note'));
    await user.type(control('note'), 'cd');
    await user.keyboard('{Escape}');
    expect(control('note')).toHaveValue('ab');
  });

  it('salir de la fila da el valor por bueno: Esc en otra fila no lo toca', async () => {
    const user = userEvent.setup();
    render(<Harness />);
    await user.click(control('note'));
    await user.type(control('note'), 'ab');
    await user.click(control('name'));
    await user.keyboard('{Escape}');
    expect(control('note')).toHaveValue('ab');
  });

  it('Esc en el editor sin cambios solo devuelve el foco a la fila', async () => {
    const user = userEvent.setup();
    render(<Harness />);
    await user.click(control('note'));
    await user.keyboard('{Escape}');
    expect(row('note')).toHaveFocus();
  });

  it('Enter y F2 en una fila de diálogo abren su diálogo; en una simple, entran al editor', async () => {
    const user = userEvent.setup();
    render(<Harness fields={[{ name: 'body', kind: 'text', required: false, known: true }, ...FIELDS]} />);
    row('body')!.focus();
    await user.keyboard('{Enter}');
    expect(screen.getByRole('dialog')).toBeInTheDocument();
    pressEscape(screen.getByRole('dialog'));
    expect(screen.queryByRole('dialog')).not.toBeInTheDocument();
    expect(row('body')).toHaveFocus();
    row('note')!.focus();
    await user.keyboard('{F2}');
    expect(control('note')).toHaveFocus();
  });
});

describe('PropertyGrid: divisor', () => {
  it('es un separator accesible con valor inicial, límites y teclado', async () => {
    const user = userEvent.setup();
    const onSplitChange = vi.fn();
    render(<Harness onSplitChange={onSplitChange} />);
    const sep = screen.getByRole('separator', { name: 'Ancho de la columna de nombres' });
    expect(sep).toHaveAttribute('aria-valuenow', '38');
    expect(sep).toHaveAttribute('aria-valuemin', '15');
    expect(sep).toHaveAttribute('aria-valuemax', '85');
    sep.focus();
    await user.keyboard('{ArrowRight}');
    expect(sep).toHaveAttribute('aria-valuenow', '40');
    await user.keyboard('{ArrowLeft}{ArrowLeft}');
    expect(sep).toHaveAttribute('aria-valuenow', '36');
    await user.keyboard('{Home}');
    expect(sep).toHaveAttribute('aria-valuenow', '15');
    await user.keyboard('{End}');
    expect(sep).toHaveAttribute('aria-valuenow', '85');
    expect(onSplitChange).toHaveBeenLastCalledWith(85);
    expect(document.querySelector('.pgrid')).toHaveStyle('--pgrid-split: 85%');
  });

  it('se arrastra con el puntero dentro de los límites y se suelta', () => {
    vi.spyOn(Element.prototype, 'getBoundingClientRect').mockReturnValue(new DOMRect(0, 0, 200, 100));
    render(<Harness defaultSplit={20} />);
    const sep = screen.getByRole('separator');
    fireEvent.pointerMove(sep, { clientX: 100, pointerId: 1 });
    expect(sep).toHaveAttribute('aria-valuenow', '20');
    fireEvent.pointerDown(sep, { pointerId: 1, clientX: 40 });
    fireEvent.pointerMove(sep, { clientX: 100, pointerId: 1 });
    expect(sep).toHaveAttribute('aria-valuenow', '50');
    fireEvent.pointerMove(sep, { clientX: 5, pointerId: 1 });
    expect(sep).toHaveAttribute('aria-valuenow', '15');
    fireEvent.pointerMove(sep, { clientX: 1000, pointerId: 1 });
    expect(sep).toHaveAttribute('aria-valuenow', '85');
    fireEvent.pointerUp(sep, { pointerId: 1 });
    fireEvent.pointerMove(sep, { clientX: 100, pointerId: 1 });
    expect(sep).toHaveAttribute('aria-valuenow', '85');
  });
});

describe('PropertyGrid: registro de editores', () => {
  const Custom = ({ value, onChange, control: c }: { value: JsonValue | undefined; onChange: (v: JsonValue | undefined) => void; control: { id: string } }) => (
    <button id={c.id} type="button" onClick={() => onChange('desde-editor')}>
      {`custom:${String(value ?? '-')}`}
    </button>
  );

  it('por nombre gana a por tipo, y por tipo a FIELD_COMPONENTS', async () => {
    const user = userEvent.setup();
    const editors: GridEditors = { byKind: { string: Custom as never }, byName: { note: Custom as never } };
    render(<Harness editors={editors} />);
    expect(control('name').tagName).toBe('BUTTON');
    expect(control('note').tagName).toBe('BUTTON');
    expect(control('mode').tagName).toBe('SELECT');
    await user.click(control('note'));
    expect(control('note')).toHaveTextContent('custom:desde-editor');
  });

  it('un editor por nombre sin registro por tipo sustituye solo a esa propiedad', () => {
    render(<Harness editors={{ byName: { note: Custom as never } }} />);
    expect(control('note').tagName).toBe('BUTTON');
    expect(control('name').tagName).toBe('INPUT');
  });
});

describe('PropertyGrid: varios objetos', () => {
  const two = (a: Props, b: Props): Props[] => [a, b];

  it('uniforme: muestra el valor común', () => {
    render(<Harness initial={two({ note: 'igual', timeout: 5 }, { note: 'igual', timeout: 5 })} />);
    expect(control('note')).toHaveValue('igual');
    expect(control('timeout')).toHaveValue('5');
  });

  it('ausente en todos: campo vacío, sin «Quitar»', () => {
    render(<Harness initial={two({}, {})} />);
    expect(control('note')).toHaveValue('');
    expect(screen.queryByRole('button', { name: 'Quitar note' })).toBeNull();
  });

  it('mixto (valores distintos, o presente en unos y ausente en otros): «(varios valores)» y fila con data-mixed', () => {
    render(<Harness initial={two({ note: 'a', name: 'x' }, { note: 'b' })} />);
    expect(control('note')).toHaveTextContent('(varios valores)');
    expect(control('name')).toHaveTextContent('(varios valores)');
    expect(row('note')).toHaveAttribute('data-mixed', 'true');
    expect(row('timeout')).not.toHaveAttribute('data-mixed');
  });

  it('editar una celda mixta no escribe nada hasta que cambia el valor, y entonces lo escribe en todos', async () => {
    const user = userEvent.setup();
    const spy = vi.fn();
    render(<Harness initial={two({ note: 'a' }, { note: 'b' })} spy={spy} />);
    await user.click(control('note'));
    expect(spy).not.toHaveBeenCalled();
    const input = await waitFor(() => {
      const el = control('note');
      expect(el.tagName).toBe('INPUT');
      return el;
    });
    await waitFor(() => expect(input).toHaveFocus());
    expect(input).toHaveValue('');
    await user.type(input, 'z');
    expect(spy).toHaveBeenCalledWith('note', [
      { index: 0, value: 'z' },
      { index: 1, value: 'z' },
    ]);
    expect(control('note')).toHaveValue('z');
  });

  it('Enter en una fila mixta activa su editor', async () => {
    const user = userEvent.setup();
    render(<Harness initial={two({ note: 'a' }, { note: 'b' })} />);
    row('note')!.focus();
    await user.keyboard('{Enter}');
    await waitFor(() => expect(control('note').tagName).toBe('INPUT'));
  });

  it('Esc en una celda mixta activada la deja como estaba, con los valores originales', async () => {
    const user = userEvent.setup();
    render(<Harness initial={two({ note: 'a' }, { note: 'b' })} />);
    await user.click(control('note'));
    await waitFor(() => expect(control('note').tagName).toBe('INPUT'));
    // El foco llega al editor en el siguiente pintado: Esc solo cuenta cuando ya lo tiene (con la máquina cargada llegaba antes).
    await waitFor(() => expect(control('note')).toHaveFocus());
    await user.keyboard('{Escape}');
    expect(control('note')).toHaveTextContent('(varios valores)');
  });

  it('escribir en una propiedad presente solo en unos la añade a los que no la tenían', async () => {
    const user = userEvent.setup();
    const spy = vi.fn();
    render(<Harness initial={two({ note: 'a' }, {})} spy={spy} />);
    await user.click(control('note'));
    await waitFor(() => expect(control('note').tagName).toBe('INPUT'));
    await user.type(control('note'), 'a');
    // El primero ya tiene «a»: solo cambia el segundo.
    expect(spy).toHaveBeenCalledWith('note', [{ index: 1, value: 'a' }]);
  });

  it('«Quitar» quita en todos los objetos que la tienen', async () => {
    const user = userEvent.setup();
    const spy = vi.fn();
    render(<Harness initial={[{ note: 'a' }, {}, { note: 'c' }]} spy={spy} />);
    await user.click(screen.getByRole('button', { name: 'Quitar note' }));
    expect(spy).toHaveBeenCalledWith('note', [
      { index: 0, value: undefined },
      { index: 2, value: undefined },
    ]);
    expect(control('note')).toHaveValue('');
  });

  it('en negrita si alguno se desvía del defecto', () => {
    render(<Harness initial={two({ timeout: 30 }, { timeout: 99 })} />);
    expect(row('timeout')).toHaveClass('pgrid__row--modified');
  });

  it('no está en negrita si todos son el defecto o ausentes', () => {
    render(<Harness initial={two({ timeout: 30 }, {})} />);
    expect(row('timeout')).not.toHaveClass('pgrid__row--modified');
  });

  it('un desplegable con valores distintos pide activarlo y escribe en todos', async () => {
    const user = userEvent.setup();
    const spy = vi.fn();
    render(<Harness initial={two({ mode: 'fast' }, { mode: 'slow' })} spy={spy} />);
    await user.click(control('mode'));
    await waitFor(() => expect(control('mode').tagName).toBe('SELECT'));
    await user.selectOptions(control('mode'), 'slow');
    expect(spy).toHaveBeenCalledWith('mode', [{ index: 0, value: 'slow' }]);
    expect(control('mode')).toHaveValue('1');
  });

  it('con tres objetos y un valor mixto, Esc tras editar devuelve a cada uno su valor', async () => {
    const user = userEvent.setup();
    const spy = vi.fn();
    render(<Harness initial={[{ note: 'a' }, { note: 'b' }, {}]} spy={spy} />);
    await user.click(control('note'));
    await waitFor(() => expect(control('note').tagName).toBe('INPUT'));
    await user.type(control('note'), 'q');
    expect(spy).toHaveBeenLastCalledWith('note', [
      { index: 0, value: 'q' },
      { index: 1, value: 'q' },
      { index: 2, value: 'q' },
    ]);
    await user.keyboard('{Escape}');
    expect(spy).toHaveBeenLastCalledWith('note', [
      { index: 0, value: 'a' },
      { index: 1, value: 'b' },
      { index: 2, value: undefined },
    ]);
    await act(async () => {});
    expect(control('note')).toHaveTextContent('(varios valores)');
  });
});

describe('PropertyGrid: propiedades complejas en un diálogo', () => {
  const COMPLEX: FieldDescriptor[] = [
    { name: 'tools', kind: 'tools', required: false, known: true, description: 'Tools que puede usar.' },
    { name: 'prompt', kind: 'text', required: false, known: true },
    { name: 'tags', kind: 'stringList', required: false, known: true },
    { name: 'extra', kind: 'json', required: false, known: true },
    ...FIELDS,
  ];
  const ctx: FieldContext = {
    profiles: [],
    prompts: [],
    tools: [
      { name: 'read_file', description: 'Lee.', source: 'FileTools', parameters: { type: 'object' } },
      { name: 'grep', description: 'Busca.', source: 'FileTools', parameters: { type: 'object' } },
    ],
  };
  const open = async (user: ReturnType<typeof userEvent.setup>, name: string) => {
    await user.click(screen.getByRole('button', { name: `Editar ${name}` }));
    return screen.getByRole('dialog');
  };

  it('la celda es una sola línea: resumen de solo lectura y «…», sin editor dentro de la fila', () => {
    render(<Harness fields={COMPLEX} context={ctx} initial={[{ tools: ['read_file', 'grep', 'x'], prompt: 'Hola\nmundo', tags: ['a', 'b', 'c', 'd'], extra: { k: 1 } }]} />);
    expect(row('tools')).toHaveTextContent('3 tools');
    expect(row('prompt')).toHaveTextContent('Hola …');
    expect(row('tags')).toHaveTextContent('[a, b, +2]');
    expect(row('extra')).toHaveTextContent('{…} 1 clave');
    for (const name of ['tools', 'prompt', 'tags', 'extra']) {
      expect(row(name)!.querySelector('textarea, fieldset, [role="group"]')).toBeNull();
      expect(within(row(name)!).getByRole('button', { name: `Editar ${name}` })).toBeInTheDocument();
    }
    expect(row('name')!.querySelector('input[type="text"]')).not.toBeNull();
  });

  it('vacío: marcador tenue «(vacío)»', () => {
    render(<Harness fields={COMPLEX} context={ctx} />);
    expect(row('tools')).toHaveTextContent('(vacío)');
  });

  it('el botón «…» abre el diálogo con el editor; Aceptar escribe una sola vez', async () => {
    const user = userEvent.setup();
    const spy = vi.fn();
    render(<Harness fields={COMPLEX} context={ctx} spy={spy} />);
    const dialog = await open(user, 'tools');
    await user.click(within(dialog).getByLabelText('read_file'));
    await user.click(within(dialog).getByLabelText('grep'));
    expect(spy).not.toHaveBeenCalled();
    await user.click(within(dialog).getByRole('button', { name: 'Aceptar' }));
    expect(spy).toHaveBeenCalledTimes(1);
    expect(spy).toHaveBeenCalledWith('tools', [{ index: 0, value: ['read_file', 'grep'] }]);
    expect(screen.queryByRole('dialog')).not.toBeInTheDocument();
    expect(row('tools')).toHaveTextContent('2 tools');
    expect(row('tools')).toHaveAttribute('data-modified', 'true');
  });

  it('Cancelar y Esc descartan', async () => {
    const user = userEvent.setup();
    const spy = vi.fn();
    render(<Harness fields={COMPLEX} context={ctx} spy={spy} />);
    let dialog = await open(user, 'tools');
    await user.click(within(dialog).getByLabelText('grep'));
    await user.click(within(dialog).getByRole('button', { name: 'Cancelar' }));
    dialog = await open(user, 'tools');
    expect(within(dialog).getByLabelText('grep')).not.toBeChecked();
    await user.click(within(dialog).getByLabelText('grep'));
    pressEscape(dialog);
    expect(screen.queryByRole('dialog')).not.toBeInTheDocument();
    expect(spy).not.toHaveBeenCalled();
  });

  it('el doble clic en la fila abre el diálogo', async () => {
    const user = userEvent.setup();
    render(<Harness fields={COMPLEX} context={ctx} />);
    await user.dblClick(row('prompt')!.querySelector('.pgrid__name label')!);
    expect(screen.getByRole('dialog')).toBeInTheDocument();
  });

  it('el doble clic en una casilla la alterna y en un desplegable pasa al siguiente valor', async () => {
    const user = userEvent.setup();
    const spy = vi.fn();
    render(<Harness fields={[{ name: 'on', kind: 'boolean', required: false, known: true, defaultValue: false }, ...FIELDS]} spy={spy} />);
    await user.dblClick(row('on')!.querySelector('.pgrid__name label')!);
    expect(spy).toHaveBeenCalledWith('on', [{ index: 0, value: true }]);
    await user.dblClick(row('mode')!.querySelector('.pgrid__name label')!);
    expect(spy).toHaveBeenCalledWith('mode', [{ index: 0, value: 'fast' }]);
  });

  it('un JSON mal formado deshabilita Aceptar', async () => {
    const user = userEvent.setup();
    render(<Harness fields={COMPLEX} context={ctx} />);
    const dialog = await open(user, 'extra');
    await user.click(within(dialog).getByRole('textbox'));
    await user.keyboard('{{');
    expect(within(dialog).getByRole('button', { name: 'Aceptar' })).toBeDisabled();
    await user.click(within(dialog).getByRole('button', { name: 'Cancelar' }));
    expect(row('extra')).toHaveTextContent('(vacío)');
  });

  it('varios objetos con valores distintos: el diálogo avisa, no escribe si no se toca y escribe en todos si se toca', async () => {
    const user = userEvent.setup();
    const spy = vi.fn();
    render(<Harness fields={COMPLEX} context={ctx} spy={spy} initial={[{ tools: ['read_file'] }, { tools: ['grep'] }]} />);
    expect(row('tools')).toHaveTextContent('(varios valores)');
    let dialog = await open(user, 'tools');
    expect(within(dialog).getByRole('note')).toHaveTextContent('difiere entre los 2');
    await user.click(within(dialog).getByRole('button', { name: 'Aceptar' }));
    expect(spy).not.toHaveBeenCalled();
    dialog = await open(user, 'tools');
    await user.click(within(dialog).getByLabelText('read_file'));
    await user.click(within(dialog).getByRole('button', { name: 'Aceptar' }));
    expect(spy).toHaveBeenCalledTimes(1);
    // El objeto 0 ya tenía ['read_file']: no se le escribe nada.
    expect(spy).toHaveBeenCalledWith('tools', [{ index: 1, value: ['read_file'] }]);
  });

  it('con el paquete sin confiar, el diálogo de tools lo explica y ofrece «Confiar…»', async () => {
    const user = userEvent.setup();
    const onTrust = vi.fn();
    render(<Harness fields={COMPLEX} context={{ ...ctx, tools: [], toolsTrust: { message: 'Confía en el paquete para ver las tools.', onTrust } }} />);
    expect(row('tools')).toHaveTextContent('confía en el paquete');
    const dialog = await open(user, 'tools');
    expect(within(dialog).getByRole('note')).toHaveTextContent('Confía en el paquete para ver las tools.');
    expect(within(dialog).queryByText(/No hay tools disponibles/)).not.toBeInTheDocument();
    await user.click(within(dialog).getByRole('button', { name: 'Confiar…' }));
    expect(onTrust).toHaveBeenCalledTimes(1);
  });
});
