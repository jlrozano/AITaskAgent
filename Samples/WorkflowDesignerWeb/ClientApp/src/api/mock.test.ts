import { afterEach, describe, expect, it, vi } from 'vitest';
import { createMockApi, planRun } from './mock';
import { mockWorkflows } from './mockData';
import { mockPackageId } from './mockPackages';
import type { RunEventDto } from './types';

afterEach(() => {
  vi.useRealTimers();
});

describe('planRun', () => {
  it('recorre el workflow en orden topológico, con tokens en los LlmStep', () => {
    const plan = planRun(mockWorkflows['classify-and-route']!.document, undefined);
    const order = plan.filter((e) => e.type === 'step.started').map((e) => e.stepId);
    expect(order).toEqual(['classify', 'route', 'extract_invoice', 'totals']);
    expect(plan[0]!.type).toBe('run.started');
    expect(plan.at(-1)!.type).toBe('run.completed');
    expect(plan.filter((e) => e.type === 'llm.response')).toHaveLength(2);
  });

  it('un fallo marca el step y sus contenedores y termina con run.failed', () => {
    const plan = planRun(mockWorkflows['refine-loop']!.document, 'facts1');
    const failed = plan.filter((e) => e.type === 'step.completed' && e.data?.success === false).map((e) => e.stepId);
    expect(failed).toEqual(['facts1', 'facts', 'fan']);
    expect(plan.at(-1)!.type).toBe('run.failed');
  });
});

