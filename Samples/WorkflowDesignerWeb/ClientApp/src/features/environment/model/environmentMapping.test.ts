import { describe, expect, it } from 'vitest';
import { mockEnvironment } from '../../../api/mockData';
import type { EnvironmentDto } from '../../../api/types';
import { fingerprint, fromWire, toWire, wireKey } from './environmentMapping';

const full = {
  DefaultProfile: 'Writer',
  Providers: {
    Gemini: {
      ServiceType: 'gemini',
      BaseUrl: 'https://example.test/',
      ApiVersion: 'v1beta',
      ApiKey: '${GEMINI_API_KEY}',
      Inference: { Temperature: 0.5, TopP: 0.9, MaxTokens: 100, UseStreaming: true, JsonSupport: false, Stop: ['END'], RequestTimeoutSeconds: 30, Options: { TopK: 40, Mode: 'fast' }, Custom: 1 },
      Models: [{ Name: 'flash', InputPricePerMillion: 0.3, OutputPricePerMillion: 2.5, CachedInputPricePerMillion: 0.1, Inference: { Temperature: 0.7 } }],
      Unknown: { a: 1 },
    },
  },
  Profiles: {
    Writer: { Provider: 'Gemini', Model: 'flash', SystemPrompt: 'Be brief', Inference: { Temperature: 0.2 }, Fallbacks: [{ Provider: 'Gemini', Model: 'flash', Inference: { Temperature: 1 } }], Tools: ['x'] },
  },
  FallbackProviders: [{ Provider: 'Gemini', Model: 'flash' }],
} as unknown as EnvironmentDto;

describe('environmentMapping', () => {
  it('ida y vuelta sin perder nada, incluidas las claves que el editor no conoce', () => {
    expect(toWire(fromWire(full))).toEqual(full);
  });

  it('el modelo interno usa nombres propios, no los del fichero', () => {
    const model = fromWire(full);
    const provider = model.providers[0]!;
    expect(provider).toMatchObject({ name: 'Gemini', serviceType: 'gemini', baseUrl: 'https://example.test/', apiVersion: 'v1beta', apiKey: '${GEMINI_API_KEY}', apiKeyMasked: false });
    expect(provider.inference).toMatchObject({ temperature: 0.5, topP: 0.9, maxTokens: 100, useStreaming: true, jsonSupport: false, stop: ['END'], requestTimeoutSeconds: 30 });
    expect(provider.inference.options).toEqual([
      { key: 'TopK', value: '40' },
      { key: 'Mode', value: 'fast' },
    ]);
    expect(provider.models[0]).toMatchObject({ name: 'flash', inputPrice: 0.3, outputPrice: 2.5, cachedInputPrice: 0.1 });
    // SystemPrompt (de una configuración antigua) no es del perfil: se conserva como clave desconocida.
    expect(model.profiles[0]).toMatchObject({ name: 'Writer', provider: 'Gemini', model: 'flash', extra: { SystemPrompt: 'Be brief', Tools: ['x'] } });
    expect(model.defaultProfile).toBe('Writer');
    expect(model.fallbackProviders).toHaveLength(1);
  });

  it('el estilo de claves se cambia en un solo sitio: salida camelCase y lectura tolerante', () => {
    const camel = toWire(fromWire(full), 'camel') as unknown as Record<string, unknown>;
    expect(Object.keys(camel).sort()).toEqual(['defaultProfile', 'fallbackProviders', 'profiles', 'providers']);
    expect(wireKey('BaseUrl', 'camel')).toBe('baseUrl');
    // Lo escrito en camelCase se lee igual y vuelve a Pascal sin cambios.
    expect(toWire(fromWire(camel as unknown as EnvironmentDto))).toEqual(full);
    expect(toWire(fromWire(camel as unknown as EnvironmentDto), 'camel')).toEqual(camel);
  });

  it('una clave guardada llega como centinela, se marca como guardada y se reenvía como «sin cambios»', () => {
    const model = fromWire({ Providers: { P: { ServiceType: 'openai', BaseUrl: 'u', ApiKey: '********' } }, Profiles: {} });
    expect(model.providers[0]!.apiKeyMasked).toBe(true);
    expect((toWire(model).Providers.P as { ApiKey?: string }).ApiKey).toBe('********');
  });

  it('un valor que no es referencia nunca se conserva: si el servidor lo devolviera en claro, solo queda el centinela', () => {
    const model = fromWire({ Providers: { P: { ServiceType: 'openai', BaseUrl: 'u', ApiKey: 'sk-fuga' } }, Profiles: {} });
    expect(model.providers[0]).toMatchObject({ apiKey: '********', apiKeyMasked: true });
    expect(JSON.stringify(model)).not.toContain('sk-fuga');
  });

  it('omite lo vacío al escribir y tolera un entorno nulo', () => {
    expect(toWire(fromWire(null))).toEqual({ Providers: {}, Profiles: {} });
    const wire = toWire(fromWire(mockEnvironment));
    expect(wire.Providers.OpenRouterBase).not.toHaveProperty('ApiVersion');
    expect(wire.Profiles.Writer).not.toHaveProperty('Fallbacks');
  });

  it('lee Roles, DefaultRole y RoleDefaults como alias y escribe siempre las claves nuevas', () => {
    const legacy = {
      Providers: { P: { ServiceType: 'openai' } },
      Roles: { Old: { Provider: 'P', Model: 'm', SystemPrompt: 'Be brief', Skills: ['s'] } },
      DefaultRole: 'Old',
      RoleDefaults: { Inference: { Temperature: 0.3 } },
    } as unknown as EnvironmentDto;
    const model = fromWire(legacy);
    expect(model.profiles.map((p) => p.name)).toEqual(['Old']);
    expect(model.defaultProfile).toBe('Old');
    expect(model.profileDefaults.inference.temperature).toBe(0.3);
    expect(model.extra).toEqual({});
    const wire = toWire(model) as unknown as Record<string, unknown>;
    expect(Object.keys(wire).sort()).toEqual(['DefaultProfile', 'ProfileDefaults', 'Profiles', 'Providers']);
    // SystemPrompt y Skills de una entrada antigua no se pierden al guardar.
    expect(wire.Profiles).toEqual({ Old: { Provider: 'P', Model: 'm', SystemPrompt: 'Be brief', Skills: ['s'] } });
  });

  it('con la clave nueva y la antigua a la vez gana la nueva y la antigua se descarta', () => {
    const both = {
      Providers: {},
      Profiles: { New: { Provider: 'P', Model: 'm' } },
      Roles: { Old: { Provider: 'P', Model: 'm' } },
      DefaultProfile: 'New',
      DefaultRole: 'Old',
    } as unknown as EnvironmentDto;
    const model = fromWire(both);
    expect(model.profiles.map((p) => p.name)).toEqual(['New']);
    expect(model.defaultProfile).toBe('New');
    expect(toWire(model)).toEqual({ Providers: {}, Profiles: { New: { Provider: 'P', Model: 'm' } }, DefaultProfile: 'New' });
  });

  it('la huella no depende de los uid (dos lecturas del mismo fichero son iguales)', () => {
    expect(fingerprint(fromWire(full))).toBe(fingerprint(fromWire(full)));
  });
});
