// `POST /packages/{id}/providers/{name}/models`: ruta, sin cuerpo (la clave nunca viaja) y errores con código.
import { describe, expect, it, vi } from 'vitest';
import { ApiError, createHttpApi } from './client';

const json = (body: unknown, init: ResponseInit = { status: 200 }) => new Response(JSON.stringify(body), init);

describe('createHttpApi: modelos de un proveedor', () => {
  it('hace POST sin cuerpo con el nombre codificado y devuelve la lista', async () => {
    const fetchImpl = vi.fn(async () => json({ models: [{ name: 'a/b:free', displayName: 'A B' }], source: 'api' }));
    const api = createHttpApi(fetchImpl as unknown as typeof fetch);

    const result = await api.listProviderModels('id1', 'Open Router/1');

    expect(result).toEqual({ models: [{ name: 'a/b:free', displayName: 'A B' }], source: 'api' });
    const [url, init] = (fetchImpl.mock.calls as unknown as [string, RequestInit][])[0]!;
    expect(url).toBe('/api/packages/id1/providers/Open%20Router%2F1/models');
    expect(init.method).toBe('POST');
    expect(init.body).toBeUndefined();
  });

  it('un fallo del proveedor llega como ApiError con su código', async () => {
    const api = createHttpApi((async () => json({ error: 'The provider rejected the API key (HTTP 401).', code: 'models_unauthorized' }, { status: 502 })) as unknown as typeof fetch);
    const error = (await api.listProviderModels('id1', 'P').catch((e: unknown) => e)) as ApiError;
    expect(error).toBeInstanceOf(ApiError);
    expect(error.status).toBe(502);
    expect(error.code).toBe('models_unauthorized');
  });

  it('el catálogo trae los tipos de servicio y los valores por defecto de los tiempos', async () => {
    const api = createHttpApi((async () =>
      json({
        steps: [],
        plugins: [],
        llm: { serviceTypes: [{ name: 'openai', listsModels: true }] },
        timeouts: { defaultWorkflowSeconds: 1800, defaultStepSeconds: 300, maxSeconds: 86400, containerTags: ['GroupStep'] },
      })) as unknown as typeof fetch);
    const catalog = await api.getCatalog();
    expect(catalog.llm?.serviceTypes[0]).toEqual({ name: 'openai', listsModels: true });
    expect(catalog.timeouts?.defaultStepSeconds).toBe(300);
  });
});