describe('createMockApi', () => {
  it('lista paquetes, crea uno vacío y rechaza nombres no válidos o repetidos', async () => {
    const api = createMockApi({ latencyMs: 0 });
    const names = (await api.listPackages()).map((p) => p.name);
    expect(names).toContain('refine-loop');
    const created = await api.createPackage({ name: 'copia' });
    expect(created).toMatchObject({ name: 'copia', open: false, hasSecrets: false });
    expect((await api.listPackages()).map((p) => p.name)).toContain('copia');
    await expect(api.createPackage({ name: '../x' })).rejects.toMatchObject({ status: 400 });
    await expect(api.createPackage({ name: 'COPIA' })).rejects.toMatchObject({ status: 409 });
  });

  it('el contenido de un paquete exige abrirlo (404) y lo editado llega solo al zip', async () => {
    const api = createMockApi({ latencyMs: 0 });
    const id = mockPackageId('refine-loop');
    await expect(api.getWorkflow(id)).rejects.toMatchObject({ status: 404 });
    const opened = await api.openPackage(id);
    expect(opened).toMatchObject({ readOnly: false, trust: { trusted: true } });
    expect(opened.editId).toBeTruthy();
    const file = await api.getWorkflow(id);
    const edited = { ...file.document, name: 'editado' };
    await api.saveWorkflow(id, { document: edited, layout: file.layout });
    // El PUT escribe también el zip: descartar la copia de trabajo no pierde nada.
    await api.closePackage(id, true);
    await api.openPackage(id);
    expect((await api.getWorkflow(id)).document.name).toBe('editado');
    await api.saveWorkflow(id, { document: { ...edited, name: 'otra vez' }, layout: file.layout });
    await api.savePackage(id);
    await api.closePackage(id, false);
    await api.openPackage(id);
    expect((await api.getWorkflow(id)).document.name).toBe('otra vez');
  });

  it('cerrar con cambios sin descartar da 409; descartar los pierde', async () => {
    const api = createMockApi({ latencyMs: 0 });
    const id = mockPackageId('refine-loop');
    await api.openPackage(id);
    // Un prompt se guarda solo en el zip; solo queda pendiente si el zip cambió por fuera (409 al guardarlo).
    api.controls.touchSaved(id);
    await expect(api.savePrompt(id, 'nuevo', 'hola')).rejects.toMatchObject({ status: 409 });
    await expect(api.closePackage(id, false)).rejects.toMatchObject({ status: 409 });
    await api.closePackage(id, true);
    await api.openPackage(id);
    expect(await api.listPrompts(id)).not.toContain('nuevo');
  });

  it('guardar tras un cambio externo da 409 con conflict; force sobrescribe; guardar como crea otro id', async () => {
    const api = createMockApi({ latencyMs: 0 });
    const id = mockPackageId('refine-loop');
    await api.openPackage(id);
    api.controls.touchSaved(id);
    await expect(api.savePackage(id)).rejects.toMatchObject({ status: 409, body: { conflict: 'modified' } });
    await api.savePackage(id, { force: true });
    const copy = await api.saveAsPackage(id, 'otra');
    expect(copy.id).toBeTruthy();
    expect(copy.id).not.toBe(id);
    expect((await api.listPackages()).find((p) => p.name === 'otra')!.open).toBe(true);
    expect((await api.listPackages()).find((p) => p.id === id)!.open).toBe(false);
  });

  it('renombrar, borrar, importar y exportar', async () => {
    const api = createMockApi({ latencyMs: 0 });
    const id = mockPackageId('support-chat');
    await api.renamePackage(id, 'chat');
    expect((await api.listPackages()).map((p) => p.name)).toContain('chat');
    await api.deletePackage(id);
    expect((await api.listPackages()).map((p) => p.name)).not.toContain('chat');
    await expect(api.importPackage(new Blob([]), 'vacio')).rejects.toMatchObject({ status: 422 });
    const imported = await api.importPackage(new Blob(['zip']), 'ajeno');
    // Un paquete importado sin MCP ni carpetas no tiene nada que confirmar.
    expect((await api.openPackage(imported.id!)).trust).toMatchObject({ required: false, trusted: true });
    // Sin claves que quitar, exportar sin claves no pide variables.
    expect((await api.exportPackage(imported.id!, 'strip')).requiredVariables).toEqual([]);
    expect((await api.exportPackage(imported.id!, 'keep')).fileName).toBe('ajeno.zip');
  });

  it('un paquete ajeno no se ejecuta hasta confiar en él; una copia huérfana pide recuperar o descartar', async () => {
    const api = createMockApi({ latencyMs: 0, untrusted: ['approval-flow'], recoverable: ['refine-loop'] });
    const ajeno = mockPackageId('approval-flow');
    const opened = await api.openPackage(ajeno);
    expect(opened.trust).toMatchObject({ trusted: false, required: true });
    expect(opened.trust!.mcp).toEqual([expect.objectContaining({ name: 'docs', transportType: 'Stdio', command: 'npx' })]);
    expect(opened.trust!.fileToolsDirectories).toEqual(['${HOME}/docs']);
    await expect(api.startRun({ package: ajeno, input: {} })).rejects.toMatchObject({ status: 403, code: 'untrusted_package', body: { trust: { required: true } } });
    await expect(api.getTools(ajeno)).rejects.toMatchObject({ status: 403, code: 'untrusted_package' });
    // Confiar con el hash de lo que se mostró; si la configuración cambió, 409 con lo vigente.
    await expect(api.trustPackage(ajeno, 'hash-viejo')).rejects.toMatchObject({ status: 409, code: 'trust_stale', body: { trust: { hash: opened.trust!.hash } } });
    expect(await api.trustPackage(ajeno, opened.trust!.hash)).toMatchObject({ trusted: true });
    await expect(api.startRun({ package: ajeno, input: {} })).resolves.toMatchObject({ runId: expect.any(String) });
    await expect(api.getTools(ajeno)).resolves.toBeInstanceOf(Array);

    const id = mockPackageId('refine-loop');
    expect(await api.openPackage(id)).toEqual({ readOnly: false, recoverable: true });
    const recovered = await api.openPackage(id, { recovery: 'recover' });
    expect(recovered).toMatchObject({ recovered: true });
    expect((await api.getWorkflow(id)).document.name).toContain('recuperado');
  });

  it('valida perfiles contra proveedores al guardar la configuración', async () => {
    const api = createMockApi({ latencyMs: 0 });
    const id = mockPackageId('classify-and-route');
    await api.openPackage(id);
    const env = await api.getConfig(id);
    env.Profiles.Bad = { Provider: 'Nope', Model: 'm' };
    await expect(api.saveConfig(id, env)).rejects.toThrow(/Nope/);
  });

  it('informa del estado de las claves y de si hay un workspace antiguo por migrar', async () => {
    const api = createMockApi({ latencyMs: 0, legacyWorkspace: true });
    expect(await api.getSecretsStatus()).toMatchObject({ unlocked: true });
    expect(await api.migrateWorkspace(true)).toMatchObject({ dryRun: true, needed: true });
    expect(await api.migrateWorkspace(false)).toMatchObject({ dryRun: false, needed: true });
    expect(await api.migrateWorkspace(true)).toMatchObject({ needed: false });
  });

  it('emite los eventos de una ejecución y los repite desde `after`', async () => {
    vi.useFakeTimers();
    const api = createMockApi({ latencyMs: 0, eventDelayMs: 10 });
    const start = api.startRun({ package: mockPackageId('classify-and-route'), source: 'saved', input: {} });
    await vi.runAllTimersAsync();
    const { runId } = await start;
    const live: RunEventDto[] = [];
    const done = api.subscribeRun(runId, { signal: new AbortController().signal, onEvent: (e) => live.push(e) });
    await vi.runAllTimersAsync();
    await done;
    expect(live.at(-1)!.type).toBe('run.completed');
    expect(live.map((e) => e.seq)).toEqual(live.map((_, i) => i + 1));

    const replay: RunEventDto[] = [];
    await api.subscribeRun(runId, { signal: new AbortController().signal, after: 3, onEvent: (e) => replay.push(e) });
    expect(replay[0]!.seq).toBe(4);
    expect(replay.at(-1)!.type).toBe('run.completed');
  });

  it('cancela una ejecución en curso', async () => {
    vi.useFakeTimers();
    const api = createMockApi({ latencyMs: 0, eventDelayMs: 1000 });
    const start = api.startRun({ package: mockPackageId('refine-loop'), source: 'saved', input: {} });
    await vi.advanceTimersByTimeAsync(0);
    const { runId } = await start;
    await vi.advanceTimersByTimeAsync(1500);
    const cancel = api.cancelRun(runId);
    await vi.advanceTimersByTimeAsync(0);
    await cancel;
    const info = api.getRun(runId);
    await vi.advanceTimersByTimeAsync(0);
    expect((await info).status).toBe('cancelled');
  });
});
