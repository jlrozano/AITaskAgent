// Contrato HTTP de la contraseña maestra y de la biblioteca de configuraciones (especificación §5.4, §9.2 y §6.2).
import { describe, expect, it, vi } from 'vitest';
import { ApiError, createHttpApi, isSecretsLocked, isWrongMasterKey } from './client';

const ok = (body: unknown = {}, init: ResponseInit = { status: 200 }) => new Response(JSON.stringify(body), init);
const calls = (fetchImpl: ReturnType<typeof vi.fn>) => fetchImpl.mock.calls as unknown as [string, RequestInit][];
const route = ([url, init]: [string, RequestInit]) => `${init.method} ${url}`;

describe('createHttpApi: claves', () => {
  it('unlock y lock usan sus rutas; la contraseña solo viaja en el cuerpo del POST', async () => {
    const status = { unlocked: true, source: 'session', hasEncryptedSecrets: true };
    const fetchImpl = vi.fn(async () => ok(status));
    const api = createHttpApi(fetchImpl as unknown as typeof fetch);
    expect(await api.unlockSecrets('s3creta')).toEqual(status);
    await api.lockSecrets();
    const [unlock, lock] = calls(fetchImpl);
    expect(route(unlock!)).toBe('POST /api/secrets/unlock');
    expect(unlock![1].body).toBe(JSON.stringify({ password: 's3creta' }));
    expect(unlock![0]).not.toContain('s3creta');
    expect(route(lock!)).toBe('POST /api/secrets/lock');
  });

  it('si unlock o lock contestan sin cuerpo (204) se pregunta el estado', async () => {
    const fetchImpl = vi.fn(async (url: string) => (url.endsWith('/status') ? ok({ unlocked: true, source: 'session', hasEncryptedSecrets: false }) : new Response(null, { status: 204 })));
    const api = createHttpApi(fetchImpl as unknown as typeof fetch);
    expect((await api.unlockSecrets('x')).unlocked).toBe(true);
    expect(calls(fetchImpl).map(route)).toEqual(['POST /api/secrets/unlock', 'GET /api/secrets/status']);
  });

  it('423 secrets_locked y 422 wrong_master_key se reconocen por su código', async () => {
    const locked = createHttpApi((async () => ok({ error: 'Claves bloqueadas', code: 'secrets_locked' }, { status: 423 })) as unknown as typeof fetch);
    const wrong = createHttpApi((async () => ok({ error: 'Incorrecta', code: 'wrong_master_key' }, { status: 422 })) as unknown as typeof fetch);
    const a = await locked.startRun({ package: 'p', input: {} }).catch((e: unknown) => e);
    const b = await wrong.unlockSecrets('mal').catch((e: unknown) => e);
    expect(a).toBeInstanceOf(ApiError);
    expect(isSecretsLocked(a)).toBe(true);
    expect(isWrongMasterKey(a)).toBe(false);
    expect(isWrongMasterKey(b)).toBe(true);
    expect((b as ApiError).message).toBe('Incorrecta');
    expect(isSecretsLocked(new Error('x'))).toBe(false);
  });

  it('guardar devuelve los avisos del servidor (o ninguno)', async () => {
    const withWarnings = createHttpApi((async () => ok({ changed: true, warnings: ['Recifrado a v2'] })) as unknown as typeof fetch);
    const without = createHttpApi((async () => ok({ changed: true })) as unknown as typeof fetch);
    expect(await withWarnings.savePackage('p')).toEqual({ warnings: ['Recifrado a v2'] });
    expect(await without.savePackage('p')).toEqual({ warnings: [] });
    const config = createHttpApi((async () => new Response(null, { status: 204 })) as unknown as typeof fetch);
    expect(await config.saveConfig('p', { Providers: {}, Profiles: {} })).toEqual([]);
    const configWarn = createHttpApi((async () => ok({ warnings: ['Sin contraseña'] })) as unknown as typeof fetch);
    expect(await configWarn.saveConfig('p', { Providers: {}, Profiles: {} })).toEqual(['Sin contraseña']);
  });
});

