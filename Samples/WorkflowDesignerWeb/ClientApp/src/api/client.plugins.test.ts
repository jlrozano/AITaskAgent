// Plugins (§25.9): rutas del cliente HTTP con el resultado discriminado del POST y la subida de `.nupkg` en cuerpo crudo, y la API simulada
// (feed, hash, 409, 422, colisión, repositorio local, carpetas pendientes y catálogo vivo).
import { describe, expect, it, vi } from 'vitest';
import { ApiError, createHttpApi } from './client';
import { createMockApi } from './mock';
import { pluginHash } from './mockPlugins';
import type { LoadReportDto, TrustRequestDto } from './types';

const report: LoadReportDto = {
  id: 'Acme.Steps',
  version: '1.2.0',
  origin: 'nuget',
  approved: true,
  recorded: true,
  registered: [],
  skipped: [],
  problems: [],
  notes: [],
  restartRequired: false,
};
const pending: TrustRequestDto = {
  id: 'Acme.Steps',
  version: '1.2.0',
  sha512: 'sha512-AAA',
  closure: 'sha256-bbb',
  dependencies: [],
  assemblies: ['Acme.Steps.dll'],
  kind: 'install',
  askedAtUtc: '2026-10-20T10:00:00Z',
  origin: 'nuget',
};

function http(status: number, body: unknown) {
  const calls: { url: string; init: RequestInit }[] = [];
  const fetchImpl = vi.fn(async (url: string, init: RequestInit) => {
    calls.push({ url, init });
    return new Response(JSON.stringify(body), { status });
  });
  return { api: createHttpApi(fetchImpl as unknown as typeof fetch), calls };
}

const nupkg = (name: string, size = 1024) => new File([new Uint8Array(size)], name);

