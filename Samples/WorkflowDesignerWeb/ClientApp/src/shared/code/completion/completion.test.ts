import { describe, expect, it, vi } from 'vitest';
import { offsetOf, toCodeLanguage, toRange, type CodeCompletionResult } from '../types';
import { csharpCompletionSource } from './csharpSource';
import { csharpStaticSource, STEP_CALL_MEMBERS } from './csharpStatic';
import { jsonCursor, jsonSchemaCompletionSource, JSON_SCHEMA_META, lintJson, schemaAt, type SchemaNode } from './jsonSchema';
import { pathBefore, scriptCompletionSource, SCRIPT_GLOBALS, scriptGlobals } from './scriptGlobals';
import { contextKeysIn, templateCompletionSource, templateExpressionAt } from './templates';

const at = (text: string) => ({ text: text.replace('|', ''), pos: text.indexOf('|'), explicit: false });
const labels = (r: CodeCompletionResult | null | Promise<CodeCompletionResult | null>) => (r as CodeCompletionResult | null)?.options.map((o) => o.label) ?? [];

describe('tipos', () => {
  it('toCodeLanguage acepta alias y deja lo desconocido como texto', () => {
    expect(toCodeLanguage('csharp')).toBe('csharp');
    expect(toCodeLanguage('C#')).toBe('csharp');
    expect(toCodeLanguage('js')).toBe('javascript');
    expect(toCodeLanguage('yml')).toBe('yaml');
    expect(toCodeLanguage('sql')).toBe('text');
    expect(toCodeLanguage(undefined)).toBe('text');
  });

  it('offsetOf y toRange sitúan línea y columna (desde 1) y recortan al texto', () => {
    const text = 'ab\ncdef\ng';
    expect(offsetOf(text, 2, 3)).toBe(5);
    expect(offsetOf(text, 9, 1)).toBe(text.length);
    expect(toRange(text, { line: 2, severity: 'error', message: 'm' })).toMatchObject({ from: 3, to: 7 });
    expect(toRange(text, { line: 2, column: 2, severity: 'error', message: 'm' })).toMatchObject({ from: 4, to: 7 });
  });
});