describe('createHttpApi: biblioteca de configuraciones', () => {
  it('usa las rutas y cuerpos del contrato', async () => {
    const fetchImpl = vi.fn(async () => ok({ conflicts: [{ kind: 'provider', name: 'A' }], reenter: ["Proveedor 'B'"], warnings: [] }));
    const api = createHttpApi(fetchImpl as unknown as typeof fetch);
    await api.listLibraryConfigs();
    await api.getLibraryConfig('mi-config');
    await api.saveLibraryConfig('default', { Providers: {}, Profiles: {} });
    await api.deleteLibraryConfig('default');
    await api.createLibraryConfig({ name: 'nueva', fromPackage: 'id1', secrets: 'strip' });
    const applied = await api.applyLibraryConfig('default', { package: 'id1', mode: 'merge' });
    await api.renameLibraryItem('configs', 'default', 'otra');
    await api.importLibraryItem('configs', new Blob(['zip']), 'sube');
    await api.importLibraryItem('configs', new Blob(['zip']));
    await api.exportLibraryItem('configs', 'default');
    await api.exportLibraryItem('configs', 'default', 'strip');
    expect(calls(fetchImpl).map(route)).toEqual([
      'GET /api/library/configs',
      'GET /api/library/configs/mi-config',
      'PUT /api/library/configs/default',
      'DELETE /api/library/configs/default',
      'POST /api/library/configs',
      'POST /api/library/configs/default/apply',
      'POST /api/library/configs/default/rename',
      'POST /api/library/configs/import?name=sube',
      'POST /api/library/configs/import',
      'GET /api/library/configs/default/export',
      'GET /api/library/configs/default/export?secrets=strip',
    ]);
    const bodies = calls(fetchImpl).map(([, init]) => init.body);
    expect(bodies[4]).toBe(JSON.stringify({ name: 'nueva', fromPackage: 'id1', secrets: 'strip' }));
    expect(bodies[5]).toBe(JSON.stringify({ package: 'id1', mode: 'merge' }));
    expect(bodies[6]).toBe(JSON.stringify({ name: 'otra' }));
    expect(calls(fetchImpl)[7]![1].headers).toMatchObject({ 'Content-Type': 'application/zip' });
    expect(applied).toEqual({ conflicts: [{ kind: 'provider', name: 'A' }], reenter: ["Proveedor 'B'"], warnings: [] });
  });

  it('apply completa lo que el servidor no mande y los nombres inválidos no salen del cliente', async () => {
    const fetchImpl = vi.fn(async () => ok({}));
    const api = createHttpApi(fetchImpl as unknown as typeof fetch);
    expect(await api.applyLibraryConfig('default', { package: 'id1', mode: 'replace' })).toEqual({ conflicts: [], reenter: [], warnings: [] });
    await expect(api.getLibraryConfig('..')).rejects.toMatchObject({ status: 400 });
    await expect(api.deleteLibraryConfig('a/b')).rejects.toMatchObject({ status: 400 });
    expect(fetchImpl).toHaveBeenCalledTimes(1);
  });

  it('exportar lee el nombre del fichero y 409 library_name_conflict llega con su código', async () => {
    const download = createHttpApi(
      (async () => new Response('zip', { status: 200, headers: { 'Content-Disposition': 'attachment; filename="default.zip"' } })) as unknown as typeof fetch,
    );
    expect((await download.exportLibraryItem('configs', 'default')).fileName).toBe('default.zip');
    const conflict = createHttpApi((async () => ok({ error: 'Ya existe', code: 'library_name_conflict' }, { status: 409 })) as unknown as typeof fetch);
    await expect(conflict.createLibraryConfig({ name: 'x', fromPackage: 'p', secrets: 'keep' })).rejects.toMatchObject({ status: 409, code: 'library_name_conflict' });
  });
});

describe('createHttpApi: secciones de la importación (§20.1) y ajustes NuGet (§20.2)', () => {
  it('lee las secciones y envía `sections` solo cuando se pasan', async () => {
    const fetchImpl = vi.fn(async () => ok([{ id: 'providers', label: 'Proveedores', count: 1, names: ['a'] }]));
    const api = createHttpApi(fetchImpl as unknown as typeof fetch);

    await api.getLibraryConfigSections('team');
    await api.getPackageConfigSections('a'.repeat(32));
    await api.importConfigFromPackage({ package: 'p', fromPackage: 'q', mode: 'merge', sections: ['providers', 'plugins:Acme.Analysis'] });
    await api.importConfigFromPackage({ package: 'p', fromPackage: 'q', mode: 'merge' });
    await api.applyLibraryConfig('team', { package: 'p', mode: 'replace', sections: ['profiles'] });

    const all = calls(fetchImpl);
    expect(all.map(route)).toEqual([
      'GET /api/library/configs/team/sections',
      `GET /api/library/configs/from-package/${'a'.repeat(32)}/sections`,
      'POST /api/library/configs/from-package',
      'POST /api/library/configs/from-package',
      'POST /api/library/configs/team/apply',
    ]);
    expect(JSON.parse(all[2]![1].body as string)).toEqual({ package: 'p', fromPackage: 'q', mode: 'merge', sections: ['providers', 'plugins:Acme.Analysis'] });
    expect(JSON.parse(all[3]![1].body as string)).toEqual({ package: 'p', fromPackage: 'q', mode: 'merge' });
    expect(JSON.parse(all[4]![1].body as string)).toEqual({ package: 'p', mode: 'replace', sections: ['profiles'] });
  });

  it('los ajustes NuGet usan sus rutas y el 400 trae los problemas', async () => {
    const fetchImpl = vi.fn(async (_url: string, init: RequestInit) =>
      init.method === 'PUT' ? ok({ error: 'x', code: 'invalid_nuget_settings', problems: ['a', 'b'] }, { status: 400 }) : ok({ ok: true, kind: 'folder', message: 'ok' }),
    );
    const api = createHttpApi(fetchImpl as unknown as typeof fetch);

    await api.getNugetSettings();
    await api.testNugetSource('C:\feed');
    await api.getNugetCache();
    const failure = await api.saveNugetSettings({ sources: [], cacheDirectory: null }).catch((e: unknown) => e);

    expect(calls(fetchImpl).map(route)).toEqual(['GET /api/nuget/sources', 'POST /api/nuget/sources/test', 'GET /api/nuget/cache', 'PUT /api/nuget/sources']);
    expect(JSON.parse(calls(fetchImpl)[1]![1].body as string)).toEqual({ source: 'C:\feed' });
    expect((failure as ApiError).body.problems).toEqual(['a', 'b']);
  });
});