describe('plugins: cliente HTTP', () => {
  it('lista, busca de nuevo, quita y gestiona el repositorio con las rutas del contrato', async () => {
    const list = { plugins: [], problems: [], pending: [], roots: [], installDirectory: 'i', cacheDirectory: 'c', repositoryDirectory: 'r', sources: [], offline: false, restartRequired: false };
    const { api, calls } = http(200, list);
    await expect(api.getPlugins()).resolves.toEqual(list);
    await api.removePlugin('Acme.Steps');
    await api.rescanPlugins();
    await api.getPluginRepository();
    await api.removeFromPluginRepository('Acme.Steps', '1.2.0');
    expect(calls.map((c) => `${c.init.method} ${c.url}`)).toEqual([
      'GET /api/plugins',
      'DELETE /api/plugins/Acme.Steps',
      'POST /api/plugins/rescan',
      'GET /api/plugins/repo',
      'DELETE /api/plugins/repo/Acme.Steps/1.2.0',
    ]);
  });

  it('sube UN .nupkg en cuerpo crudo octet-stream (sin multipart) y devuelve el 201', async () => {
    const result = { id: 'Acme.Steps', version: '1.2.0', sha512: 'sha512-x', size: 1024, alreadyPresent: false, dependencies: [] };
    const { api, calls } = http(201, result);
    const file = nupkg('acme.steps.1.2.0.nupkg');
    await expect(api.addPluginFile(file)).resolves.toEqual(result);
    expect(calls[0]!.url).toBe('/api/plugins/files');
    expect(calls[0]!.init.method).toBe('POST');
    expect((calls[0]!.init.headers as Record<string, string>)['Content-Type']).toBe('application/octet-stream');
    expect(calls[0]!.init.body).toBe(file);
  });

  it('los errores de la subida son ApiError con su código (400 invalid_nupkg, 409 package_conflict, 413)', async () => {
    for (const [status, code] of [[400, 'invalid_nupkg'], [409, 'package_conflict'], [413, 'too_large']] as const) {
      const { api } = http(status, { error: 'x', code });
      const error = await api.addPluginFile(nupkg('a.1.0.0.nupkg')).catch((e: unknown) => e);
      expect(error).toBeInstanceOf(ApiError);
      expect((error as ApiError).status).toBe(status);
      expect((error as ApiError).code).toBe(code);
    }
  });

  it('200 es installed, con restartRequired y el cuerpo de la aprobación', async () => {
    const { api, calls } = http(200, { installed: true, restartRequired: true, report });
    const request = { origin: 'nuget' as const, id: 'Acme.Steps', version: '1.2.0', approvedSha512: 'sha512-AAA', approvedClosure: 'sha256-bbb' };
    expect(await api.installPlugin(request)).toEqual({ kind: 'installed', restartRequired: true, report });
    const { origin: _origin, ...wire } = request;
    expect(JSON.parse(calls[0]!.init.body as string)).toEqual(wire);
    expect(`${calls[0]!.init.method} ${calls[0]!.url}`).toBe('POST /api/plugins');
  });

  it('202 no lanza: es pending con lo que se cargaría', async () => {
    const { api } = http(202, { installed: false, restartRequired: false, report: { ...report, approved: false }, pending });
    expect(await api.installPlugin({ id: 'Acme.Steps', version: '1.2.0' })).toMatchObject({ kind: 'pending', pending });
  });

  it('409 trust_stale es stale con el pending nuevo', async () => {
    const { api } = http(409, { error: 'review it again', code: 'trust_stale', pending, report });
    expect(await api.installPlugin({ id: 'Acme.Steps', version: '1.2.0', approvedSha512: 'sha512-OLD' })).toEqual({ kind: 'stale', message: 'review it again', pending, report });
  });

  it('422 plugin_install_failed es failed con el informe', async () => {
    const failed = { ...report, approved: false, problems: [{ code: 'nuget-not-found', message: 'nope' }] };
    const { api } = http(422, { error: 'nope', code: 'plugin_install_failed', report: failed });
    expect(await api.installPlugin({ id: 'Ghost', version: '1.0.0' })).toEqual({ kind: 'failed', message: 'nope', report: failed });
  });

  it('400 invalid_plugin lanza ApiError con los problemas; otros errores también', async () => {
    const { api } = http(400, { error: 'bad', code: 'invalid_plugin', problems: ['bad id'] });
    const error = await api.installPlugin({ id: '??', version: '1' }).catch((e: unknown) => e);
    expect(error).toBeInstanceOf(ApiError);
    expect((error as ApiError).body.problems).toEqual(['bad id']);
    const other = http(409, { error: 'otro', code: 'unsaved_changes' });
    await expect(other.api.installPlugin({ id: 'A', version: '1' })).rejects.toBeInstanceOf(ApiError);
  });
});

