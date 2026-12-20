// Sección `Timeouts`, tipos de servicio, fusión de modelos consultados y proveedores a rellenar tras guardar.
import { describe, expect, it } from 'vitest';
import type { EnvironmentDto, StepTypeDto } from '../../../api/types';
import { mockCatalog } from '../../../api/mockData';
import { providersNeedingModels } from './autoModels';
import { fromWire, toWire } from './environmentMapping';
import { mergeProviderModels } from './environmentOps';
import { isKnownServiceType, validateEnvironment } from './environmentValidation';
import { effectiveStepSeconds, FALLBACK_TIMEOUT_DEFAULTS, formatSeconds, stepTimeoutRows } from './timeouts';

const base = (extra: Record<string, unknown> = {}): EnvironmentDto =>
  ({
    DefaultProfile: 'R',
    Providers: { P: { ServiceType: 'openai', BaseUrl: 'https://x.test', ApiKey: '${K}' } },
    Profiles: { R: { Provider: 'P', Model: 'm1' } },
    ...extra,
  }) as unknown as EnvironmentDto;
const codes = (dto: EnvironmentDto, ctx = {}) => validateEnvironment(fromWire(dto), ctx).map((i) => `${i.code}:${i.field}`);

describe('Timeouts: lectura y escritura', () => {
  it('lee los límites, conserva los tags que no conoce y vuelve a escribirlos igual', () => {
    const dto = base({ Timeouts: { DefaultWorkflowTimeout: 900, DefaultStepTimeout: 120, DefaultToolTimeout: 45, Steps: { LlmStep: 600, OldStep: 5 }, Future: 1 } });
    const model = fromWire(dto);
    expect(model.timeouts).toMatchObject({ workflow: 900, step: 120, tool: 45, steps: { LlmStep: 600, OldStep: 5 }, extra: { Future: 1 } });
    expect(model.timeouts.extra).not.toHaveProperty('DefaultToolTimeout');
    expect(toWire(model).Timeouts).toEqual({ DefaultWorkflowTimeout: 900, DefaultStepTimeout: 120, DefaultToolTimeout: 45, Steps: { LlmStep: 600, OldStep: 5 }, Future: 1 });
  });

  it('sin límites no escribe la sección y un valor vacío no se escribe', () => {
    expect(toWire(fromWire(base())).Timeouts).toBeUndefined();
    const model = fromWire(base({ Timeouts: { Steps: { LlmStep: 600 } } }));
    model.timeouts.steps.LlmStep = undefined;
    expect(toWire(model).Timeouts).toBeUndefined();
  });

  it('la inactividad del streaming de la inferencia se lee y se escribe', () => {
    const dto = base();
    (dto.Providers.P as { Inference?: unknown }).Inference = { RequestTimeoutSeconds: 30, StreamingInactivityTimeoutSeconds: 45 };
    const model = fromWire(dto);
    expect(model.providers[0]?.inference).toMatchObject({ requestTimeoutSeconds: 30, streamingInactivityTimeoutSeconds: 45 });
    expect(toWire(model).Providers.P?.Inference).toEqual({ RequestTimeoutSeconds: 30, StreamingInactivityTimeoutSeconds: 45 });
    model.providers[0]!.inference.streamingInactivityTimeoutSeconds = -1;
    expect(validateEnvironment(model).map((i) => i.field)).toContain('inference.streamingInactivityTimeoutSeconds');
  });
});

describe('Timeouts: validación', () => {
  it('acepta enteros entre 1 y el tope', () => {
    expect(codes(base({ Timeouts: { DefaultWorkflowTimeout: 1800, DefaultStepTimeout: 1, Steps: { LlmStep: 86400 } } }))).toEqual([]);
  });

  it.each([
    [{ DefaultWorkflowTimeout: 0 }, 'timeouts.workflow'],
    [{ DefaultStepTimeout: -3 }, 'timeouts.step'],
    [{ DefaultStepTimeout: 2.5 }, 'timeouts.step'],
    [{ DefaultWorkflowTimeout: 86401 }, 'timeouts.workflow'],
    [{ DefaultToolTimeout: 0 }, 'timeouts.tool'],
    [{ Steps: { LlmStep: 0 } }, 'timeouts.steps.LlmStep'],
  ])('rechaza %j', (timeouts, field) => {
    expect(codes(base({ Timeouts: timeouts }))).toContain(`timeout-invalid:${field}`);
  });

  it('usa el tope del servidor y avisa (sin bloquear) de un tipo de step que el motor no tiene', () => {
    const dto = base({ Timeouts: { DefaultStepTimeout: 5000, Steps: { Ghost: 10 } } });
    expect(codes(dto, { maxSeconds: 3600 })).toContain('timeout-invalid:timeouts.step');
    const issues = validateEnvironment(fromWire(dto), { stepTags: ['LlmStep', 'ScriptStep'] });
    const unknown = issues.find((i) => i.code === 'timeout-unknown-type');
    expect(unknown).toMatchObject({ severity: 'warning', field: 'timeouts.steps.Ghost' });
  });
});

