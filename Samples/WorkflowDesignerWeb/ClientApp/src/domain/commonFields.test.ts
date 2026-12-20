// Parte pura de la edición multiselección: campos comunes, agregación de valores, cambios por step, categorías y slots.
import { describe, expect, it } from 'vitest';
import type { HookSlotDto } from '../api/types';
import type { FieldDescriptor } from '../features/inspector/schemaToFields';
import {
  aggregateValues,
  categoryOf,
  changesFor,
  commonFields,
  commonSlots,
  editorValue,
  isModified,
  jsonEqual,
  normalizeSignature,
  revertChanges,
  sameSignature,
} from './commonFields';

const field = (name: string, extra: Partial<FieldDescriptor> = {}): FieldDescriptor => ({ name, kind: 'string', required: false, known: true, ...extra });

describe('jsonEqual', () => {
  it('compara escalares, listas y objetos de forma estructural', () => {
    expect(jsonEqual(1, 1)).toBe(true);
    expect(jsonEqual(1, '1')).toBe(false);
    expect(jsonEqual(null, null)).toBe(true);
    expect(jsonEqual(null, undefined)).toBe(false);
    expect(jsonEqual(undefined, undefined)).toBe(true);
    expect(jsonEqual([1, 2], [1, 2])).toBe(true);
    expect(jsonEqual([1, 2], [2, 1])).toBe(false);
    expect(jsonEqual([1], [1, 2])).toBe(false);
    expect(jsonEqual({ a: 1, b: [1] }, { b: [1], a: 1 })).toBe(true);
    expect(jsonEqual({ a: 1 }, { a: 1, b: 2 })).toBe(false);
    expect(jsonEqual({ a: 1 }, { b: 1 })).toBe(false);
    expect(jsonEqual([], {})).toBe(false);
  });
});

describe('commonFields', () => {
  it('sin steps no hay campos; con uno se devuelven tal cual', () => {
    expect(commonFields([])).toEqual([]);
    const a = [field('x'), field('y', { kind: 'number' })];
    expect(commonFields([a])).toEqual(a);
  });

  it('intersecta por nombre y por tipo de campo, en el orden del primero', () => {
    const a = [field('a'), field('b', { kind: 'number' }), field('c'), field('d', { kind: 'boolean' })];
    const b = [field('d', { kind: 'boolean' }), field('c'), field('b', { kind: 'string' }), field('a')];
    expect(commonFields([a, b]).map((f) => f.name)).toEqual(['a', 'c', 'd']);
  });

  it('una propiedad que falta en algún step no es común', () => {
    const r = commonFields([[field('a'), field('b')], [field('a'), field('b')], [field('a')]]);
    expect(r.map((f) => f.name)).toEqual(['a']);
  });

  it('el mismo nombre con otro tipo de campo no es común', () => {
    expect(commonFields([[field('x', { kind: 'text' })], [field('x', { kind: 'string' })]])).toEqual([]);
  });

  it('obligatoria solo si lo es en todos', () => {
    const r = commonFields([[field('a', { required: true }), field('b', { required: true })], [field('a', { required: true }), field('b')]]);
    expect(r.find((f) => f.name === 'a')!.required).toBe(true);
    expect(r.find((f) => f.name === 'b')!.required).toBe(false);
  });

  it('el valor por defecto se conserva si coincide y se descarta si difiere', () => {
    const r = commonFields([
      [field('a', { defaultValue: 3 }), field('b', { defaultValue: 'x' })],
      [field('a', { defaultValue: 3 }), field('b', { defaultValue: 'y' })],
    ]);
    expect(r.find((f) => f.name === 'a')!.defaultValue).toBe(3);
    expect('defaultValue' in r.find((f) => f.name === 'b')!).toBe(false);
  });

  it('known solo si lo es en todos; literal si lo es en alguno', () => {
    const [r] = commonFields([[field('a', { known: false })], [field('a', { literal: true })]]);
    expect(r).toMatchObject({ known: false, literal: true });
    const [s] = commonFields([[field('a')], [field('a')]]);
    expect(s!.known).toBe(true);
    expect(s!.literal).toBeUndefined();
  });

  it('enum: ofrece solo las opciones comunes y descarta el campo si no hay ninguna', () => {
    const e = (options: string[]) => field('mode', { kind: 'enum', options });
    expect(commonFields([[e(['a', 'b', 'c'])], [e(['c', 'b'])]])[0]!.options).toEqual(['b', 'c']);
    expect(commonFields([[e(['a'])], [e(['b'])]])).toEqual([]);
  });

  it('number: entero solo si todos lo son y se aplica el rango más estricto', () => {
    const n = (extra: Partial<FieldDescriptor>) => field('n', { kind: 'number', ...extra });
    const [r] = commonFields([[n({ integer: true, min: 1, max: 10 })], [n({ integer: false, min: 3 })], [n({ integer: true, max: 8 })]]);
    expect(r).toMatchObject({ integer: false, min: 3, max: 8 });
    const [q] = commonFields([[n({ integer: true })], [n({ integer: true })]]);
    expect(q!.integer).toBe(true);
    expect(q!.min).toBeUndefined();
    expect(q!.max).toBeUndefined();
  });

  it('profile y otros tipos sin opciones propias son comunes entre tipos de step distintos', () => {
    const r = commonFields([[field('profileName', { kind: 'profile' })], [field('profileName', { kind: 'profile', description: 'otro' })]]);
    expect(r).toHaveLength(1);
    expect(r[0]!.description).toBeUndefined();
  });
});