describe('plugins: API simulada', () => {
  const mock = (options = {}) => createMockApi({ latencyMs: 0, eventDelayMs: 0, ...options });

  it('primer paso 202 sin cargar nada; segundo paso con el hash mostrado instala y el catálogo gana los steps con `plugin`', async () => {
    const api = mock();
    const first = await api.installPlugin({ id: 'Acme.Steps', version: '1.2.0' });
    expect(first.kind).toBe('pending');
    if (first.kind !== 'pending') return;
    expect(first.pending.sha512).toBe(pluginHash('Acme.Steps', '1.2.0'));
    expect(first.pending.origin).toBe('nuget');
    expect(first.pending.dependencies).toEqual([expect.objectContaining({ id: 'Acme.Core', version: '1.0.0' })]);
    expect(first.pending.contributions?.steps?.map((s) => s.tag)).toEqual(['AcmeEcho', 'AcmeUpper']);
    expect((await api.getPlugins()).plugins).toEqual([]);
    expect((await api.getPlugins()).pending).toHaveLength(1);
    expect((await api.getCatalog()).steps.some((s) => s.tag === 'AcmeEcho')).toBe(false);

    const second = await api.installPlugin({ id: 'Acme.Steps', version: '1.2.0', approvedSha512: first.pending.sha512, approvedClosure: first.pending.closure });
    expect(second).toMatchObject({ kind: 'installed', restartRequired: false });
    const catalog = await api.getCatalog();
    expect(catalog.steps.find((s) => s.tag === 'AcmeEcho')!.plugin).toEqual({ id: 'Acme.Steps', version: '1.2.0', origin: 'nuget' });
    expect(catalog.plugins.map((p) => p.id)).toEqual(['Acme.Steps']);
    expect((await api.getPlugins()).pending).toEqual([]);
    expect((await api.getPlugins()).plugins[0]).toMatchObject({ state: 'loaded', tools: ['acme_lookup'], hooks: [expect.objectContaining({ name: 'Acme.Audit' })] });
  });

  it('un hash que no es el mostrado (o ninguno mostrado) da 409 y vuelve a mostrar lo vigente', async () => {
    const api = mock();
    const stale = await api.installPlugin({ id: 'Acme.Steps', version: '1.2.0', approvedSha512: `sha512-${'A'.repeat(86)}==` });
    expect(stale).toMatchObject({ kind: 'stale', pending: { sha512: pluginHash('Acme.Steps', '1.2.0') } });
    expect((await api.getPlugins()).plugins).toEqual([]);
  });

  it('Plain.Steps entra con el nombre completo de la clase como tag; Clash.Steps choca y falla entero (collision)', async () => {
    const api = mock();
    const first = await api.installPlugin({ id: 'Plain.Steps', version: '1.0.0' });
    if (first.kind !== 'pending') throw new Error('se esperaba pending');
    await api.installPlugin({ id: 'Plain.Steps', version: '1.0.0', approvedSha512: first.pending.sha512 });
    const tags = (await api.getCatalog()).steps.map((s) => s.tag);
    expect(tags).toContain('Plain.Steps.PlainStep');
    const clash = await api.installPlugin({ id: 'Clash.Steps', version: '1.0.0' });
    expect(clash).toMatchObject({ kind: 'failed', report: { problems: [{ code: 'collision' }] } });
    expect((await api.getPlugins()).plugins.map((p) => p.id)).toEqual(['Plain.Steps']);
    // El ScriptStep del catálogo sigue siendo el integrado.
    expect((await api.getCatalog()).steps.filter((s) => s.tag === 'ScriptStep')).toHaveLength(1);
  });

  it('ids que no están en el feed son 422 nuget-not-found; versión flotante o id inválido, 400', async () => {
    const api = mock();
    expect(await api.installPlugin({ id: 'Ghost.Steps', version: '1.0.0' })).toMatchObject({ kind: 'failed', report: { problems: [{ code: 'nuget-not-found' }] } });
    await expect(api.installPlugin({ id: 'Acme.Steps', version: '1.*' })).rejects.toMatchObject({ status: 400, code: 'invalid_plugin' });
    await expect(api.installPlugin({ id: '-no', version: '1.0.0' })).rejects.toMatchObject({ status: 400, body: { problems: [expect.stringContaining('not a valid NuGet id')] } });
  });

  it('otra versión de un plugin cargado queda en restart-required; quitar uno cargado exige reiniciar y quitar uno desconocido es 404', async () => {
    const api = mock({ plugins: { installed: ['Acme.Steps'] } });
    const first = await api.installPlugin({ id: 'Acme.Steps', version: '1.3.0' });
    if (first.kind !== 'pending') throw new Error('se esperaba pending');
    expect(first.pending.kind).toBe('update');
    const done = await api.installPlugin({ id: 'Acme.Steps', version: '1.3.0', approvedSha512: first.pending.sha512 });
    expect(done).toMatchObject({ kind: 'installed', restartRequired: true });
    const list = await api.getPlugins();
    expect(list.restartRequired).toBe(true);
    expect(list.plugins[0]).toMatchObject({ version: '1.3.0', loadedVersion: '1.0.0', state: 'restart-required' });
    // Hasta reiniciar, el catálogo sigue con la versión cargada.
    expect((await api.getCatalog()).steps.find((s) => s.tag === 'AcmeEcho')!.plugin!.version).toBe('1.0.0');

    expect(await api.removePlugin('Acme.Steps')).toMatchObject({ removed: true, restartRequired: true });
    await expect(api.removePlugin('Acme.Steps')).rejects.toMatchObject({ status: 404, code: 'plugin_not_found' });
  });

  it('una carpeta nueva se descubre al buscar de nuevo: pendiente de confianza; la que choca sale con error; aprobar la carga', async () => {
    const api = mock();
    expect((await api.getPlugins()).plugins).toEqual([]);
    await api.rescanPlugins();
    const list = await api.getPlugins();
    expect(list.plugins.find((p) => p.id === 'ExamplePlugin')).toMatchObject({ origin: 'folder', state: 'pending-trust', scope: 'workspace' });
    expect(list.plugins.find((p) => p.id === 'Broken.Tools')).toMatchObject({ state: 'error', error: { code: 'collision' } });
    const request = list.pending[0]!;
    expect(request).toMatchObject({ origin: 'folder', id: 'ExamplePlugin', folder: expect.stringContaining('ExamplePlugin') });

    const stale = await api.installPlugin({ origin: 'folder', folder: request.folder!, approvedSha512: `sha512-${'B'.repeat(86)}==` });
    expect(stale.kind).toBe('stale');
    const done = await api.installPlugin({ origin: 'folder', folder: request.folder!, id: request.id, approvedSha512: request.sha512 });
    expect(done).toMatchObject({ kind: 'installed' });
    expect((await api.getPlugins()).plugins.find((p) => p.id === 'ExamplePlugin')).toMatchObject({ state: 'loaded', hooks: [expect.objectContaining({ name: 'Example.Stamp' })] });
    expect((await api.getCatalog()).steps.find((s) => s.tag === 'ExampleUppercase')!.plugin).toMatchObject({ id: 'ExamplePlugin', origin: 'folder' });
  });

  it('los prompts de un plugin se piden con GET y no hay ruta para escribirlos', async () => {
    const { api, calls } = http(200, ['a']);
    await api.listPluginPrompts('Acme.Steps');
    await api.getPluginPrompt('Acme.Steps', 'report_x');
    expect(calls.map((c) => `${c.init.method} ${c.url}`)).toEqual(['GET /api/plugins/Acme.Steps/prompts', 'GET /api/plugins/Acme.Steps/prompts/report_x']);
  });

  it('el simulador da los prompts del plugin cargado, 404 si no está cargado o no existe, y nunca los cambia', async () => {
    const api = mock({ plugins: { demo: true } });
    expect(await api.listPluginPrompts('CodebaseAnalysis')).toEqual(['_common_rules', 'report_errores_prompt', 'report_errores_system']);
    expect((await api.getPluginPrompt('CodebaseAnalysis', 'report_errores_system')).text).toContain('auditor');
    await expect(api.listPluginPrompts('Nope')).rejects.toMatchObject({ status: 404, body: { code: 'plugin_not_found' } });
    await expect(api.getPluginPrompt('CodebaseAnalysis', 'nope')).rejects.toBeInstanceOf(ApiError);
  });

  it('`offline` se refleja en la lista', async () => {
    expect((await mock({ plugins: { offline: true } }).getPlugins()).offline).toBe(true);
    expect((await mock().getPlugins()).offline).toBe(false);
  });

  it('el estado de demostración trae plugins de los dos orígenes, en varios estados, y un repositorio con dos .nupkg', async () => {
    const api = mock({ plugins: { demo: true } });
    const list = await api.getPlugins();
    expect(new Set(list.plugins.map((p) => p.origin))).toEqual(new Set(['folder', 'nuget']));
    expect(new Set(list.plugins.map((p) => p.state))).toEqual(new Set(['loaded', 'restart-required', 'pending-trust', 'error']));
    expect((await api.getPluginRepository()).packages.map((p) => `${p.id} ${p.version}`)).toEqual(['Acme.Steps 1.2.0', 'Acme.Core 1.0.0']);
    expect((await api.getCatalog()).steps.find((s) => s.tag === 'AnalyzeRepo')!.plugin?.id).toBe('CodebaseAnalysis');
  });

  describe('repositorio local', () => {
    it('subir lee id y versión del nombre, no instala nada y avisa de la dependencia que falta', async () => {
      const api = mock();
      const result = await api.addPluginFile(nupkg('acme.steps.1.2.0.nupkg', 2048));
      expect(result).toMatchObject({ id: 'acme.steps', version: '1.2.0', size: 2048, alreadyPresent: false });
      expect(result.sha512).toMatch(/^sha512-/);
      expect(result.dependencies).toEqual([{ id: 'Acme.Core', range: '[1.0.0, )', availableIn: null }]);
      expect((await api.getPlugins()).plugins).toEqual([]);
      expect((await api.getPluginRepository()).packages).toHaveLength(1);

      const core = await api.addPluginFile(nupkg('Acme.Core.1.0.0.nupkg'));
      expect(core.dependencies).toEqual([]);
      expect((await api.getPluginRepository()).packages.find((p) => p.id === 'acme.steps')!.dependencies[0]!.availableIn).toBe('local-repository');
    });

    it('el mismo id, versión y bytes es idempotente (alreadyPresent); otros bytes, 409 package_conflict; no .nupkg, 400', async () => {
      const api = mock();
      await api.addPluginFile(nupkg('x.y.1.0.0.nupkg', 100));
      expect(await api.addPluginFile(nupkg('x.y.1.0.0.nupkg', 100))).toMatchObject({ alreadyPresent: true });
      await expect(api.addPluginFile(nupkg('x.y.1.0.0.nupkg', 101))).rejects.toMatchObject({ status: 409, code: 'package_conflict' });
      await expect(api.addPluginFile(nupkg('roto.nupkg'))).rejects.toMatchObject({ status: 400, code: 'invalid_nupkg' });
      await expect(api.addPluginFile(nupkg('x.z.1.0.0.nupkg', 0))).rejects.toMatchObject({ status: 400, code: 'invalid_nupkg' });
      expect((await api.getPluginRepository()).packages).toHaveLength(1);
    });

    it('instalar desde el repositorio: sin red, una dependencia que ningún origen tiene falla con nuget-not-found nombrándola', async () => {
      const api = mock({ plugins: { offline: true } });
      await api.addPluginFile(nupkg('Acme.Steps.1.2.0.nupkg'));
      expect(await api.installPlugin({ id: 'Acme.Steps', version: '1.2.0' })).toMatchObject({
        kind: 'failed',
        report: { problems: [{ code: 'nuget-not-found', message: expect.stringContaining('Acme.Core') }] },
      });
      await api.addPluginFile(nupkg('Acme.Core.1.0.0.nupkg'));
      expect((await api.installPlugin({ id: 'Acme.Steps', version: '1.2.0' })).kind).toBe('pending');
    });

    it('quitar del repositorio no toca lo instalado; quitar lo que no está es 404', async () => {
      const api = mock({ plugins: { installed: ['Plain.Steps'] } });
      await api.addPluginFile(nupkg('Plain.Steps.1.0.0.nupkg'));
      await api.removeFromPluginRepository('Plain.Steps', '1.0.0');
      expect((await api.getPluginRepository()).packages).toEqual([]);
      expect((await api.getPlugins()).plugins).toHaveLength(1);
      await expect(api.removeFromPluginRepository('Plain.Steps', '1.0.0')).rejects.toMatchObject({ status: 404 });
    });
  });
});
