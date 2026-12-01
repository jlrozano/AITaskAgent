import { describe, expect, it, vi } from 'vitest';
import { ApiError, createHttpApi, isMockRequested } from './client';
import { SseParser } from './sse';

function sse(text: string): Response {
  return new Response(text, { status: 200, headers: { 'Content-Type': 'text/event-stream' } });
}

describe('createHttpApi', () => {
  it('traduce el {error} del backend a ApiError con status', async () => {
    const fetchImpl = vi.fn(async () => new Response(JSON.stringify({ error: 'Nombre no válido' }), { status: 400 }));
    const api = createHttpApi(fetchImpl as unknown as typeof fetch);
    const error = await api.getWorkflow('abc').catch((e: unknown) => e);
    expect(error).toBeInstanceOf(ApiError);
    expect(error).toMatchObject({ status: 400, message: 'Nombre no válido' });
  });

  it('un 422 trae los errores de validación', async () => {
    const body = { errors: [{ message: 'Invalid YAML at line 3', line: 3 }] };
    const api = createHttpApi((async () => new Response(JSON.stringify(body), { status: 422 })) as unknown as typeof fetch);
    await expect(api.fromYaml('x: [')).rejects.toMatchObject({ status: 422, message: 'Invalid YAML at line 3', errors: body.errors });
  });

  it('un fallo de red es ApiError con status 0', async () => {
    const api = createHttpApi((async () => {
      throw new TypeError('Failed to fetch');
    }) as unknown as typeof fetch);
    const error = (await api.getCatalog().catch((e: unknown) => e)) as ApiError;
    expect(error.isNetwork).toBe(true);
  });

  it('codifica los nombres en la ruta, envía JSON y acepta 204', async () => {
    const fetchImpl = vi.fn(async () => new Response(null, { status: 204 }));
    const api = createHttpApi(fetchImpl as unknown as typeof fetch);
    await api.savePrompt('p 1', 'a.b', 'hola');
    expect(fetchImpl).toHaveBeenCalledWith('/api/packages/p%201/prompts/a.b', expect.objectContaining({ method: 'PUT', body: '{"text":"hola"}' }));
  });

  it('discardSuspended llama a DELETE /runs/suspended/{id} y acepta 204', async () => {
    const fetchImpl = vi.fn(async () => new Response(null, { status: 204 }));
    const api = createHttpApi(fetchImpl as unknown as typeof fetch);
    await api.discardSuspended('r 1');
    expect(fetchImpl).toHaveBeenCalledWith('/api/runs/suspended/r%201', expect.objectContaining({ method: 'DELETE' }));
  });

  it('subscribeRun reanuda desde `after` y termina con el evento terminal', async () => {
    const urls: string[] = [];
    const fetchImpl = vi.fn(async (url: string) => {
      urls.push(url);
      return sse(
        'id: 4\nevent: run\ndata: {"seq":4,"runId":"r","ts":"t","type":"step.started","stepId":"a"}\n\n' +
          'id: 5\nevent: run\ndata: {"seq":5,"runId":"r","ts":"t","type":"run.completed"}\n\n',
      );
    });
    const api = createHttpApi(fetchImpl as unknown as typeof fetch);
    const types: string[] = [];
    await api.subscribeRun('r', { signal: new AbortController().signal, after: 3, onEvent: (e) => types.push(e.type) });
    expect(urls).toEqual(['/api/runs/r/events?after=3']);
    expect(types).toEqual(['step.started', 'run.completed']);
  });
});

describe('SseParser', () => {
  it('reconstruye eventos partidos entre chunks', () => {
    const text = 'id: 1\nevent: run\ndata: {"a":1}\n\nid: 2\nevent: run\ndata: {"b":2}\n\n';
    for (let cut = 1; cut < text.length; cut++) {
      const got: string[] = [];
      const parser = new SseParser((m) => got.push(`${m.id}:${m.data}`));
      parser.push(text.slice(0, cut));
      parser.push(text.slice(cut));
      expect(got).toEqual(['1:{"a":1}', '2:{"b":2}']);
    }
  });
});

describe('isMockRequested', () => {
  it('con ?mock=1 o VITE_MOCK=1', () => {
    expect(isMockRequested('?mock=1', {})).toBe(true);
    expect(isMockRequested('', { VITE_MOCK: '1' })).toBe(true);
    expect(isMockRequested('?mock=0', {})).toBe(false);
  });
});

describe('createHttpApi: sesiones (§11)', () => {
  const json = (body: unknown, status = 200) => new Response(JSON.stringify(body), { status });

  it('lista por paquete, crea, lee y lanza un turno con las rutas y cuerpos del contrato', async () => {
    const fetchImpl = vi.fn(async () => json({}));
    const api = createHttpApi(fetchImpl as unknown as typeof fetch);
    await api.listSessions('mi paquete');
    await api.listSessions();
    await api.createSession({ package: 'a', title: 't' });
    await api.getSession('s-1');
    await api.startTurn('s-1', { message: 'hola' });
    const calls = fetchImpl.mock.calls as unknown as [string, RequestInit][];
    expect(calls.map(([url, init]) => `${init.method} ${url}`)).toEqual([
      'GET /api/sessions?package=mi%20paquete',
      'GET /api/sessions',
      'POST /api/sessions',
      'GET /api/sessions/s-1',
      'POST /api/sessions/s-1/turns',
    ]);
    expect(calls[2]![1].body).toBe('{"package":"a","title":"t"}');
    expect(calls[4]![1].body).toBe('{"input":{"message":"hola"}}');
  });

  it('borrar manda conversation=true|false y acepta 204; un 409 al lanzar el turno es ApiError', async () => {
    const fetchImpl = vi.fn(async () => new Response(null, { status: 204 }));
    const api = createHttpApi(fetchImpl as unknown as typeof fetch);
    await api.deleteSession('s-1', { conversation: true });
    await api.deleteSession('s-2');
    expect((fetchImpl.mock.calls as unknown as [string][]).map(([url]) => url)).toEqual([
      '/api/sessions/s-1?conversation=true',
      '/api/sessions/s-2?conversation=false',
    ]);
    const busy = createHttpApi((async () => json({ error: 'Turno en curso' }, 409)) as unknown as typeof fetch);
    await expect(busy.startTurn('s-1', {})).rejects.toMatchObject({ status: 409, message: 'Turno en curso' });
  });
});
