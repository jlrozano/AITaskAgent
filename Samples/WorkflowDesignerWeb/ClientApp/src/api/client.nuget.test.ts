import { describe, expect, it, vi } from 'vitest';
import { ApiError, createHttpApi } from './client';
import { createMockApi } from './mock';
import { mockPackageId, nugetVersionOf } from './mockPackages';

const ID = 'a'.repeat(32);

describe('NuGet del paquete: rutas del cliente HTTP', () => {
  it('lee, guarda y restaura con las rutas y los cuerpos del contrato (§16.5)', async () => {
    const calls: { url: string; init: RequestInit }[] = [];
    const state = { requires: [{ id: 'A', version: '1.0.0' }], lock: null, status: 'notRestored', sources: [] };
    const fetchImpl = vi.fn(async (url: string, init: RequestInit) => {
      calls.push({ url, init });
      return new Response(JSON.stringify(state), { status: 200 });
    });
    const api = createHttpApi(fetchImpl as unknown as typeof fetch);

    await expect(api.getNuget(ID)).resolves.toEqual(state);
    await api.saveNuget(ID, [{ id: 'A', version: '1.0.0' }]);
    await api.restoreNuget(ID);
    await api.restoreNuget(ID, true);

    expect(calls.map((c) => `${c.init.method} ${c.url}`)).toEqual([
      `GET /api/packages/${ID}/nuget`,
      `PUT /api/packages/${ID}/nuget`,
      `POST /api/packages/${ID}/nuget/restore`,
      `POST /api/packages/${ID}/nuget/restore`,
    ]);
    expect(JSON.parse(calls[1]!.init.body as string)).toEqual({ requires: [{ id: 'A', version: '1.0.0' }] });
    expect(calls[2]!.init.body).toBeUndefined();
    expect(JSON.parse(calls[3]!.init.body as string)).toEqual({ force: true });
  });
});

describe('NuGet del paquete: API simulada', () => {
  const open = async () => {
    const api = createMockApi({ latencyMs: 0, eventDelayMs: 0 });
    const id = mockPackageId('classify-and-route');
    await api.openPackage(id);
    return { api, id };
  };

  it('un paquete nuevo no declara nada; declarar lo deja sin restaurar y restaurar fija versión exacta y hash', async () => {
    const { api, id } = await open();
    expect((await api.getNuget(id)).status).toBe('none');

    const declared = await api.saveNuget(id, [{ id: 'Humanizer.Core', version: '[2.14,3.0)' }]);
    expect(declared.status).toBe('notRestored');
    expect(declared.lock).toBeNull();

    const restored = await api.restoreNuget(id);
    expect(restored.status).toBe('ready');
    expect(restored.resolved).toBe(true);
    expect(restored.lock!.packages).toEqual([expect.objectContaining({ id: 'Humanizer.Core', version: '2.14.0', direct: true })]);
    expect(restored.lock!.packages[0]!.hash).toMatch(/^sha512-/);
    expect((await api.restoreNuget(id)).resolved).toBe(false);
    expect((await api.restoreNuget(id, true)).resolved).toBe(true);
  });

  it('cambiar lo declarado invalida el lock y quitarlo todo vuelve a «none»', async () => {
    const { api, id } = await open();
    await api.saveNuget(id, [{ id: 'A', version: '1.0.0' }]);
    await api.restoreNuget(id);

    const changed = await api.saveNuget(id, [
      { id: 'A', version: '1.0.0' },
      { id: 'B', version: '2.0.0' },
    ]);
    expect(changed.status).toBe('notRestored');

    expect((await api.saveNuget(id, [])).status).toBe('none');
  });

  it.each([
    [[{ id: 'A', version: '1.*' }], 'floating'],
    [[{ id: '../x', version: '1.0.0' }], 'not a valid NuGet package id'],
    [[{ id: 'A', version: '' }], 'no version'],
    [
      [
        { id: 'A', version: '1.0.0' },
        { id: 'a', version: '2.0.0' },
      ],
      'more than once',
    ],
  ])('rechaza una declaración inválida con 400 invalid_nuget_requirement', async (requires, text) => {
    const { api, id } = await open();
    const error = await api.saveNuget(id, requires).catch((e: unknown) => e);
    expect(error).toBeInstanceOf(ApiError);
    expect((error as ApiError).status).toBe(400);
    expect((error as ApiError).code).toBe('invalid_nuget_requirement');
    expect((error as ApiError).message).toContain(text);
  });

  it('restaurar exige confianza y un paquete que no existe da 502 nuget_restore_failed', async () => {
    const { api, id } = await open();
    await api.saveNuget(id, [{ id: 'A', version: '1.0.0' }]);
    api.controls.setUntrusted(id, true);
    const denied = await api.restoreNuget(id).catch((e: unknown) => e);
    expect((denied as ApiError).code).toBe('untrusted_package');
    expect((denied as ApiError).body.trust!.nuget).toEqual([{ id: 'A', version: '1.0.0', hash: null, direct: true }]);

    await api.trustPackage(id);
    await api.saveNuget(id, [{ id: 'GhostPackage', version: '1.0.0' }]);
    api.controls.setUntrusted(id, false);
    const missing = await api.restoreNuget(id).catch((e: unknown) => e);
    expect((missing as ApiError).status).toBe(502);
    expect((missing as ApiError).code).toBe('nuget_restore_failed');
    expect((missing as ApiError).message).toContain("'GhostPackage'");
    expect((await api.getNuget(id)).status).toBe('notRestored');
  });

  it('la confianza lista los paquetes con su hash cuando hay lock y sin él antes', async () => {
    const { api, id } = await open();
    await api.saveNuget(id, [{ id: 'A', version: '1.2' }]);
    expect((await api.getTrust(id)).nuget).toEqual([{ id: 'A', version: '1.2', hash: null, direct: true }]);
    const before = (await api.getTrust(id)).hash;

    await api.restoreNuget(id);

    const trust = await api.getTrust(id);
    expect(trust.nuget![0]).toEqual(expect.objectContaining({ id: 'A', version: '1.2.0' }));
    expect(trust.nuget![0]!.hash).toMatch(/^sha512-/);
    expect(trust.required).toBe(true);
    expect(trust.hash).not.toBe(before);
  });

  it('el simulador completa la versión a tres partes', () => {
    expect(nugetVersionOf('1')).toBe('1.0.0');
    expect(nugetVersionOf('[2.5,3)')).toBe('2.5.0');
    expect(nugetVersionOf('1.2.3')).toBe('1.2.3');
  });
});
