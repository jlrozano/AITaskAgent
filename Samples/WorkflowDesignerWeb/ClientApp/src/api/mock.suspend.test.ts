// Contrato 10 sobre la API simulada: tools, suspensión, reanudación y secciones nuevas del entorno.
import { describe, expect, it, vi } from 'vitest';
import type { WorkflowApi } from './client';
import { createMockApi, planRun, rejectionOf } from './mock';
import { mockWorkflows } from './mockData';
import { mockPackageId } from './mockPackages';
import type { EnvironmentDto, JsonValue, RunEventDto } from './types';

const document = () => structuredClone(mockWorkflows['approval-flow']!.document);

async function events(api: WorkflowApi, runId: string): Promise<RunEventDto[]> {
  const seen: RunEventDto[] = [];
  await api.subscribeRun(runId, { signal: new AbortController().signal, onEvent: (e) => seen.push(e) });
  return seen;
}

const types = (list: RunEventDto[]) => list.map((e) => e.type);
const fast = (extra = {}) => createMockApi({ latencyMs: 0, eventDelayMs: 0, ...extra });
const PKG = mockPackageId('approval-flow');

/** Abre el paquete (la configuración solo se lee de una sesión de edición) y devuelve su configuración. */
async function configOf(api: WorkflowApi) {
  await api.openPackage(PKG);
  return api.getConfig(PKG);
}

describe('planRun con SuspendStep', () => {
  it('termina en run.suspended con message, dataToReview y marcador, sin run.completed', () => {
    const plan = planRun(document(), undefined, { input: { text: 'hola' } });
    const last = plan.at(-1)!;
    expect(last.type).toBe('run.suspended');
    expect(last.stepId).toBe('approve');
    expect(last.data).toMatchObject({ stepId: 'approve', marker: 'approval', dataToReview: { text: 'hola' } });
    expect(String(last.data?.message)).toContain('Revisa el borrador');
    expect(plan.map((e) => e.type)).not.toContain('run.completed');
    expect(plan.filter((e) => e.type === 'step.started').map((e) => e.stepId)).toEqual(['draft', 'approve']);
  });

  it('reanudar con una respuesta válida salta lo ya ejecutado y completa', () => {
    const plan = planRun(document(), undefined, {
      resume: { stepId: 'approve', response: { approved: true }, requiredKeys: ['approved'], resumedFrom: 'run-9' },
    });
    expect(plan[1]).toMatchObject({ type: 'run.resumed', data: { resumedFrom: 'run-9' } });
    expect(plan.filter((e) => e.type === 'step.started').map((e) => e.stepId)).toEqual(['approve', 'publish']);
    expect(plan.at(-1)!.type).toBe('run.completed');
  });

  it('una respuesta que no es un objeto con la clave pedida se rechaza y vuelve a suspender con rejectionReason', () => {
    const plan = planRun(document(), undefined, {
      resume: { stepId: 'approve', response: 'sí', requiredKeys: ['approved'], resumedFrom: 'run-9' },
    });
    expect(plan.at(-1)).toMatchObject({ type: 'run.suspended', data: { rejectionReason: expect.stringContaining('«approved»') } });
  });

  it('rejectionOf: objetos con las claves valen; texto, listas y objetos incompletos no', () => {
    expect(rejectionOf({ approved: false }, ['approved'])).toBeNull();
    expect(rejectionOf('x', ['approved'])).not.toBeNull();
    expect(rejectionOf([1], ['approved'])).not.toBeNull();
    expect(rejectionOf({ comment: 'x' }, ['approved'])).not.toBeNull();
    expect(rejectionOf('cualquier cosa', [])).toBeNull();
  });
});

describe('createMockApi: suspensión y reanudación', () => {
  it('suspende, lista la suspensión, reanuda con un runId nuevo y la lista queda vacía', async () => {
    const api = fast();
    const { runId } = await api.startRun({ package: PKG, source: 'saved', input: { text: 'x' } });
    const first = await events(api, runId);
    expect(first.at(-1)!.type).toBe('run.suspended');
    expect((await api.getRun(runId)).status).toBe('suspended');

    const list = await api.listSuspended();
    expect(list).toEqual([expect.objectContaining({ runId, workflow: 'approval-flow', stepId: 'approve', marker: 'approval' })]);
    expect(list[0]).not.toHaveProperty('document');

    const resumed = await api.resumeRun(runId, { approved: true });
    expect(resumed.runId).not.toBe(runId);
    const second = await events(api, resumed.runId);
    expect(types(second).slice(0, 2)).toEqual(['run.started', 'run.resumed']);
    expect(second[1]!.data).toEqual({ resumedFrom: runId });
    expect(second.at(-1)!.type).toBe('run.completed');
    expect(await api.listSuspended()).toEqual([]);
  });

  it('una respuesta rechazada genera otra suspensión con rejectionReason', async () => {
    const api = fast();
    const { runId } = await api.startRun({ package: PKG, source: 'saved', input: {} });
    await events(api, runId);
    const resumed = await api.resumeRun(runId, 'sí');
    const second = await events(api, resumed.runId);
    expect(second.at(-1)).toMatchObject({ type: 'run.suspended', data: { rejectionReason: expect.any(String) } });
    expect((await api.listSuspended()).map((s) => s.runId)).toEqual([resumed.runId]);
  });

  it('startRun admite context y lo refleja en run.started', async () => {
    const api = fast();
    const { runId } = await api.startRun({ package: PKG, source: 'saved', input: {}, context: { metadata: { a: 1 }, conversationId: 'conv-1' } });
    expect((await events(api, runId))[0]!.data).toEqual({ conversationId: 'conv-1' });
  });

  it('reanudar una ejecución inexistente da 404', async () => {
    await expect(fast().resumeRun('nada', {})).rejects.toMatchObject({ status: 404 });
  });

  it('las suspensiones de una sesión anterior se listan y se reanudan con el contexto en fichero', async () => {
    const api = fast({ seedSuspended: [{ workflow: 'approval-flow', stepId: 'approve', runId: 'old-1' }] });
    expect((await api.listSuspended()).map((s) => s.runId)).toEqual(['old-1']);
    const { runId } = await api.resumeRun('old-1', { approved: true });
    expect((await events(api, runId)).at(-1)!.type).toBe('run.completed');
  });

  it('con el contexto en memoria, reanudar una suspensión de una sesión anterior da 409', async () => {
    const api = fast({ seedSuspended: [{ workflow: 'approval-flow', stepId: 'approve', runId: 'old-1' }] });
    const env = await configOf(api);
    env.Storage = { Context: { Type: 'memory' }, Conversation: { Type: 'memory' } };
    await api.saveConfig(PKG, env);
    await expect(api.resumeRun('old-1', { approved: true })).rejects.toMatchObject({ status: 409, message: expect.stringContaining('memoria') });
    expect((await api.listSuspended()).map((s) => s.runId)).toEqual(['old-1']);
  });
});

