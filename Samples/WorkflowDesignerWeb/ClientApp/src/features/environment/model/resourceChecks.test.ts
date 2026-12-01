import { describe, expect, it } from 'vitest';
import { sampleDocument, step } from '../../../test/documents';
import { formatJsonText, parseSchemaText, scanTemplate, schemaUsage } from './resourceChecks';

describe('parseSchemaText', () => {
  it('acepta un objeto de JSON Schema', () => {
    expect(parseSchemaText('{"type":"object","properties":{}}')).toMatchObject({ ok: true });
    expect(parseSchemaText('{}')).toMatchObject({ ok: true });
    expect(parseSchemaText('{"type":["string","null"]}')).toMatchObject({ ok: true });
  });

  it('rechaza lo que no parsea, lo que no es objeto y lo que no tiene palabras de schema', () => {
    expect(parseSchemaText('{oops')).toMatchObject({ ok: false, error: expect.stringMatching(/JSON no válido/) });
    expect(parseSchemaText('[1]')).toMatchObject({ ok: false, error: expect.stringMatching(/objeto/) });
    expect(parseSchemaText('"x"')).toMatchObject({ ok: false });
    expect(parseSchemaText('{"foo":1}')).toMatchObject({ ok: false, error: expect.stringMatching(/palabra clave/) });
    expect(parseSchemaText('{"type":"banana"}')).toMatchObject({ ok: false, error: expect.stringMatching(/type/) });
  });

  it('formatea con sangría de 2 o devuelve null', () => {
    expect(formatJsonText('{"a":1}')).toBe('{\n  "a": 1\n}');
    expect(formatJsonText('{')).toBeNull();
  });
});

describe('schemaUsage', () => {
  it('lista los steps (a cualquier profundidad) que usan el schema', () => {
    const doc = sampleDocument();
    doc.steps[0] = step('a', 'LlmStep', { outputSchema: 'Out' });
    doc.steps[2]!.containers!.steps = [step('l1', 'LlmStep', { inputSchema: 'Out' })];
    expect(schemaUsage(doc, 'Out')).toEqual([
      { stepId: 'a', field: 'outputSchema' },
      { stepId: 'l1', field: 'inputSchema' },
    ]);
    expect(schemaUsage(doc, 'Nada')).toEqual([]);
  });
});

describe('scanTemplate', () => {
  it('detecta las expresiones {{ ... }} sin repetir', () => {
    expect(scanTemplate('Hola {{ input.name }} y {{input.name}} y {{ context.x }}').variables).toEqual(['input.name', 'context.x']);
  });

  it('avisa de llaves sin pareja', () => {
    expect(scanTemplate('{{ ok }} y {{ roto').unbalanced).toBe(true);
    expect(scanTemplate('{{ ok }}').unbalanced).toBe(false);
  });
});
