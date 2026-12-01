import { describe, expect, it, vi } from 'vitest';
import { ApiError, createHttpApi } from './client';
import { createMockApi } from './mock';

const ID = 'a'.repeat(32);

describe('JavaScript del paquete: rutas del cliente HTTP', () => {
  it('usa las rutas y los cuerpos del contrato (§18.5)', async () => {
    const calls: { url: string; init: RequestInit }[] = [];
    const fetchImpl = vi.fn(async (url: string, init: RequestInit) => {
      calls.push({ url, init });
      if (url.endsWith('/script-host')) return new Response(JSON.stringify({ hostFunctions: ['config.get'] }), { status: 200 });
      if (init.method === 'PUT' || init.method === 'DELETE') return new Response(null, { status: 204 });
      return new Response(JSON.stringify({ hostFunctions: [], libraries: [] }), { status: 200 });
    });
    const api = createHttpApi(fetchImpl as unknown as typeof fetch);

    await api.getScriptCatalog();
    await api.getPackageScripts(ID);
    await api.savePackageScript(ID, 'text', 'exports.x = 1;');
    await api.deletePackageScript(ID, 'text');
    await expect(api.savePackageScriptHost(ID, ['config.get'])).resolves.toEqual(['config.get']);

    expect(calls.map((c) => `${c.init.method} ${c.url}`)).toEqual([
      'GET /api/script/catalog',
      `GET /api/packages/${ID}/scripts`,
      `PUT /api/packages/${ID}/scripts/text`,
      `DELETE /api/packages/${ID}/scripts/text`,
      `PUT /api/packages/${ID}/script-host`,
    ]);
    expect(JSON.parse(calls[2]!.init.body as string)).toEqual({ text: 'exports.x = 1;' });
    expect(JSON.parse(calls[4]!.init.body as string)).toEqual({ hostFunctions: ['config.get'] });
  });
});

describe('JavaScript del paquete: API simulada', () => {
  const open = async () => {
    const api = createMockApi({ latencyMs: 0, eventDelayMs: 0 });
    const created = await api.createPackage({ name: 'js-fixture' });
    const id = created.id!;
    await api.openPackage(id);
    return { api, id };
  };

  it('el catálogo ofrece las tres funciones del host con su esquema', async () => {
    const { api } = await open();

    const catalog = await api.getScriptCatalog();

    expect(catalog.hostFunctions.map((f) => f.name)).toEqual(['config.get', 'file.exists', 'file.readText']);
    expect(catalog.hostFunctions.every((f) => f.grantable && f.argsSchema?.type === 'string')).toBe(true);
  });

  it('una librería se guarda, se lista con su hash, se actualiza y se borra', async () => {
    const { api, id } = await open();
    expect((await api.getPackageScripts(id)).libraries).toEqual([]);

    await api.savePackageScript(id, 'text', 'exports.x = 1;');
    await api.savePackageScript(id, 'a-first', 'exports.y = 2;');

    const listed = await api.getPackageScripts(id);
    expect(listed.libraries.map((l) => l.name)).toEqual(['a-first', 'text']);
    expect(listed.libraries[1]).toMatchObject({ name: 'text', text: 'exports.x = 1;' });
    expect(listed.libraries[1]!.sha256).toHaveLength(64);

    await api.savePackageScript(id, 'text', '');
    expect((await api.getPackageScripts(id)).libraries.map((l) => l.name)).toEqual(['a-first']);
    await api.deletePackageScript(id, 'a-first');
    expect((await api.getPackageScripts(id)).libraries).toEqual([]);
    await expect(api.deletePackageScript(id, 'a-first')).rejects.toMatchObject({ status: 404 });
  });

  it('un nombre inválido es un 400 con su código', async () => {
    const { api, id } = await open();

    await expect(api.savePackageScript(id, 'a b', 'x')).rejects.toSatisfy(
      (e: unknown) => e instanceof ApiError && e.status === 400 && e.body.code === 'invalid_script_name',
    );
  });

  it('pedir funciones del host se valida y hace que el paquete exija confianza', async () => {
    const { api, id } = await open();
    api.controls.setUntrusted(id, true);
    expect((await api.getTrust(id)).required).toBe(false);

    await expect(api.savePackageScriptHost(id, ['net.fetch'])).rejects.toMatchObject({ status: 400 });
    await expect(api.savePackageScriptHost(id, ['file.readText', 'config.get'])).resolves.toEqual(['config.get', 'file.readText']);

    const trust = await api.getTrust(id);
    expect(trust.required).toBe(true);
    expect(trust.trusted).toBe(false);
    expect(trust.scripts!.hostFunctions.map((f) => [f.name, f.granted])).toEqual([
      ['config.get', true],
      ['file.readText', true],
    ]);
    expect((await api.getPackageScripts(id)).hostFunctions).toEqual(['config.get', 'file.readText']);

    await api.savePackageScriptHost(id, []);
    expect((await api.getTrust(id)).required).toBe(false);
  });

  it('las librerías solas no exigen confianza pero sí salen en el resumen; cambiar una con petición cambia el hash', async () => {
    const { api, id } = await open();
    await api.savePackageScript(id, 'text', 'exports.x = 1;');
    const alone = await api.getTrust(id);
    expect(alone.required).toBe(false);
    expect(alone.scripts!.libraries[0]).toMatchObject({ name: 'text', lineCount: 1 });

    await api.savePackageScriptHost(id, ['config.get']);
    const before = (await api.getTrust(id)).hash;
    await api.savePackageScript(id, 'text', 'exports.x = 2;');

    expect((await api.getTrust(id)).hash).not.toBe(before);
  });
});

describe('Validadores JavaScript en la API simulada (§18.7)', () => {
  it('getPackageHooks lista las funciones que exportan las librerías del paquete y dice cuáles no exportan nada', async () => {
    const api = createMockApi({ latencyMs: 0, eventDelayMs: 0 });
    const { id } = await api.createPackage({ name: 'js-validators' });
    await api.openPackage(id!);
    expect((await api.getPackageHooks(id!)).scriptFunctions).toEqual([]);

    await api.savePackageScript(id!, 'stock', 'exports.inStock = function (args) { return true; };\nexports.limit = 3;');
    await api.savePackageScript(id!, 'empty', 'var x = 1;');

    const hooks = await api.getPackageHooks(id!);
    expect(hooks.scriptFunctions).toEqual([{ name: 'js:stock.inStock', library: 'stock', function: 'inStock', source: 'package' }]);
    expect(hooks.scriptProblems).toEqual(['scripts/empty.js: no exporta ninguna función.']);
  });

  it('con el plugin de demostración cargado: su objeto de script en el catálogo (con object) y sus librerías', async () => {
    const api = createMockApi({ latencyMs: 0, eventDelayMs: 0, plugins: { demo: true } });

    const catalog = await api.getScriptCatalog();
    expect(catalog.hostFunctions.filter((f) => f.object).map((f) => [f.name, f.object])).toEqual([
      ['analysis.fileCount', 'analysis'],
      ['analysis.ping', 'analysis'],
    ]);
    expect(catalog.libraries).toEqual([{ name: 'findings', description: null, source: 'plugin:CodebaseAnalysis' }]);
    const plugin = (await api.getPlugins()).plugins.find((p) => p.id === 'CodebaseAnalysis')!;
    expect(plugin.scriptObjects!.map((o) => o.name)).toEqual(['analysis']);
    expect(plugin.scriptLibraries).toEqual(['findings']);
  });
});