describe('ServiceType', () => {
  const known = ['openai', 'openrouter', 'azure-openai', 'gemini'];

  it('se reconoce como lo resuelve el motor: nombre exacto o que contenga el escrito, sin mayúsculas', () => {
    expect(isKnownServiceType('OpenAI', known)).toBe(true);
    expect(isKnownServiceType('azure', known)).toBe(true);
    expect(isKnownServiceType('anthropic', known)).toBe(false);
  });

  it('avisa (sin bloquear) de uno desconocido, también cuando el vacío cae al nombre del proveedor', () => {
    const dto = base();
    (dto.Providers.P as { ServiceType: string }).ServiceType = 'anthropic';
    const issue = validateEnvironment(fromWire(dto), { serviceTypes: known }).find((i) => i.code === 'service-type-unknown');
    expect(issue).toMatchObject({ severity: 'warning', field: 'serviceType' });
    expect(issue?.message).toContain('anthropic');

    // Sin ServiceType el motor usa el nombre del proveedor: «Corp» no es un servicio, «gemini» sí.
    const named = { Providers: { Corp: { ServiceType: '', BaseUrl: 'u' }, gemini: { ServiceType: '', BaseUrl: 'u' } }, Profiles: {} } as unknown as EnvironmentDto;
    const unknown = validateEnvironment(fromWire(named), { serviceTypes: known }).filter((i) => i.code === 'service-type-unknown');
    expect(unknown).toHaveLength(1);
    expect(unknown[0]?.message).toContain('Corp');
  });

  it('sin catálogo no se comprueba', () => {
    expect(codes(base())).toEqual([]);
  });
});

describe('filas por tipo de step y textos', () => {
  const steps = mockCatalog.steps as StepTypeDto[];

  it('los de LLM van primero; los contenedores heredan el límite del workflow y los demás el de step', () => {
    const model = fromWire(base({ Timeouts: { DefaultWorkflowTimeout: 600, DefaultStepTimeout: 90, Steps: { Old: 5 } } }));
    const rows = stepTimeoutRows(steps, FALLBACK_TIMEOUT_DEFAULTS, model);
    expect(rows[0]?.category).toBe('llm');
    expect(rows.at(-1)).toMatchObject({ tag: 'Old', known: false });
    const group = rows.find((r) => r.tag === 'GroupStep')!;
    const llm = rows.find((r) => r.tag === 'LlmStep')!;
    expect(group.container).toBe(true);
    expect(effectiveStepSeconds(group, model, FALLBACK_TIMEOUT_DEFAULTS)).toBe(600);
    expect(effectiveStepSeconds(llm, model, FALLBACK_TIMEOUT_DEFAULTS)).toBe(90);
    model.timeouts.steps.LlmStep = 7;
    expect(effectiveStepSeconds(llm, model, FALLBACK_TIMEOUT_DEFAULTS)).toBe(7);
  });

  it('sin configuración valen los de por defecto', () => {
    const model = fromWire(base());
    const row = stepTimeoutRows(steps, FALLBACK_TIMEOUT_DEFAULTS, model).find((r) => r.tag === 'LlmStep')!;
    expect(effectiveStepSeconds(row, model, FALLBACK_TIMEOUT_DEFAULTS)).toBe(300);
  });

  it.each([
    [45, '45 s'],
    [90, '1 min 30 s'],
    [300, '5 min'],
    [1800, '30 min'],
    [3600, '1 h'],
    [5430, '1 h 30 min 30 s'],
  ])('formatSeconds(%d) = %s', (seconds, text) => expect(formatSeconds(seconds)).toBe(text));
});

