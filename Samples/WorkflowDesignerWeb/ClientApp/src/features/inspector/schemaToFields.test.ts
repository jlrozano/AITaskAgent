import { describe, expect, it } from 'vitest';
import { mockCatalog } from '../../api/mockData';
import type { JsonSchema } from '../../api/types';
import { schemaToFields, unknownFields } from './schemaToFields';

const params = (tag: string) => mockCatalog.steps.find((s) => s.tag === tag)!.parameters;
const kinds = (tag: string) => Object.fromEntries(schemaToFields(params(tag), tag).map((f) => [f.name, f.kind]));

describe('schemaToFields con el catálogo mock', () => {
  it('LlmStep: perfil, prompts, booleano', () => {
    expect(kinds('LlmStep')).toEqual({ profileName: 'profile', systemPrompt: 'prompt', userPrompt: 'prompt', useConversationHistory: 'boolean', tools: 'tools', timeout: 'number' });
  });
  it('ScriptStep: código y enteros con límites', () => {
    expect(kinds('ScriptStep')).toEqual({
      script: 'code',
      timeoutMs: 'number',
      maxHeapMb: 'number',
      maxStackKb: 'number',
      uses: 'scriptNames',
      allow: 'scriptNames',
      maxCalls: 'number',
      maxCallKb: 'number',
      timeout: 'number',
    });
    const fields = schemaToFields(params('ScriptStep'), 'ScriptStep');
    expect(fields.find((f) => f.name === 'maxHeapMb')).toMatchObject({ integer: true, min: 8, max: 128, defaultValue: 64, required: false });
    expect(fields[0]).toMatchObject({ language: 'javascript', required: true });
  });
  it('SwitchStep.on es un string de plantilla; Loop y Parallel son números', () => {
    expect(kinds('SwitchStep')).toEqual({ on: 'string', timeout: 'number' });
    expect(kinds('LoopStep')).toEqual({ maxIterations: 'number', outputIterationToMetadata: 'string', timeout: 'number' });
    expect(kinds('ParallelStep')).toEqual({ maxDegreeOfParallelism: 'number', timeout: 'number' });
  });
  it('un step sin parámetros no da campos', () => {
    expect(schemaToFields(params('GroupStep'), 'GroupStep').map((f) => f.name)).toEqual(['timeout']);
    expect(schemaToFields(undefined)).toEqual([]);
  });
});

describe('timeout de un step: segundos', () => {
  it('todos los tipos lo ofrecen como entero ≥ 1, opcional y con la ayuda en segundos', () => {
    for (const step of mockCatalog.steps) {
      const field = schemaToFields(step.parameters, step.tag).find((f) => f.name === 'timeout');
      expect(field, step.tag).toMatchObject({ kind: 'number', integer: true, min: 1, required: false, known: true });
      expect(field!.description).toContain('segundos');
    }
  });
});

