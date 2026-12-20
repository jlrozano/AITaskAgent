import { describe, expect, it } from 'vitest';
import { classifyApiKey, maskTypedSecrets, normalizeApiKey, normalizeApiKeys, variableNameOf } from './apiKey';
import { API_KEY_SENTINEL, fromWire, toWire } from './environmentMapping';

const wire = (a: string, b: string) =>
  fromWire({ Providers: { A: { ServiceType: 's', BaseUrl: 'u', ApiKey: a }, B: { ServiceType: 's', BaseUrl: 'u', ApiKey: b } }, Profiles: {} });

describe('apiKey', () => {
  it('clasifica vacío, referencia, clave guardada y secreto tecleado', () => {
    expect(classifyApiKey({ apiKey: '', apiKeyMasked: false })).toBe('empty');
    expect(classifyApiKey({ apiKey: '${OPENAI_API_KEY}', apiKeyMasked: false })).toBe('reference');
    expect(classifyApiKey({ apiKey: API_KEY_SENTINEL, apiKeyMasked: true })).toBe('saved');
    expect(classifyApiKey({ apiKey: 'sk-abc123', apiKeyMasked: false })).toBe('secret');
    expect(classifyApiKey({ apiKey: 'OPENAI_API_KEY', apiKeyMasked: false })).toBe('secret');
  });

  it('solo se recortan espacios; un nombre suelto no se envuelve', () => {
    expect(normalizeApiKey(' GROQ_API_KEY ')).toBe('GROQ_API_KEY');
    expect(variableNameOf('${GROQ_API_KEY}')).toBe('GROQ_API_KEY');
  });

  it('normalizeApiKeys no toca la clave guardada', () => {
    const model = wire(API_KEY_SENTINEL, '${X}');
    const out = normalizeApiKeys({ ...model, providers: model.providers.map((p) => (p.name === 'B' ? { ...p, apiKey: '  sk-1 ' } : p)) });
    expect(out.providers.map((p) => p.apiKey)).toEqual([API_KEY_SENTINEL, 'sk-1']);
  });

  it('maskTypedSecrets deja el centinela donde había un secreto y respeta las referencias', () => {
    const model = wire(API_KEY_SENTINEL, '${X}');
    const typed = { ...model, providers: model.providers.map((p) => (p.name === 'B' ? { ...p, apiKey: 'sk-secreto' } : { ...p, apiKey: '', apiKeyMasked: false })) };
    const out = maskTypedSecrets(typed);
    expect(out.providers.map((p) => [p.apiKey, p.apiKeyMasked])).toEqual([['', false], [API_KEY_SENTINEL, true]]);
    expect(JSON.stringify(out)).not.toContain('sk-secreto');
    const ref = maskTypedSecrets(wire('${A}', '${B}'));
    expect(ref.providers.map((p) => p.apiKey)).toEqual(['${A}', '${B}']);
    expect((toWire(out).Providers.B as { ApiKey?: string }).ApiKey).toBe(API_KEY_SENTINEL);
  });
});