describe('mergeProviderModels', () => {
  const model = () => {
    const dto = base({
      FallbackProviders: [{ Provider: 'P', Model: 'fb-model' }],
    });
    (dto.Providers.P as { Models?: unknown }).Models = [{ Name: 'mine', InputPricePerMillion: 1.5 }, { Name: 'a' }];
    dto.Profiles.R = { Provider: 'P', Model: 'profile-model', Fallbacks: [{ Provider: 'P', Model: 'profile-fb' }] } as never;
    return fromWire(dto);
  };

  it('añade lo que devuelve el proveedor sin perder los precios, lo escrito a mano ni lo que usa un perfil o fallback', () => {
    const before = model();
    const uid = before.providers[0]!.uid;
    const result = mergeProviderModels(before, uid, ['a', 'b', 'c']);
    const names = result.model.providers[0]!.models.map((m) => m.name);
    expect(names).toEqual(['a', 'b', 'c', 'mine', 'profile-model', 'profile-fb', 'fb-model']);
    expect(result.model.providers[0]!.models.find((m) => m.name === 'mine')?.inputPrice).toBe(1.5);
    expect(result.keptOutside).toEqual(['mine', 'profile-model', 'profile-fb', 'fb-model']);
    expect(result.added).toBe(2 + 3);
    expect(result.total).toBe(7);
    // Con eso el motor no rechaza el perfil: su modelo sigue en la lista.
    expect(validateEnvironment(result.model).filter((i) => i.severity === 'error')).toEqual([]);
  });

  it('no duplica por mayúsculas, conserva el nombre ya guardado y es idempotente', () => {
    const before = model();
    const uid = before.providers[0]!.uid;
    const once = mergeProviderModels(before, uid, ['A', 'MINE', 'profile-model', 'profile-fb', 'fb-model']);
    expect(once.model.providers[0]!.models.map((m) => m.name)).toEqual(['a', 'mine', 'profile-model', 'profile-fb', 'fb-model']);
    const twice = mergeProviderModels(once.model, uid, ['A', 'MINE', 'profile-model', 'profile-fb', 'fb-model']);
    expect(twice.model.providers[0]!.models).toEqual(once.model.providers[0]!.models);
    expect(twice.added).toBe(0);
  });

  it('un proveedor que no existe deja el modelo como está', () => {
    const before = model();
    expect(mergeProviderModels(before, 'nope', ['x']).model).toBe(before);
  });
});

describe('providersNeedingModels', () => {
  const listing = ['openai', 'openrouter', 'gemini'];
  const model = (provider: Record<string, unknown>) =>
    fromWire({ Providers: { P: { ServiceType: 'openai', BaseUrl: 'https://x.test', ApiKey: '${K}', ...provider } }, Profiles: {} } as unknown as EnvironmentDto);

  it('elige los nuevos o cambiados, sin modelos, con clave y con un servicio que sabe listar', () => {
    const empty = fromWire({ Providers: {}, Profiles: {} });
    expect(providersNeedingModels(empty, model({}), listing).map((p) => p.name)).toEqual(['P']);
    expect(providersNeedingModels(model({}), model({}), listing)).toEqual([]);
    expect(providersNeedingModels(model({}), model({ BaseUrl: 'https://y.test' }), listing).map((p) => p.name)).toEqual(['P']);
    expect(providersNeedingModels(model({}), model({ ApiKey: '${OTHER}' }), listing).map((p) => p.name)).toEqual(['P']);
  });

  it('no consulta sin clave, con modelos ya declarados ni con un servicio que no lista', () => {
    const empty = fromWire({ Providers: {}, Profiles: {} });
    expect(providersNeedingModels(empty, model({ ApiKey: '' }), listing)).toEqual([]);
    expect(providersNeedingModels(empty, model({ Models: [{ Name: 'x' }] }), listing)).toEqual([]);
    expect(providersNeedingModels(empty, model({ ServiceType: 'azure-openai' }), listing)).toEqual([]);
    expect(providersNeedingModels(empty, model({}), [])).toEqual([]);
  });
});
