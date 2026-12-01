import { describe, expect, it, vi } from 'vitest';
import { createHttpApi } from './client';
import { createMockApi } from './mock';

describe('getHooks', () => {
  it('pide GET /api/hooks y devuelve la lista sin el envoltorio', async () => {
    const body = { hooks: [{ name: 'A.B', kind: 'hook', signature: 'Func<X, Task>', source: 'host' }] };
    const fetchImpl = vi.fn(async () => new Response(JSON.stringify(body), { status: 200 }));
    const api = createHttpApi(fetchImpl as unknown as typeof fetch);

    await expect(api.getHooks()).resolves.toEqual(body.hooks);
    expect(fetchImpl).toHaveBeenCalledWith('/api/hooks', expect.objectContaining({ method: 'GET' }));
  });

  it('la API simulada lista hooks de los tres tipos, con nombre único', async () => {
    const hooks = await createMockApi({ latencyMs: 0, eventDelayMs: 0 }).getHooks();

    expect(new Set(hooks.map((h) => h.kind))).toEqual(new Set(['hook', 'stepValidator', 'resultValidator']));
    expect(new Set(hooks.map((h) => h.name)).size).toBe(hooks.length);
  });

  it('el catálogo simulado ofrece los slots de StepBase y, en los LLM, los de LlmStepHooks', async () => {
    const catalog = await createMockApi({ latencyMs: 0, eventDelayMs: 0 }).getCatalog();
    const slots = (tag: string) => catalog.steps.find((s) => s.tag === tag)!.hookSlots!.map((h) => h.name);

    expect(slots('ScriptStep')).toContain('postProcess');
    expect(slots('ScriptStep')).not.toContain('onToolLimit');
    expect(slots('LlmStep')).toContain('onToolLimit');
    expect(catalog.steps.every((s) => s.structural.includes('validators') && s.structural.includes('resultValidators'))).toBe(true);
  });
});
