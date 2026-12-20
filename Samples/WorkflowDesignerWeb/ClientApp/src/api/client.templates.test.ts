// Contrato HTTP de las plantillas de steps (especificación §6.3, §7 y «Web P2/P3» de architecture.md).
import { describe, expect, it, vi } from 'vitest';
import { ApiError, createHttpApi, parameterErrors, templateErrors } from './client';

const ok = (body: unknown = {}, init: ResponseInit = { status: 200 }) => new Response(JSON.stringify(body), init);
const calls = (fetchImpl: ReturnType<typeof vi.fn>) => fetchImpl.mock.calls as unknown as [string, RequestInit][];
const route = ([url, init]: [string, RequestInit]) => `${init.method} ${url}`;

describe('createHttpApi: plantillas', () => {
  it('usa las rutas y cuerpos del contrato', async () => {
    const fetchImpl = vi.fn(async () => ok({}));
    const api = createHttpApi(fetchImpl as unknown as typeof fetch);
    await api.listLibraryTemplates();
    await api.getTemplate('Con-Cuento');
    await api.saveTemplate('t1', { description: 'd', steps: [], schemas: {}, prompts: {} });
    await api.suggestTemplate({ package: 'pkg', stepIds: ['a', 'b'] });
    await api.createTemplate({ name: 'nueva', fromPackage: 'pkg', stepIds: ['a'], parameters: [{ key: 'profileName:a', name: 'perfil' }], overwrite: true });
    await api.instantiateTemplate('t1', { package: 'pkg', params: { n: 3 }, prefix: 'revisar', existingIds: ['x'], x: 10, y: 20 });
    await api.getTemplateOrigins('pkg');
    await api.deleteLibraryItem('templates', 't1');
    await api.renameLibraryItem('templates', 't1', 't2');
    expect(calls(fetchImpl).map(route)).toEqual([
      'GET /api/library/templates',
      'GET /api/library/templates/Con-Cuento',
      'PUT /api/library/templates/t1',
      'POST /api/library/templates/suggest',
      'POST /api/library/templates',
      'POST /api/library/templates/t1/instantiate',
      'GET /api/packages/pkg/template-origins',
      'DELETE /api/library/templates/t1',
      'POST /api/library/templates/t1/rename',
    ]);
    const bodies = calls(fetchImpl).map(([, init]) => (init.body ? JSON.parse(init.body as string) : undefined));
    expect(bodies[3]).toEqual({ package: 'pkg', stepIds: ['a', 'b'] });
    expect(bodies[4]).toMatchObject({ name: 'nueva', fromPackage: 'pkg', stepIds: ['a'], overwrite: true });
    expect(bodies[5]).toEqual({ package: 'pkg', params: { n: 3 }, prefix: 'revisar', existingIds: ['x'], x: 10, y: 20 });
  });

  it('rechaza en local un nombre de plantilla que el navegador normalizaría', async () => {
    const fetchImpl = vi.fn(async () => ok({}));
    const api = createHttpApi(fetchImpl as unknown as typeof fetch);
    await expect(api.getTemplate('..')).rejects.toMatchObject({ status: 400 });
    expect(fetchImpl).not.toHaveBeenCalled();
  });

  it('un 422 invalid_parameters trae los errores por parámetro y un invalid_template, textos', async () => {
    const params = createHttpApi((async () =>
      ok({ error: 'Falta perfil', code: 'invalid_parameters', errors: [{ parameter: 'perfil', message: 'Falta perfil' }, { parameter: '', message: 'Objeto' }] }, { status: 422 })) as unknown as typeof fetch);
    const template = createHttpApi((async () => ok({ error: 'Mala', code: 'invalid_template', errors: ['uno', 'dos'] }, { status: 422 })) as unknown as typeof fetch);
    const a = await params.instantiateTemplate('t', { package: 'p' }).catch((e: unknown) => e);
    const b = await template.saveTemplate('t', { steps: [], schemas: {}, prompts: {} }).catch((e: unknown) => e);
    expect(a).toBeInstanceOf(ApiError);
    expect(parameterErrors(a)).toEqual([
      { parameter: 'perfil', message: 'Falta perfil' },
      { parameter: '', message: 'Objeto' },
    ]);
    expect(templateErrors(b)).toEqual(['uno', 'dos']);
    expect((b as ApiError).message).toBe('Mala');
    expect(parameterErrors(new Error('x'))).toEqual([]);
    expect(templateErrors(a)).toEqual([]);
  });
});