describe('schemaToFields: reglas', () => {
  const one = (schema: JsonSchema, name = 'p', tag?: string) =>
    schemaToFields({ type: 'object', properties: { [name]: schema } }, tag)[0]!;

  it('enum gana al tipo', () => {
    expect(one({ type: 'string', enum: ['a', 'b'] })).toMatchObject({ kind: 'enum', options: ['a', 'b'] });
  });
  it('string: multilínea por x-editor o por nombre; código por x-editor', () => {
    expect(one({ type: 'string' }).kind).toBe('string');
    expect(one({ type: 'string', 'x-editor': 'multiline' }).kind).toBe('text');
    expect(one({ type: 'string' }, 'bodyText').kind).toBe('text');
    expect(one({ type: 'string', 'x-editor': 'code:python' })).toMatchObject({ kind: 'code', language: 'python' });
    expect(one({ type: 'string' }, 'script', 'ScriptStep').kind).toBe('code');
    expect(one({ type: 'string' }, 'script', 'OtroStep').kind).toBe('text');
  });
  it('profileName solo es perfil en LlmStep', () => {
    expect(one({ type: 'string' }, 'profileName', 'LlmStep').kind).toBe('profile');
    expect(one({ type: 'string' }, 'profileName', 'Otro').kind).toBe('string');
  });
  it('number/integer/boolean y tipos con null', () => {
    expect(one({ type: 'number' })).toMatchObject({ kind: 'number', integer: false });
    expect(one({ type: ['integer', 'null'] })).toMatchObject({ kind: 'number', integer: true });
    expect(one({ type: 'boolean', default: true })).toMatchObject({ kind: 'boolean', defaultValue: true });
  });
  it('arrays de strings son lista; el resto y los tipos ambiguos son json', () => {
    expect(one({ type: 'array', items: { type: 'string' } }).kind).toBe('stringList');
    expect(one({ type: 'array', items: { type: 'number' } }).kind).toBe('json');
    expect(one({ type: 'object' }).kind).toBe('json');
    expect(one({ type: ['string', 'number'] }).kind).toBe('json');
    expect(one({}).kind).toBe('json');
    expect(one({ anyOf: [{ type: 'string' }] }).kind).toBe('json');
  });
  it('una propiedad con valor por defecto no es obligatoria aunque el esquema la liste en required', () => {
    const fields = schemaToFields({
      properties: { timeoutMs: { type: 'integer', default: 5000 }, script: { type: 'string' } },
      required: ['timeoutMs', 'script'],
    });
    expect(fields.find((f) => f.name === 'timeoutMs')).toMatchObject({ required: false, defaultValue: 5000 });
    expect(fields.find((f) => f.name === 'script')).toMatchObject({ required: true });
  });

  it('descripción y required', () => {
    const [f] = schemaToFields({ properties: { x: { type: 'string', description: 'ayuda' } }, required: ['x'] });
    expect(f).toMatchObject({ description: 'ayuda', required: true, known: true });
  });
});

describe('unknownFields', () => {
  it('describe solo lo no declarado, deduciendo el tipo del valor', () => {
    const fields = unknownFields(
      { keep: 'x', long: 'a\nb', n: 3, f: 1.5, b: true, list: ['a'], obj: { a: 1 }, nul: null },
      new Set(['keep']),
    );
    expect(fields.map((f) => [f.name, f.kind, f.known])).toEqual([
      ['long', 'text', false],
      ['n', 'number', false],
      ['f', 'number', false],
      ['b', 'boolean', false],
      ['list', 'stringList', false],
      ['obj', 'json', false],
      ['nul', 'json', false],
    ]);
    expect(fields.find((f) => f.name === 'n')!.integer).toBe(true);
    expect(fields.find((f) => f.name === 'f')!.integer).toBe(false);
  });
});

describe('schemaToFields: parámetros de plantilla (x-editor)', () => {
  const parameters: JsonSchema = {
    type: 'object',
    properties: {
      perfil: { type: 'string', description: 'Perfil LLM', 'x-editor': 'profile' },
      promptSistema: { type: 'string', 'x-editor': 'prompt' },
      encabezado: { type: 'string', default: 'Petición' },
      maxTokens: { type: 'integer', minimum: 1 },
    },
    required: ['perfil', 'promptSistema', 'encabezado'],
  };

  it('`x-editor: profile|prompt` da el selector de perfil y de prompt sin necesitar el tag del step', () => {
    const fields = schemaToFields(parameters);
    expect(fields.map((f) => [f.name, f.kind, f.required])).toEqual([
      ['perfil', 'profile', true],
      ['promptSistema', 'prompt', true],
      ['encabezado', 'string', false],
      ['maxTokens', 'number', false],
    ]);
    expect(fields[3]).toMatchObject({ integer: true, min: 1 });
  });

  it('`x-editor: role` (nombre de antes de 0.1) da el selector de perfil', () => {
    expect(schemaToFields({ type: 'object', properties: { quien: { type: 'string', 'x-editor': 'role' } } })[0]?.kind).toBe('profile');
  });
});
