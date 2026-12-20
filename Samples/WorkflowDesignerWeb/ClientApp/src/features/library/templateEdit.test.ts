import { describe, expect, it } from 'vitest';
import type { JsonSchema } from '../../api/types';
import { defaultError, draftErrors, fromDrafts, toDrafts, type ParamDraft } from './templateEdit';

const schema: JsonSchema = {
  type: 'object',
  properties: {
    perfil: { type: 'string', description: 'Perfil LLM', 'x-editor': 'profile' },
    n: { type: 'integer', minimum: 1, default: 3 },
    activo: { type: 'boolean', default: true },
    lista: { type: 'array', items: { type: 'string' } },
  },
  required: ['perfil'],
  additionalProperties: false,
};

describe('toDrafts / fromDrafts', () => {
  it('lleva el esquema a filas y de vuelta sin perder lo que no se edita (mínimos, tipos no editables, additionalProperties)', () => {
    const drafts = toDrafts(schema);
    expect(drafts.map((d) => [d.name, d.type, d.required, d.editor, d.defaultText])).toEqual([
      ['perfil', 'string', true, 'profile', ''],
      ['n', 'integer', false, '', '3'],
      ['activo', 'boolean', false, '', 'true'],
      ['lista', null, false, '', ''],
    ]);
    expect(fromDrafts(drafts, schema)).toEqual(schema);
  });

  it('`x-editor: role` se lee como profile y se guarda como profile', () => {
    const old: JsonSchema = { type: 'object', properties: { quien: { type: 'string', 'x-editor': 'role' } } };
    const drafts = toDrafts(old);
    expect(drafts[0]?.editor).toBe('profile');
    expect(fromDrafts(drafts, old)?.properties?.quien).toMatchObject({ 'x-editor': 'profile' });
  });

  it('aplica la descripción, el valor por defecto con su tipo, la obligatoriedad y el selector', () => {
    const drafts = toDrafts(schema).map((d): ParamDraft => {
      if (d.name === 'perfil') return { ...d, description: 'Quién', editor: 'prompt', required: false };
      if (d.name === 'n') return { ...d, defaultText: '9', required: true };
      if (d.name === 'activo') return { ...d, defaultText: 'false' };
      return d;
    });
    const result = fromDrafts(drafts, schema)!;
    expect(result.properties).toMatchObject({
      perfil: { type: 'string', description: 'Quién', 'x-editor': 'prompt' },
      n: { type: 'integer', minimum: 1, default: 9 },
      activo: { type: 'boolean', default: false },
    });
    expect(result.required).toEqual(['n']);
  });

  it('un valor por defecto vacío lo quita; sin parámetros no hay esquema y sin obligatorios no hay `required`', () => {
    const drafts = toDrafts(schema).map((d) => (d.name === 'n' ? { ...d, defaultText: '' } : { ...d, required: false }));
    const result = fromDrafts(drafts, schema)!;
    expect(result.properties!.n).not.toHaveProperty('default');
    expect(result).not.toHaveProperty('required');
    expect(fromDrafts([], schema)).toBeUndefined();
    expect(toDrafts(undefined)).toEqual([]);
  });

  it('un parámetro nuevo entra con su tipo', () => {
    const added: ParamDraft = { name: 'extra', type: 'number', description: '', defaultText: '1.5', required: false, editor: '', added: true };
    expect(fromDrafts([added], undefined)!.properties).toEqual({ extra: { type: 'number', default: 1.5 } });
  });
});

describe('errores de las filas', () => {
  const base: ParamDraft = { name: 'x', type: 'integer', description: '', defaultText: '', required: false, editor: '' };

  it('el valor por defecto debe ser del tipo', () => {
    expect(defaultError({ ...base, defaultText: '4' })).toBeNull();
    expect(defaultError({ ...base, defaultText: '4.5' })).toBe('Debe ser un entero.');
    expect(defaultError({ ...base, defaultText: 'a' })).toBe('Debe ser un número.');
    expect(defaultError({ ...base, type: 'boolean', defaultText: 'si' })).toBe('Debe ser true o false.');
    expect(defaultError({ ...base, type: 'string', defaultText: 'lo que sea' })).toBeNull();
    expect(defaultError({ ...base, type: null, defaultText: '???' })).toBeNull();
  });

  it('un nombre nuevo sigue las reglas del Core; los existentes no se vuelven a comprobar; repetidos, error', () => {
    expect(draftErrors([{ ...base, name: 'bien', added: true }])).toEqual({});
    expect(draftErrors([{ ...base, name: 'id', added: true }])).toHaveProperty('id');
    expect(draftErrors([{ ...base, name: '' , added: true }])).toHaveProperty('');
    expect(draftErrors([base, { ...base, name: 'x', added: true }])).toEqual({ x: '«x» está repetido.' });
  });
});