describe('JavaScript del ScriptStep', () => {
  it('los globales son exactamente los que define el worker (ScriptRunner.Bootstrap) más input', () => {
    expect(SCRIPT_GLOBALS.map((g) => g.label).sort()).toEqual(['base64', 'console', 'context', 'date', 'hash', 'host', 'input', 'log', 'nextStep', 'path', 'progress', 'require', 'uuid']);
    expect(SCRIPT_GLOBALS.find((g) => g.label === 'progress')).toMatchObject({ detail: '(mensaje, actual?, total?)', info: expect.stringContaining('visor de eventos de la ejecución') });
    const members = (name: string) => SCRIPT_GLOBALS.find((g) => g.label === name)!.members!.map((m) => m.label);
    expect(members('context')).toEqual(['get', 'set']);
    expect(members('console')).toEqual(['log', 'info', 'warn', 'error', 'debug']);
    expect(members('hash')).toEqual(['sha256', 'sha1', 'md5']);
    expect(members('path')).toEqual(['join', 'normalize', 'basename', 'dirname', 'extname']);
  });

  it('propone globales al empezar una palabra y miembros tras el punto', () => {
    const source = scriptCompletionSource();
    expect(labels(source(at('const h = ha|')))).toContain('hash');
    expect(labels(source(at('context.|')))).toEqual(['get', 'set']);
    expect(labels(source(at('date.fo|')))).toContain('format');
    expect(source(at('foo().|'))).toBeNull();
    expect(source(at("const s = 'hash.|"))).toBeNull();
    expect(source(at('// context.|'))).toBeNull();
  });

  it('host.<ns>.<fn> sale de las funciones conocidas y avisa de las que el host no concede', () => {
    const source = scriptCompletionSource({ hostFunctions: [{ name: 'file.readText', description: 'Lee un fichero', grantable: false }, { name: 'config.get' }] });
    expect(labels(source(at('host.|')))).toEqual(['file', 'config']);
    const read = (source(at('host.file.|')) as CodeCompletionResult).options[0]!;
    expect(read.label).toBe('readText');
    expect(read.info).toMatch(/no la concede/);
  });

  it('require(\'…\') propone las librerías del paquete; una librería no tiene input pero sí module y exports', () => {
    expect(labels(scriptCompletionSource({ libraries: ['util', 'fechas'] })(at("const u = require('u|")))).toEqual(['util', 'fechas']);
    const libraryGlobals = scriptGlobals({ library: true }).map((g) => g.label);
    expect(libraryGlobals).toContain('module');
    expect(libraryGlobals).not.toContain('input');
  });

  it('en una librería, args. y args.step. salen de los miembros del servidor; un ScriptStep no tiene args', () => {
    const validatorMembers = [
      { path: 'args.result', type: 'valor JSON', access: 'solo lectura', meaning: 'el valor a validar.', resultValidator: true },
      { path: 'args.vars', type: 'objeto', access: 'lectura/escritura', meaning: 'las variables.', resultValidator: true },
      { path: 'args.step', type: 'objeto', access: 'solo lectura', meaning: '{ name }.', resultValidator: false },
      { path: 'args.step.name', type: 'texto', access: 'solo lectura', meaning: 'el id del step.', resultValidator: false },
    ];
    const library = scriptCompletionSource({ library: true, validatorMembers });
    expect(labels(library(at('args.|')))).toEqual(['result', 'vars', 'step']);
    expect(labels(library(at('args.step.|')))).toEqual(['name']);
    const options = (library(at('args.|')) as CodeCompletionResult).options;
    expect(options.find((o) => o.label === 'vars')!.info).toBe('objeto, lectura/escritura: las variables.');
    expect(options.find((o) => o.label === 'step')!.info).toMatch(/Solo lo reciben los validadores del step/);
    expect(options.find((o) => o.label === 'result')!.info).not.toMatch(/Solo lo reciben/);
    const step = scriptCompletionSource({ validatorMembers });
    expect(step(at('args.|'))).toBeNull();
    expect(labels(step(at('ar|')))).not.toContain('args');
  });

  it('en una librería, «validator js» y «resultValidator js» insertan el esqueleto con el nombre como hueco', () => {
    const header = '// Validador en JavaScript (validators:).';
    const validatorSnippets = [
      { kind: 'stepValidator', header, code: `${header}\nexports.Nombre = function (args) {\n  return true;\n};` },
      { kind: 'resultValidator', header: '// R', code: '// R\nexports.Nombre = function (args) {\n  return true;\n};' },
    ];
    const options = (scriptCompletionSource({ library: true, validatorSnippets })(at('vali|')) as CodeCompletionResult).options;
    const validator = options.find((o) => o.label === 'validator js')!;
    expect(validator.type).toBe('function');
    expect(validator.info).toBe(header);
    expect(validator.snippet).toBe(`${header}\nexports.\${Nombre} = function (args) {\n  return true;\n};`);
    expect(options.map((o) => o.label)).toContain('resultValidator js');
    expect(labels(scriptCompletionSource({ validatorSnippets })(at('vali|')))).not.toContain('validator js');
  });

  it('un método de un objeto de script de un plugin lo dice en su ayuda en vez de pedir que se conceda', () => {
    const source = scriptCompletionSource({ hostFunctions: [{ name: 'inventory.stock', description: 'Stock de un artículo', grantable: true, object: 'inventory' }, { name: 'config.get' }] });
    const stock = (source(at('host.inventory.|')) as CodeCompletionResult).options[0]!;
    expect(stock.info).toMatch(/objeto «inventory»/);
    expect(stock.info).not.toMatch(/Solo existe si está/);
    expect((source(at('host.config.|')) as CodeCompletionResult).options[0]!.info).toMatch(/Solo existe si está en `allow`/);
  });

  it('pathBefore separa la ruta de la palabra a medio escribir', () => {
    expect(pathBefore('x = a.b.c', 9)).toEqual({ path: ['a', 'b'], word: 'c', from: 8 });
    expect(pathBefore('x = a.', 6)).toEqual({ path: ['a'], word: '', from: 6 });
    // Un índice es un elemento del array: `[]`.
    expect(pathBefore('x = a.b[0].c', 12)).toEqual({ path: ['a', 'b', '[]'], word: 'c', from: 11 });
    expect(pathBefore('x = a.b[i][j].', 14)).toEqual({ path: ['a', 'b', '[]', '[]'], word: '', from: 14 });
    expect(pathBefore('x = foo()[0].', 13)).toBeNull();
  });
});

