import { describe, expect, it } from 'vitest';
import type { JsonSchema } from '../../api/types';
import { describeSchemaKeys, exampleFromSchema, exampleTextFromSchema, validateAgainstSchema } from './runInputFromSchema';

const storyRequest: JsonSchema = {
  type: 'object',
  properties: { message: { type: 'string', description: 'x' } },
  required: ['message'],
  additionalProperties: false,
};

describe('exampleFromSchema', () => {
  it('StoryRequest: solo `message` con cadena vacía', () => {
    expect(exampleFromSchema(storyRequest)).toEqual({ message: '' });
    expect(exampleTextFromSchema(storyRequest)).toBe('{\n  "message": ""\n}');
  });

  it('valores por tipo, default, examples y enum[0]; las opcionales no se añaden', () => {
    const schema: JsonSchema = {
      type: 'object',
      required: ['s', 'n', 'i', 'b', 'a', 'd', 'e', 'x', 'o'],
      properties: {
        s: { type: 'string' },
        n: { type: 'number' },
        i: { type: 'integer' },
        b: { type: 'boolean' },
        a: { type: 'array', items: { type: 'string' } },
        d: { type: 'string', default: 'hola' },
        e: { type: 'string', enum: ['uno', 'dos'] },
        x: { type: 'string', examples: ['ej'] },
        o: { type: 'object', required: ['k'], properties: { k: { type: 'number' }, z: { type: 'string' } } },
        extra: { type: 'string' },
      },
    };
    expect(exampleFromSchema(schema)).toEqual({ s: '', n: 0, i: 0, b: false, a: [], d: 'hola', e: 'uno', x: 'ej', o: { k: 0 } });
  });

  it('limita la profundidad de objetos recursivos y tolera schemas raros', () => {
    const deep: JsonSchema = { type: 'object', required: ['n'], properties: {} };
    deep.properties!.n = deep;
    expect(JSON.stringify(exampleFromSchema(deep))).toBe('{"n":{"n":{"n":{"n":{}}}}}');
    expect(exampleFromSchema({ oneOf: [{ type: 'number' }] })).toBe(0);
    expect(exampleFromSchema({ $ref: '#/x' })).toBeNull();
    expect(exampleFromSchema(null)).toBeNull();
  });
});

describe('describeSchemaKeys', () => {
  it('lista obligatorias primero y recorta', () => {
    const schema: JsonSchema = { properties: { a: { type: 'number' }, message: { type: 'string' } }, required: ['message'] };
    expect(describeSchemaKeys(schema)).toEqual(['message (string, obligatoria)', 'a (number, opcional)']);
    expect(describeSchemaKeys({ properties: { a: {}, b: {}, c: {} } }, 2)).toEqual(['a (any, opcional)', 'b (any, opcional)', '… y 1 más']);
    expect(describeSchemaKeys({ type: 'string' })).toEqual([]);
  });
});

describe('validateAgainstSchema', () => {
  it('el caso del error real: falta message y sobra text', () => {
    expect(validateAgainstSchema({ text: 'hola' }, storyRequest)).toEqual([
      '#/message: falta la propiedad obligatoria.',
      '#/text: propiedad no admitida por el schema.',
    ]);
  });

  it('acepta una entrada válida y el ejemplo generado', () => {
    expect(validateAgainstSchema({ message: 'hi' }, storyRequest)).toEqual([]);
    expect(validateAgainstSchema(exampleFromSchema(storyRequest), storyRequest)).toEqual([]);
  });

  it('comprueba el tipo, también anidado, y no juzga $ref/oneOf', () => {
    expect(validateAgainstSchema([], storyRequest)).toEqual(['#: se esperaba object y es array.']);
    expect(validateAgainstSchema({ message: 3 }, storyRequest)).toEqual(['#/message: se esperaba string y es number.']);
    expect(validateAgainstSchema({ a: 1.5 }, { properties: { a: { type: 'integer' } } })).toHaveLength(1);
    expect(validateAgainstSchema({ x: 1 }, { $ref: '#/definitions/y' })).toEqual([]);
    expect(validateAgainstSchema({ x: 1 }, null)).toEqual([]);
  });

  it('permite adicionales cuando el schema no lo prohíbe', () => {
    expect(validateAgainstSchema({ message: 'a', otra: 1 }, { ...storyRequest, additionalProperties: undefined })).toEqual([]);
  });
});
