// Contrato HTTP del workspace abierto (architecture §13.5): rutas, cuerpos y los errores con código que la interfaz distingue.
import { describe, expect, it, vi } from 'vitest';
import { ApiError, createHttpApi } from './client';

const json = (body: unknown, status = 200) => new Response(JSON.stringify(body), { status, headers: { 'content-type': 'application/json' } });
const calls = (fetchImpl: ReturnType<typeof vi.fn>) => fetchImpl.mock.calls as unknown as [string, RequestInit][];

describe('createHttpApi: workspace', () => {
  it('usa GET /api/workspace y POST /api/workspace/open con el cuerpo tal cual', async () => {
    const fetchImpl = vi.fn(async () => json({ path: 'C:\\ws', name: 'ws', recent: [] }));
    const api = createHttpApi(fetchImpl as unknown as typeof fetch);

    expect((await api.getWorkspace()).name).toBe('ws');
    await api.openWorkspace({ path: 'D:\\otro', create: true, discard: true });

    expect(calls(fetchImpl).map(([url, init]) => `${init.method} ${url}`)).toEqual(['GET /api/workspace', 'POST /api/workspace/open']);
    expect(JSON.parse(String(calls(fetchImpl)[1]![1].body))).toEqual({ path: 'D:\\otro', create: true, discard: true });
  });

  it('un 409 unsaved_changes llega como ApiError con el código y los paquetes', async () => {
    const body = { error: 'Hay cambios', code: 'unsaved_changes', packages: [{ id: 'a'.repeat(32), name: 'pedido' }] };
    const api = createHttpApi((async () => json(body, 409)) as unknown as typeof fetch);

    const error = (await api.openWorkspace({ path: 'D:\\otro' }).catch((e: unknown) => e)) as ApiError;

    expect(error).toBeInstanceOf(ApiError);
    expect(error.status).toBe(409);
    expect(error.code).toBe('unsaved_changes');
    expect(error.body.packages).toEqual(body.packages);
    expect(error.message).toBe('Hay cambios');
  });
});
