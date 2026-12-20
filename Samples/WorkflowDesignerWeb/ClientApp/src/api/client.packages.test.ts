// Contrato HTTP de los paquetes (especificación §9.2): rutas, cuerpos, subida/descarga de zips y errores con código.
import { describe, expect, it, vi } from 'vitest';
import { ApiError, createHttpApi, fileNameFromDisposition } from './client';

const ok = (body: unknown = {}, init: ResponseInit = { status: 200 }) => new Response(JSON.stringify(body), init);
const calls = (fetchImpl: ReturnType<typeof vi.fn>) => fetchImpl.mock.calls as unknown as [string, RequestInit][];

describe('createHttpApi: paquetes (§9.2)', () => {
  it('usa las rutas y cuerpos del contrato', async () => {
    const fetchImpl = vi.fn(async () => ok({}));
    const api = createHttpApi(fetchImpl as unknown as typeof fetch);
    await api.listPackages();
    await api.createPackage({ name: 'a b' });
    await api.openPackage('id1');
    await api.openPackage('id1', { recovery: 'recover' });
    await api.savePackage('id1');
    await api.savePackage('id1', { force: true });
    await api.saveAsPackage('id1', 'copia');
    await api.closePackage('id1', true);
    await api.renamePackage('id1', 'nuevo');
    await api.trustPackage('id1');
    await api.trustPackage('id1', 'abc', { name: 'n', steps: [] });
    await api.getWorkflow('id1');
    await api.saveWorkflow('id1', { document: { name: 'n', steps: [] }, layout: { version: 1, positions: {} } });
    await api.validate('id1', { name: 'n', steps: [] });
    await api.getConfig('id1');
    await api.saveConfig('id1', { Providers: {}, Profiles: {} });
    await api.listSchemas('id1');
    await api.getSchema('id1', 'S');
    await api.saveSchema('id1', 'S', { type: 'object' });
    await api.deleteSchema('id1', 'S');
    await api.listPrompts('id1');
    await api.getPrompt('id1', 'p');
    await api.deletePrompt('id1', 'p');
    await api.getTools('id1');
    await api.getSecretsStatus();
    await api.migrateWorkspace(true);
    await api.startRun({ package: 'id1', source: 'working', input: {} });
    expect(calls(fetchImpl).map(([url, init]) => `${init.method} ${url}`)).toEqual([
      'GET /api/packages',
      'POST /api/packages',
      'POST /api/packages/id1/open',
      'POST /api/packages/id1/open',
      'POST /api/packages/id1/save',
      'POST /api/packages/id1/save',
      'POST /api/packages/id1/save-as',
      'POST /api/packages/id1/close',
      'POST /api/packages/id1/rename',
      'POST /api/packages/id1/trust',
      'POST /api/packages/id1/trust',
      'GET /api/packages/id1/workflow',
      'PUT /api/packages/id1/workflow',
      'POST /api/packages/id1/validate',
      'GET /api/packages/id1/config',
      'PUT /api/packages/id1/config',
      'GET /api/packages/id1/schemas',
      'GET /api/packages/id1/schemas/S',
      'PUT /api/packages/id1/schemas/S',
      'DELETE /api/packages/id1/schemas/S',
      'GET /api/packages/id1/prompts',
      'GET /api/packages/id1/prompts/p',
      'DELETE /api/packages/id1/prompts/p',
      'GET /api/packages/id1/tools',
      'GET /api/secrets/status',
      'POST /api/workspace/migrate',
      'POST /api/runs',
    ]);
    const bodies = calls(fetchImpl).map(([, init]) => init.body);
    expect(bodies[1]).toBe('{"name":"a b"}');
    expect(bodies[3]).toBe('{"recovery":"recover"}');
    expect(bodies[4]).toBe('{}');
    expect(bodies[5]).toBe('{"force":true}');
    expect(bodies[6]).toBe('{"name":"copia"}');
    expect(bodies[7]).toBe('{"discard":true}');
    expect(bodies[9]).toBe('{}');
    expect(bodies[10]).toBe('{"hash":"abc","document":{"name":"n","steps":[]}}');
    expect(bodies[25]).toBe('{"dryRun":true}');
    expect(bodies[26]).toBe('{"package":"id1","source":"working","input":{}}');
  });

  it('importa enviando el zip con application/zip y el nombre codificado', async () => {
    const fetchImpl = vi.fn(async () => ok({ name: 'x', file: 'x.zip', hasSecrets: false, open: false, updatedAt: 't' }, { status: 201 }));
    const api = createHttpApi(fetchImpl as unknown as typeof fetch);
    const zip = new Blob(['zip'], { type: 'application/zip' });
    await api.importPackage(zip, 'mi paquete');
    await api.importPackage(zip);
    const [first, second] = calls(fetchImpl);
    expect(first![0]).toBe('/api/packages/import?name=mi%20paquete');
    expect(first![1]).toMatchObject({ method: 'POST', body: zip, headers: expect.objectContaining({ 'Content-Type': 'application/zip' }) });
    expect(second![0]).toBe('/api/packages/import');
  });

  it('exporta: pide secrets=keep|strip, lee el nombre del fichero y las variables requeridas', async () => {
    const fetchImpl = vi.fn(
      async () =>
        new Response('zipbytes', {
          status: 200,
          headers: { 'Content-Type': 'application/zip', 'Content-Disposition': 'attachment; filename="demo.zip"', 'X-Required-Variables': 'WD_A_APIKEY, WD_B_TOKEN' },
        }),
    );
    const api = createHttpApi(fetchImpl as unknown as typeof fetch);
    const exported = await api.exportPackage('id1', 'strip');
    await api.exportPackage('id1', 'keep');
    expect(calls(fetchImpl).map(([url]) => url)).toEqual(['/api/packages/id1/export?secrets=strip', '/api/packages/id1/export?secrets=keep']);
    expect(exported.fileName).toBe('demo.zip');
    expect(exported.requiredVariables).toEqual(['WD_A_APIKEY', 'WD_B_TOKEN']);
    expect(await exported.blob.text()).toBe('zipbytes');
  });

  it('un 501 de exportar sin claves llega con el mensaje del servidor', async () => {
    const api = createHttpApi((async () => ok({ error: 'Llega con P2' }, { status: 501 })) as unknown as typeof fetch);
    await expect(api.exportPackage('id1', 'strip')).rejects.toMatchObject({ status: 501, message: 'Llega con P2' });
  });

  it('el YAML puede llegar como texto o como {yaml}', async () => {
    const plain = createHttpApi((async () => new Response('name: a\nsteps: []\n', { headers: { 'Content-Type': 'text/yaml' } })) as unknown as typeof fetch);
    expect(await plain.getPackageYaml('id1')).toBe('name: a\nsteps: []\n');
    const wrapped = createHttpApi((async () => new Response(JSON.stringify({ yaml: 'name: b\n' }), { headers: { 'Content-Type': 'application/json' } })) as unknown as typeof fetch);
    expect(await wrapped.getPackageYaml('id1')).toBe('name: b\n');
  });

  it('el 409 de guardar expone conflict y savedAt; un 403 expone code', async () => {
    const conflict = createHttpApi((async () => ok({ error: 'cambió', conflict: 'modified', savedAt: '2026-10-18T10:00:00Z' }, { status: 409 })) as unknown as typeof fetch);
    const error = (await conflict.savePackage('id1').catch((e: unknown) => e)) as ApiError;
    expect(error).toMatchObject({ status: 409, body: { conflict: 'modified', savedAt: '2026-10-18T10:00:00Z' } });
    const untrusted = createHttpApi((async () => ok({ error: 'no confías', code: 'untrusted' }, { status: 403 })) as unknown as typeof fetch);
    const forbidden = (await untrusted.startRun({ package: 'id1', input: {} }).catch((e: unknown) => e)) as ApiError;
    expect(forbidden.code).toBe('untrusted');
  });
});

