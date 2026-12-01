import { describe, expect, it } from 'vitest';
import { mockEnvironment } from '../../../api/mockData';
import { fromWire, toWire } from './environmentMapping';
import { addProvider, addRole, providerUsage, removeProvider, renameProvider, renameRole, uniqueName } from './environmentOps';

describe('environmentOps', () => {
  it('borrar un proveedor referenciado se bloquea y lista los roles afectados', () => {
    const model = fromWire(mockEnvironment);
    expect(removeProvider(model, model.providers[0]!.uid)).toBeNull();
    expect(providerUsage(model, 'OpenRouterBase')).toEqual({ roles: ['Classifier', 'Writer'], inGlobalFallbacks: true });
  });

  it('un proveedor sin referencias se borra; con solo un fallback global también está en uso', () => {
    const { model, uid } = addProvider(fromWire(mockEnvironment));
    expect(removeProvider(model, uid)?.providers).toHaveLength(1);
    const fallbackOnly = { ...model, fallbackProviders: [{ provider: 'NewProvider', model: 'm', extra: {} }] };
    expect(removeProvider(fallbackOnly, uid)).toBeNull();
  });

  it('renombrar un proveedor arrastra roles, fallbacks de rol y fallbacks globales', () => {
    const model = fromWire(mockEnvironment);
    model.roles[1]!.fallbacks = [{ provider: 'OpenRouterBase', model: 'x', extra: {} }];
    const next = renameProvider(model, model.providers[0]!.uid, 'Router');
    expect(next.roles.map((r) => r.provider)).toEqual(['Router', 'Router']);
    expect(next.roles[1]!.fallbacks[0]!.provider).toBe('Router');
    expect(next.fallbackProviders[0]!.provider).toBe('Router');
    expect(Object.keys(toWire(next).Providers)).toEqual(['Router']);
  });

  it('renombrar el rol por defecto actualiza DefaultRole', () => {
    const model = fromWire(mockEnvironment);
    expect(renameRole(model, model.roles[0]!.uid, 'Triage').defaultRole).toBe('Triage');
  });

  it('los nombres nuevos no chocan con los existentes', () => {
    expect(uniqueName('NewRole', ['newrole'])).toBe('NewRole2');
    const first = addRole(fromWire(mockEnvironment));
    expect(addRole(first.model).model.roles.map((r) => r.name)).toEqual(['Classifier', 'Writer', 'NewRole', 'NewRole2']);
  });
});
