import { describe, expect, it } from 'vitest';
import { mockEnvironment } from '../../../api/mockData';
import { fromWire, toWire } from './environmentMapping';
import { addProvider, addProfile, providerUsage, removeProvider, renameProvider, renameProfile, uniqueName } from './environmentOps';

describe('environmentOps', () => {
  it('borrar un proveedor referenciado se bloquea y lista los perfiles afectados', () => {
    const model = fromWire(mockEnvironment);
    expect(removeProvider(model, model.providers[0]!.uid)).toBeNull();
    expect(providerUsage(model, 'OpenRouterBase')).toEqual({ profiles: ['Classifier', 'Writer'], inGlobalFallbacks: true });
  });

  it('un proveedor sin referencias se borra; con solo un fallback global también está en uso', () => {
    const { model, uid } = addProvider(fromWire(mockEnvironment));
    expect(removeProvider(model, uid)?.providers).toHaveLength(1);
    const fallbackOnly = { ...model, fallbackProviders: [{ provider: 'NewProvider', model: 'm', extra: {} }] };
    expect(removeProvider(fallbackOnly, uid)).toBeNull();
  });

  it('renombrar un proveedor arrastra perfiles, fallbacks de perfil y fallbacks globales', () => {
    const model = fromWire(mockEnvironment);
    model.profiles[1]!.fallbacks = [{ provider: 'OpenRouterBase', model: 'x', extra: {} }];
    const next = renameProvider(model, model.providers[0]!.uid, 'Router');
    expect(next.profiles.map((r) => r.provider)).toEqual(['Router', 'Router']);
    expect(next.profiles[1]!.fallbacks[0]!.provider).toBe('Router');
    expect(next.fallbackProviders[0]!.provider).toBe('Router');
    expect(Object.keys(toWire(next).Providers)).toEqual(['Router']);
  });

  it('renombrar el perfil por defecto actualiza DefaultProfile', () => {
    const model = fromWire(mockEnvironment);
    expect(renameProfile(model, model.profiles[0]!.uid, 'Triage').defaultProfile).toBe('Triage');
  });

  it('los nombres nuevos no chocan con los existentes', () => {
    expect(uniqueName('NewProfile', ['newprofile'])).toBe('NewProfile2');
    const first = addProfile(fromWire(mockEnvironment));
    expect(addProfile(first.model).model.profiles.map((r) => r.name)).toEqual(['Classifier', 'Writer', 'NewProfile', 'NewProfile2']);
  });
});