describe('createHttpApi: nombres de schema y prompt en la ruta', () => {
  it('no envía `..` ni `.` (el cliente HTTP los normalizaría y caerían en otra ruta) ni nombres que el servidor rechazaría', async () => {
    const fetchImpl = vi.fn(async () => new Response('{}'));
    const api = createHttpApi(fetchImpl as unknown as typeof fetch);
    for (const name of ['..', '.', '../x', 'a/b', 'a b', 'CON', 'a.']) {
      await expect(api.deleteSchema('id1', name)).rejects.toMatchObject({ status: 400 });
      await expect(api.savePrompt('id1', name, 'x')).rejects.toMatchObject({ status: 400 });
    }
    expect(fetchImpl).not.toHaveBeenCalled();
    await api.getSchema('id1', 'Mi.Schema-1');
    expect(fetchImpl).toHaveBeenCalledTimes(1);
  });
});

describe('fileNameFromDisposition', () => {
  it('filename, filename* y valor por defecto', () => {
    expect(fileNameFromDisposition('attachment; filename=a.zip', 'x.zip')).toBe('a.zip');
    expect(fileNameFromDisposition("attachment; filename*=UTF-8''mi%20flujo.zip", 'x.zip')).toBe('mi flujo.zip');
    expect(fileNameFromDisposition(null, 'x.zip')).toBe('x.zip');
  });
});
