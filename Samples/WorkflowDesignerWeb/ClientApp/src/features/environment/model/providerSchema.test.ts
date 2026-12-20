// Propiedades de un esquema de servicio y lectura/escritura por x-path, sin React.
import { describe, expect, it } from 'vitest';
import { mockCatalog } from '../../../api/mockData';
import type { EnvironmentDto, JsonSchema, ServiceTypeDto } from '../../../api/types';
import { emptyInference, fromWire, toWire } from './environmentMapping';
import { validateEnvironment } from './environmentValidation';
import { allowsFreeOptions, findServiceType, hiddenPaths, inferencePaths, readInferencePath, schemaProps, unionProps, writeInferencePath, writeProviderPath } from './providerSchema';

const types = mockCatalog.llm!.serviceTypes as ServiceTypeDto[];
const schemaOf = (name: string): JsonSchema => types.find((t) => t.name === name)!.schema!;

describe('schemaProps', () => {
  it('lee los tipos como cadena o lista con null, respeta el orden y excluye lo que no dice dónde se escribe', () => {
    const schema: JsonSchema = {
      type: 'object',
      properties: {
        BaseUrl: { type: 'string', 'x-path': 'BaseUrl', 'x-scope': ['provider'] },
        Temperature: { type: ['null', 'number'], 'x-path': 'Inference.Temperature', 'x-scope': ['provider', 'profile'] },
        reasoning_effort: { type: ['null', 'string'], enum: ['low', 'high'], 'x-path': 'Inference.Options.reasoning_effort', 'x-scope': ['profile'] },
        McpServers: { type: ['null', 'array'], items: { type: 'object' }, 'x-path': 'Inference.Options.McpServers', 'x-scope': ['provider'] },
        Env: { type: ['null', 'object'], 'x-path': 'Inference.Options.Env', 'x-scope': ['provider'] },
        Stop: { type: 'array', items: { type: 'string' }, 'x-path': 'Inference.Stop', 'x-scope': ['provider'] },
        Sin: { type: 'string' },
        Ajena: { type: 'string', 'x-path': 'Models' },
      },
      required: ['BaseUrl', 'Temperature'],
    };
    const props = schemaProps(schema);
    expect(props.map((p) => [p.key, p.kind, p.section])).toEqual([
      ['BaseUrl', 'string', 'connection'],
      ['Temperature', 'number', 'inference'],
      ['reasoning_effort', 'string', 'options'],
      ['McpServers', 'json', 'options'],
      ['Env', 'json', 'options'],
      ['Stop', 'stringList', 'inference'],
    ]);
    expect(props.find((p) => p.key === 'reasoning_effort')?.options).toEqual(['low', 'high']);
    expect(schemaProps(schema, 'profile').map((p) => p.key)).toEqual(['Temperature', 'reasoning_effort']);
  });

  it('`x-scope: role` (nombre de antes de 0.1) se lee como profile, sin duplicarse', () => {
    const schema: JsonSchema = {
      type: 'object',
      properties: {
        TopK: { type: ['null', 'integer'], 'x-path': 'Inference.Options.TopK', 'x-scope': ['provider', 'role'] },
        MaxTurns: { type: ['null', 'integer'], 'x-path': 'Inference.Options.MaxTurns', 'x-scope': ['role', 'profile'] },
      },
    };
    expect(schemaProps(schema, 'profile').map((p) => [p.key, p.scopes])).toEqual([
      ['TopK', ['provider', 'profile']],
      ['MaxTurns', ['profile']],
    ]);
  });

  it('una propiedad con valor por defecto no es obligatoria aunque esté en required', () => {
    const schema: JsonSchema = {
      type: 'object',
      properties: {
        BaseUrl: { type: 'string', default: 'x', 'x-path': 'BaseUrl' },
        ApiVersion: { type: 'string', 'x-path': 'ApiVersion' },
      },
      required: ['BaseUrl', 'ApiVersion'],
    };
    expect(schemaProps(schema).map((p) => [p.key, p.required])).toEqual([
      ['BaseUrl', false],
      ['ApiVersion', true],
    ]);
  });

  it('claude-code: sin ApiKey ni ApiVersion ni Temperature; gemini cierra el esquema y openai no', () => {
    const claude = schemaProps(schemaOf('claude-code')).map((p) => p.key);
    expect(claude).toEqual(expect.arrayContaining(['BaseUrl', 'MaxTokens', 'ToolMode', 'SessionMode']));
    for (const absent of ['ApiKey', 'ApiVersion', 'Temperature', 'TopP', 'Stop']) expect(claude).not.toContain(absent);
    expect(allowsFreeOptions(schemaOf('claude-code'))).toBe(false);
    expect(allowsFreeOptions(schemaOf('gemini'))).toBe(false);
    expect(allowsFreeOptions(schemaOf('openai'))).toBe(true);
    expect(allowsFreeOptions(undefined)).toBe(true);
  });

  it('la unión para los valores por defecto deduplica por x-path y no incluye lo solo de proveedor', () => {
    const keys = unionProps([schemaOf('claude-code'), schemaOf('openai'), schemaOf('claude-code')], 'profile').map((p) => p.key);
    expect(new Set(keys).size).toBe(keys.length);
    expect(keys).toEqual(expect.arrayContaining(['Temperature', 'MaxTurns', 'RetryMaxAttempts']));
    expect(keys).not.toContain('MaxConcurrentRequests');
    expect(keys).not.toContain('BaseUrl');
  });

  it('resuelve el tipo de servicio por nombre exacto o contenido, sin mayúsculas', () => {
    expect(findServiceType(types, 'Claude-Code')?.name).toBe('claude-code');
    expect(findServiceType(types, 'azure')?.name).toBe('azure-openai');
    expect(findServiceType(types, '')).toBeUndefined();
    expect(findServiceType(types, 'anthropic')).toBeUndefined();
  });
});