describe('JavaScript de un hook (2026-10-23)', () => {
  const hookMembers = [
    { path: 'args.step', type: '{ name: string }', access: 'solo lectura', meaning: '{ name }: el id del step.', resultValidator: true },
    { path: 'args.step.name', type: 'string', access: 'solo lectura', meaning: 'el id del step.', resultValidator: true },
    { path: 'args.input', type: 'JSON', access: 'solo lectura', meaning: 'la entrada.', resultValidator: true },
    { path: 'args.result', type: 'JSON', access: 'lectura/escritura', meaning: 'el resultado.', resultValidator: true },
    { path: 'args.message', type: 'string | null', access: 'lectura/escritura', meaning: 'el mensaje.', resultValidator: true },
    { path: 'args.vars', type: 'objeto', access: 'lectura/escritura', meaning: 'las variables.', resultValidator: true },
  ];
  const schema = {
    type: 'object',
    properties: {
      lines: { type: 'array', items: { type: 'object', properties: { qty: { type: 'number', description: 'Unidades.' }, sku: { type: 'string' } } } },
      total: { type: 'number' },
    },
  };
  const source = scriptCompletionSource({ library: true, hookMembers, argsSchemas: { result: schema } });

  it('args. tiene los miembros del slot (mandan sobre los del validador), con tipo y acceso en la ayuda', () => {
    const library = scriptCompletionSource({ library: true, hookMembers, validatorMembers: [{ path: 'args.otro', type: 'JSON', access: 'solo lectura', meaning: 'x', resultValidator: true }] });
    expect(labels(library(at('args.|')))).toEqual(['step', 'input', 'result', 'message', 'vars']);
    const message = (library(at('args.|')) as CodeCompletionResult).options.find((o) => o.label === 'message')!;
    expect(message.detail).toBe('string | null');
    expect(message.info).toBe('string | null, lectura/escritura: el mensaje.');
    expect(labels(library(at('args.step.|')))).toEqual(['name']);
  });

  it('por el tipo: los miembros de un texto, y del schema del step los campos de result, sus arrays y elementos', () => {
    expect(labels(source(at('args.message.|')))).toEqual(expect.arrayContaining(['length', 'trim', 'toUpperCase', 'includes']));
    expect(labels(source(at('args.result.|')))).toEqual(['lines', 'total']);
    expect(labels(source(at('args.result.lines.|')))).toEqual(expect.arrayContaining(['length', 'map', 'filter', 'reduce']));
    expect(labels(source(at('args.result.lines[0].|')))).toEqual(['qty', 'sku']);
    const qty = (source(at('args.result.lines[i].|')) as CodeCompletionResult).options.find((o) => o.label === 'qty')!;
    expect(qty.info).toBe('number: Unidades.');
    expect(labels(source(at('args.result.lines[0].qty.|')))).toEqual(['toFixed', 'toString']);
    expect(labels(source(at('args.result.lines[0].sku.|')))).toContain('toLowerCase');
    // Sin schema, un JSON no se sabe: nada que proponer.
    expect(source(at('args.input.|'))).toBeNull();
  });

  it('lo estándar de ECMAScript y console también se completan', () => {
    expect(labels(source(at('JSON.|')))).toEqual(['parse', 'stringify']);
    expect(labels(source(at('Math.|')))).toEqual(expect.arrayContaining(['round', 'floor', 'max']));
    expect(labels(source(at('Object.|')))).toEqual(['keys', 'values', 'entries', 'assign']);
    expect(labels(source(at('console.|')))).toEqual(['log', 'info', 'warn', 'error', 'debug']);
    expect(labels(source(at('const j = JS|')))).toContain('JSON');
  });

  it('un hook dice en la ayuda de args que no devuelve nada', () => {
    const args = scriptGlobals({ library: true, hookMembers }).find((g) => g.label === 'args')!;
    expect(args.detail).toBe('hook JS');
    expect(args.info).toMatch(/No devuelve nada/);
  });
});

