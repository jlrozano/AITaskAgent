// Qué campos van a un diálogo y cómo se resume cada tipo en la celda.
import { describe, expect, it } from 'vitest';
import type { FieldKind } from '../schemaToFields';
import { summarize, usesDialog } from './summary';

const d = (kind: FieldKind, extra: Record<string, unknown> = {}) => ({ name: 'p', kind, required: false, known: true, ...extra });
const ctx = { prompts: ['plantilla'] };

describe('usesDialog', () => {
  it('los voluminosos van a un diálogo y los simples a la celda', () => {
    const dialog: FieldKind[] = ['text', 'code', 'prompt', 'stringList', 'intList', 'stringMap', 'tools', 'scriptNames', 'json'];
    const simple: FieldKind[] = ['string', 'number', 'boolean', 'enum', 'profile'];
    expect(dialog.every((k) => usesDialog({ kind: k }))).toBe(true);
    expect(simple.some((k) => usesDialog({ kind: k }))).toBe(false);
  });
});

describe('summarize', () => {
  it('tools: número de tools, con los nombres en el tooltip', () => {
    expect(summarize(d('tools'), ['a', 'b', 'c'], ctx)).toMatchObject({ text: '3 tools', title: 'a, b, c', placeholder: false });
    expect(summarize(d('tools'), ['a'], ctx).text).toBe('1 tool');
  });

  it('texto y código: primera línea con elipsis si hay más o es larga', () => {
    expect(summarize(d('text'), 'una línea', ctx).text).toBe('una línea');
    expect(summarize(d('code'), '\n  return 1;\nmás', ctx)).toMatchObject({ text: 'return 1; …', title: '\n  return 1;\nmás' });
    expect(summarize(d('text'), 'x'.repeat(100), ctx).text).toBe(`${'x'.repeat(60)}…`);
  });

  it('prompt: una plantilla del workspace se nombra', () => {
    expect(summarize(d('prompt'), 'plantilla', ctx).text).toBe('«plantilla» (plantilla)');
    expect(summarize(d('prompt'), 'Hola', ctx).text).toBe('Hola');
  });

  it('listas: los dos primeros y «+n»', () => {
    expect(summarize(d('stringList'), ['a', 'b'], ctx).text).toBe('[a, b]');
    expect(summarize(d('stringList'), ['a', 'b', 'c', 'd'], ctx).text).toBe('[a, b, +2]');
    expect(summarize(d('intList'), [1, 2, 3], ctx).text).toBe('[1, 2, +1]');
  });

  it('mapas y JSON: número de claves o de elementos', () => {
    expect(summarize(d('stringMap'), { a: '1', b: '2', c: '3', d: '4' }, ctx).text).toBe('{…} 4 claves');
    expect(summarize(d('json'), { a: 1 }, ctx).text).toBe('{…} 1 clave');
    expect(summarize(d('json'), [1, 2], ctx).text).toBe('[…] 2 elementos');
    expect(summarize(d('json'), 5, ctx).text).toBe('5');
  });

  it('vacío: «(vacío)» o el valor por defecto, ambos tenues', () => {
    expect(summarize(d('tools'), undefined, ctx)).toMatchObject({ text: '(vacío)', placeholder: true });
    expect(summarize(d('stringList'), [], ctx)).toMatchObject({ text: '(vacío)', placeholder: true });
    expect(summarize(d('stringList', { defaultValue: ['x'] }), undefined, ctx)).toMatchObject({ text: '[x] (por defecto)', placeholder: true });
  });

  it('tools sin confianza: el marcador explica por qué no hay lista', () => {
    const s = summarize(d('tools'), undefined, { prompts: [], toolsTrust: { message: 'Confía.' } });
    expect(s).toMatchObject({ text: '(confía en el paquete para ver las tools)', placeholder: true, title: 'Confía.' });
    // Con valor, se resume el valor aunque falte la lista.
    expect(summarize(d('tools'), ['a'], { prompts: [], toolsTrust: { message: 'Confía.' } }).text).toBe('1 tool');
  });
});