describe('createMockApi: tools y entorno', () => {
  it('getTools devuelve FileTools y una tool por servidor MCP, y sigue al entorno guardado', async () => {
    const api = fast();
    await api.openPackage(PKG);
    const before = await api.getTools(PKG);
    expect(before.map((t) => t.name)).toEqual(expect.arrayContaining(['read_file', 'list_directory', 'docs_search']));
    expect(before.find((t) => t.name === 'docs_search')!.source).toBe('Mcp:docs');
    const env = await configOf(api);
    env.FileTools = { Enabled: false };
    env.Mcp = [];
    await api.saveConfig(PKG, env);
    expect(await api.getTools(PKG)).toEqual([]);
  });

  it('valida el almacenamiento: tipo distinto de memory exige carpeta', async () => {
    const api = fast();
    const env = await configOf(api);
    env.Storage = { Context: { Type: 'file', Directory: ' ' }, Conversation: { Type: 'memory' } };
    await expect(api.saveConfig(PKG, env)).rejects.toMatchObject({ status: 400, message: expect.stringContaining('contexto') });
  });

  it('valida los servidores MCP: nombre único y transporte con su campo obligatorio', async () => {
    const api = fast();
    const env = await configOf(api);
    env.Mcp = [{ Name: 'a', TransportType: 'Stdio', Command: 'x' }, { Name: 'A', TransportType: 'Stdio', Command: 'y' }];
    await expect(api.saveConfig(PKG, env)).rejects.toMatchObject({ status: 400, message: expect.stringContaining('repetido') });
    env.Mcp = [{ Name: 'a', TransportType: 'Sse' }];
    await expect(api.saveConfig(PKG, env)).rejects.toMatchObject({ status: 400, message: expect.stringContaining('URL') });
  });

  it('los secretos MCP se devuelven como centinela; ${VAR} se queda en claro; el centinela sin secreto previo es 422', async () => {
    const api = fast();
    const env = await configOf(api);
    expect(env.Mcp![0]!.EnvironmentVariables).toEqual({ DOCS_TOKEN: '********', REGION: '${DOCS_REGION}' });

    const next: EnvironmentDto = structuredClone(env);
    next.Mcp = [
      { Name: 'docs', TransportType: 'Stdio', Command: 'npx', EnvironmentVariables: { DOCS_TOKEN: '********', NEW: 'secreto-nuevo' } },
      { Name: 'remote', TransportType: 'StreamableHttp', Url: 'https://x.test', Headers: { Authorization: 'Bearer abc' } },
    ];
    await api.saveConfig(PKG, next);
    const saved = await configOf(api);
    expect(saved.Mcp![0]!.EnvironmentVariables).toEqual({ DOCS_TOKEN: '********', NEW: '********' });
    expect(saved.Mcp![1]!.Headers).toEqual({ Authorization: '********' });
    expect(JSON.stringify(saved)).not.toContain('secreto-nuevo');

    next.Mcp![1] = { Name: 'renamed', TransportType: 'StreamableHttp', Url: 'https://x.test', Headers: { Authorization: '********' } };
    await expect(api.saveConfig(PKG, next)).rejects.toMatchObject({ status: 422 });
  });
});

describe('contrato HTTP', () => {
  it('getTools, listSuspended y resumeRun usan las rutas del contrato', async () => {
    const { createHttpApi } = await import('./client');
    const fetchImpl = vi.fn(async (_url: string, _init?: RequestInit) => new Response(JSON.stringify([]), { status: 200 }));
    const api = createHttpApi(fetchImpl as unknown as typeof fetch);
    await api.getTools('p 1');
    await api.listSuspended();
    const response: JsonValue = { approved: true };
    await api.resumeRun('run 1', response);
    expect(fetchImpl.mock.calls.map((c) => `${c[1]?.method} ${c[0]}`)).toEqual(['GET /api/packages/p%201/tools', 'GET /api/runs/suspended', 'POST /api/runs/run%201/resume']);
    expect(fetchImpl.mock.calls[2]![1]?.body).toBe('{"response":{"approved":true}}');
  });
});