describe('C# con el servidor', () => {
  it('la ayuda de cada símbolo (el significado de un miembro de args) llega al panel de la lista', async () => {
    const source = csharpCompletionSource({
      remote: async () => ({ from: 5, to: 5, items: [{ label: 'Result', kind: 'property', detail: 'IStepResult PostProcessArgs.Result', info: 'resultado del intento; asígnale otro.' }] }),
    });
    const result = (await source({ text: 'args.', pos: 5, explicit: false }))!;
    expect(result.options).toEqual([expect.objectContaining({ label: 'Result', type: 'property', info: 'resultado del intento; asígnale otro.' })]);
  });
});

describe('C#', () => {
  it('estático: palabras clave, y en un step `call` con los miembros de StepCall', () => {
    const step = csharpStaticSource({ stepBody: true });
    expect(labels(step(at('ret|')))).toContain('return');
    expect(labels(step(at('ca|')))).toContain('call');
    expect(labels(step(at('var x = call.|')))).toEqual(STEP_CALL_MEMBERS.map((m) => m.label));
    expect(labels(step(at('call.Pro|')))).toContain('Progress');
    expect(csharpStaticSource()(at('call.|'))).toBeNull();
    expect(step(at('var s = "ca|'))).toBeNull();
  });

  it('con servidor: tras un punto mandan los símbolos de Roslyn; sin punto se mezclan con palabras clave', async () => {
    const remote = vi.fn(async (_text: string, caret: number) => ({ from: caret, to: caret, items: [{ label: 'InputAs', kind: 'method', detail: 'T? InputAs<T>()', boost: 1 }] }));
    const source = csharpCompletionSource({ stepBody: true, remote });
    const member = (await source(at('call.|')))!;
    expect(member.options.map((o) => o.label)).toEqual(['InputAs']);
    const words = (await source({ ...at('re|'), explicit: true }))!;
    expect(words.options.map((o) => o.label)).toEqual(expect.arrayContaining(['InputAs', 'return']));
  });

  it('con servidor que falla o tarda: queda lo estático', async () => {
    const source = csharpCompletionSource({ stepBody: true, remote: async () => ({ from: 0, to: 0, items: [], timedOut: true }) });
    expect((await source(at('call.|')))!.options.map((o) => o.label)).toContain('Ok');
    const failing = csharpCompletionSource({ remote: async () => Promise.reject(new Error('x')) });
    expect((await failing(at('pub|')))!.options.map((o) => o.label)).toContain('public');
  });
});

const schema: SchemaNode = {
  type: 'object',
  required: ['name'],
  additionalProperties: false,
  properties: {
    name: { type: 'string', description: 'Nombre' },
    level: { enum: ['low', 'high'] },
    tags: { type: 'array', items: { $ref: '#/definitions/Tag' } },
    ok: { type: 'boolean' },
  },
  definitions: { Tag: { type: 'object', properties: { id: { type: 'integer' } } } },
};