describe('leer y escribir por x-path', () => {
  it('cada ruta cae en su sitio: tipado, opción o clave desconocida; vacío lo quita', () => {
    let inf = emptyInference();
    inf = writeInferencePath(inf, 'Temperature', 0.5);
    inf = writeInferencePath(inf, 'Stop', ['END']);
    inf = writeInferencePath(inf, 'Options.TopK', 40);
    inf = writeInferencePath(inf, 'Options.Tools', ['A', 'B']);
    inf = writeInferencePath(inf, 'Other', { a: 1 });
    expect(inf).toMatchObject({ temperature: 0.5, stop: ['END'], extra: { Other: { a: 1 } } });
    expect(inf.options).toEqual([
      { key: 'TopK', value: '40' },
      { key: 'Tools', value: '["A","B"]' },
    ]);
    expect(readInferencePath(inf, 'Options.TopK')).toBe(40);
    expect(readInferencePath(inf, 'Options.tools')).toEqual(['A', 'B']);
    expect(readInferencePath(inf, 'temperature')).toBe(0.5);
    expect(inferencePaths(inf)).toEqual(['Inference.Temperature', 'Inference.Stop', 'Inference.Options.TopK', 'Inference.Options.Tools', 'Inference.Other']);

    inf = writeInferencePath(inf, 'Temperature', undefined);
    inf = writeInferencePath(inf, 'Options.TopK', '');
    inf = writeInferencePath(inf, 'Stop', []);
    inf = writeInferencePath(inf, 'Other', undefined);
    expect(inf.temperature).toBeUndefined();
    expect(inf.stop).toEqual([]);
    expect(inf.options.map((o) => o.key)).toEqual(['Tools']);
    expect(inf.extra).toEqual({});
  });

  it('una opción de texto que parece número, booleano o JSON vuelve como texto tras escribir y leer el fichero', () => {
    const model = fromWire({ Providers: { P: { ServiceType: 'x', Inference: { Options: { Code: '123', Flag: 'true', Plain: 'fast', Quoted: '"q"' } } } }, Profiles: {} } as unknown as EnvironmentDto);
    expect((toWire(model).Providers.P as unknown as { Inference: { Options: unknown } }).Inference.Options).toEqual({ Code: '123', Flag: 'true', Plain: 'fast', Quoted: '"q"' });
  });

  it('BaseUrl, ApiVersion e Inference.* en un proveedor', () => {
    const provider = fromWire({ Providers: { P: { ServiceType: 'x' } }, Profiles: {} } as unknown as EnvironmentDto).providers[0]!;
    expect(writeProviderPath(provider, 'BaseUrl', 'u')).toEqual({ baseUrl: 'u' });
    expect(writeProviderPath(provider, 'ApiVersion', undefined)).toEqual({ apiVersion: '' });
    expect(writeProviderPath(provider, 'Inference.MaxTokens', 10)).toMatchObject({ inference: { maxTokens: 10 } });
  });

  it('hiddenPaths: lo que hay y el esquema no cubre (las opciones libres, si se muestran, no cuentan)', () => {
    const shown = schemaProps(schemaOf('gemini'), 'profile');
    const present = ['Inference.Temperature', 'Inference.Options.TopK', 'Inference.Options.MaxTurns', 'Inference.Custom'];
    expect(hiddenPaths(present, shown, false)).toEqual(['Inference.Options.MaxTurns', 'Inference.Custom']);
    expect(hiddenPaths(present, shown, true)).toEqual(['Inference.Custom']);
  });
});