describe('aggregateValues / editorValue', () => {
  it('ausente cuando ninguno la tiene (o no hay steps)', () => {
    expect(aggregateValues([])).toEqual({ state: 'absent' });
    expect(aggregateValues([undefined, undefined])).toEqual({ state: 'absent' });
  });

  it('uniforme cuando todos tienen el mismo valor, también estructurado', () => {
    expect(aggregateValues([5])).toEqual({ state: 'uniform', value: 5 });
    expect(aggregateValues([{ a: 1, b: 2 }, { b: 2, a: 1 }])).toEqual({ state: 'uniform', value: { a: 1, b: 2 } });
    expect(aggregateValues([false, false])).toEqual({ state: 'uniform', value: false });
    expect(aggregateValues([null, null])).toEqual({ state: 'uniform', value: null });
  });

  it('mixto cuando difieren o cuando está presente en unos y ausente en otros', () => {
    expect(aggregateValues([1, 2])).toEqual({ state: 'mixed' });
    expect(aggregateValues([1, undefined])).toEqual({ state: 'mixed' });
    expect(aggregateValues([undefined, 1])).toEqual({ state: 'mixed' });
    expect(aggregateValues([[1], [2]])).toEqual({ state: 'mixed' });
  });

  it('el editor solo recibe el valor uniforme', () => {
    expect(editorValue({ state: 'uniform', value: 'x' })).toBe('x');
    expect(editorValue({ state: 'mixed' })).toBeUndefined();
    expect(editorValue({ state: 'absent' })).toBeUndefined();
  });
});

describe('isModified', () => {
  it('ausente no cuenta; presente distinto del defecto sí; igual al defecto no', () => {
    expect(isModified([undefined], { defaultValue: 3 })).toBe(false);
    expect(isModified([3], { defaultValue: 3 })).toBe(false);
    expect(isModified([4], { defaultValue: 3 })).toBe(true);
  });

  it('sin defecto declarado, cualquier valor presente cuenta (también false y cadena vacía)', () => {
    expect(isModified([false], {})).toBe(true);
    expect(isModified([''], {})).toBe(true);
    expect(isModified([undefined], {})).toBe(false);
  });

  it('en una selección basta con que uno se desvíe', () => {
    expect(isModified([3, undefined, 3], { defaultValue: 3 })).toBe(false);
    expect(isModified([3, undefined, 9], { defaultValue: 3 })).toBe(true);
  });
});

describe('changesFor / revertChanges', () => {
  it('escribe el valor en todos los steps que no lo tienen ya', () => {
    expect(changesFor([1, 2, undefined], 2)).toEqual([
      { index: 0, value: 2 },
      { index: 2, value: 2 },
    ]);
  });

  it('quitar (undefined) solo toca los que tienen la propiedad', () => {
    expect(changesFor([1, undefined, 3], undefined)).toEqual([
      { index: 0, value: undefined },
      { index: 2, value: undefined },
    ]);
  });

  it('no hay cambios si ya es igual en todos', () => {
    expect(changesFor([{ a: 1 }, { a: 1 }], { a: 1 })).toEqual([]);
    expect(changesFor([], 1)).toEqual([]);
  });

  it('revertir devuelve a cada step su valor anterior y omite los que no cambiaron', () => {
    expect(revertChanges([9, 9, 3], [1, undefined, 3])).toEqual([
      { index: 0, value: 1 },
      { index: 1, value: undefined },
    ]);
    expect(revertChanges([1, 2], [1, 2])).toEqual([]);
  });
});

describe('categoryOf', () => {
  it('clasifica por known, required y defaultValue', () => {
    expect(categoryOf({ known: true, required: true })).toBe('required');
    expect(categoryOf({ known: true, required: false, defaultValue: 0 })).toBe('default');
    expect(categoryOf({ known: true, required: false, defaultValue: false })).toBe('default');
    expect(categoryOf({ known: true, required: false })).toBe('optional');
    expect(categoryOf({ known: false, required: false })).toBe('other');
  });
});

describe('slots comunes y firmas', () => {
  const slot = (name: string, signature: string): HookSlotDto => ({ name, signature });

  it('un slot es común con el mismo nombre y la misma firma', () => {
    const a = [slot('onFinalize', 'Func<FinalizeArgs, Task>'), slot('postProcess', 'HookAround<PostProcessArgs, IStepResult>'), slot('extra', 'Action')];
    const b = [slot('postProcess', 'HookAround<PostProcessArgs, IStepResult>'), slot('onFinalize', 'Func<OtherArgs, Task>'), slot('extra', 'Action')];
    expect(commonSlots([a, b]).map((s) => s.name)).toEqual(['postProcess', 'extra']);
    expect(commonSlots([])).toEqual([]);
    expect(commonSlots([a])).toEqual(a);
  });

  it('la firma se compara como texto normalizado', () => {
    expect(sameSignature('Func<A, Task>', 'Func<A,Task>')).toBe(true);
    expect(sameSignature(' Func<A,  Task> ', 'Func<A, Task>')).toBe(true);
    expect(sameSignature('Func<A, Task>', 'Func<B, Task>')).toBe(false);
    expect(sameSignature('Action<A>', 'Func<A, Task>')).toBe(false);
    expect(normalizeSignature('Func<ValidateArgs, Task<(bool IsValid, string? Error)>>')).toBe(
      normalizeSignature('Func<ValidateArgs,Task<(bool IsValid,string? Error)>>'),
    );
  });
});