describe('JSON con schema', () => {
  it('jsonCursor distingue clave y valor y da la ruta', () => {
    expect(jsonCursor('{ "na', 5)).toMatchObject({ mode: 'key', path: [], from: 2 });
    expect(jsonCursor('{ "name": "x", ', 15)).toMatchObject({ mode: 'key', present: ['name'] });
    expect(jsonCursor('{ "level": ', 11)).toMatchObject({ mode: 'value', path: ['level'] });
    expect(jsonCursor('{ "tags": [ { ', 14)).toMatchObject({ mode: 'key', path: ['tags', 0] });
  });

  it('propone las claves que faltan (obligatorias primero) y los valores del enum o del tipo', () => {
    const source = jsonSchemaCompletionSource(schema);
    const keys = (source({ ...at('{ "name": "a", |}'), explicit: true }) as CodeCompletionResult).options;
    expect(keys.map((k) => k.label)).toEqual(['"level"', '"tags"', '"ok"']);
    expect(labels(source({ ...at('{ "level": |'), explicit: true }))).toEqual(['"low"', '"high"']);
    expect(labels(source({ ...at('{ "ok": |'), explicit: true }))).toEqual(['true', 'false']);
    expect(labels(source({ ...at('{ "tags": [ { |'), explicit: true }))).toEqual(['"id"']);
    expect(jsonSchemaCompletionSource(null)(at('{|'))).toBeNull();
  });

  it('dentro de una cadena ya cerrada sustituye la cadena entera y filtra por lo escrito (CodeMirror no vuelve a filtrar)', () => {
    const text = '{ "type": "object", "ti" }';
    const result = jsonSchemaCompletionSource(JSON_SCHEMA_META)({ text, pos: text.indexOf('ti"') + 2, explicit: false }) as CodeCompletionResult;
    expect(result).toMatchObject({ from: text.indexOf('"ti"'), to: text.indexOf('"ti"') + 4, filter: false });
    expect(result.options.map((o) => o.label)).toEqual(['"title"']);
  });

  it('schemaAt sigue $ref locales, items y additionalProperties', () => {
    expect(schemaAt(schema, ['tags', 3, 'id'])[0]).toEqual({ type: 'integer' });
    expect(schemaAt(JSON_SCHEMA_META, ['properties', 'x', 'type'])[0]?.enum).toContain('object');
  });

  it('lintJson: error de sintaxis situado y avisos del schema', () => {
    const [syntax] = lintJson('{ "a": }');
    expect(syntax).toMatchObject({ severity: 'error', from: 7 });
    const warnings = lintJson('{ "level": "mid", "extra": 1, "tags": [ { "id": "x" } ] }', schema).map((d) => d.message);
    expect(warnings).toEqual(expect.arrayContaining([
      'Falta la propiedad obligatoria «name».',
      expect.stringMatching(/fuera de la lista/),
      'El schema no admite la propiedad «extra».',
      'Se esperaba integer.',
    ]));
    expect(lintJson('', schema)).toEqual([]);
    expect(lintJson('{ "name": "a" }', schema)).toEqual([]);
  });
});

describe('plantillas {{ }}', () => {
  it('solo dentro de {{ }}: raíces input/context y claves del contexto conocidas', () => {
    const source = templateCompletionSource({ contextKeys: ['LastStory'], inputProperties: ['topic'] });
    expect(source(at('Hola |'))).toBeNull();
    expect(labels(source({ ...at('Hola {{ |'), explicit: true }))).toEqual(['input', 'context', 'context.laststory']);
    expect(labels(source(at('{{ context.l|')))).toEqual(['laststory']);
    expect(labels(source(at('{{ input.|')))).toEqual(['topic']);
    expect(templateExpressionAt('{{ a }} b', 9)).toBeNull();
  });

  it('contextKeysIn lee context.set/get de los scripts, call.Set/Get de C# y context.x de otras plantillas', () => {
    expect(contextKeysIn(["context.set('Draft', 1)", 'call.Set("score", 2); call.Get<int>("Attempts")', 'Usa {{ context.tema }}'])).toEqual(['attempts', 'draft', 'score', 'tema']);
  });
});