describe('ProfileDefaults en el mapeo', () => {
  const dto = (extra: object) => ({ Providers: { P: { ServiceType: 'openai', BaseUrl: 'u' } }, Profiles: {}, ...extra }) as unknown as EnvironmentDto;

  it('ida y vuelta sin perder nada, incluidas las claves que el editor no conoce', () => {
    const original = dto({ ProfileDefaults: { Inference: { Temperature: 0.2, Options: { TopK: 5 }, Custom: 1 }, Other: { a: 1 } } });
    expect(toWire(fromWire(original))).toEqual(original);
  });

  it('vacío no se escribe', () => {
    expect(toWire(fromWire(dto({})))).not.toHaveProperty('ProfileDefaults');
    expect(toWire(fromWire(dto({ ProfileDefaults: {} })))).not.toHaveProperty('ProfileDefaults');
    expect(toWire(fromWire(dto({ ProfileDefaults: { Inference: {} } })))).not.toHaveProperty('ProfileDefaults');
  });
});

describe('validación según el esquema', () => {
  const ctx = { serviceTypeDefs: types, serviceTypes: types.map((t) => t.name) };
  const issuesOf = (provider: object) =>
    validateEnvironment(fromWire({ Providers: { P: provider }, Profiles: {} } as unknown as EnvironmentDto), ctx).filter((i) => i.severity === 'error');

  it('claude-code sin BaseUrl ni clave es válido', () => {
    expect(issuesOf({ ServiceType: 'claude-code' })).toEqual([]);
  });

  it('un valor por defecto cubre la obligatoriedad; sin él falta', () => {
    expect(issuesOf({ ServiceType: 'openai' })).toEqual([]);
    expect(issuesOf({ ServiceType: 'openrouter' }).map((i) => [i.code, i.field])).toEqual([['base-url-missing', 'baseUrl']]);
    expect(issuesOf({ ServiceType: 'azure-openai', BaseUrl: 'u' }).map((i) => [i.code, i.field])).toEqual([['required-missing', 'prop.ApiVersion']]);
  });

  it('sin esquema (servidor antiguo o tipo desconocido) sigue exigiendo BaseUrl', () => {
    expect(issuesOf({ ServiceType: 'anthropic' }).map((i) => i.code)).toEqual(['base-url-missing']);
    const bare = validateEnvironment(fromWire({ Providers: { P: { ServiceType: 'claude-code' } }, Profiles: {} } as unknown as EnvironmentDto), { serviceTypes: ['claude-code'] });
    expect(bare.map((i) => i.code)).toEqual(['base-url-missing']);
  });
});
