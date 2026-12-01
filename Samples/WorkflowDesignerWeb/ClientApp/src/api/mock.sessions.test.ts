// Contrato 11 sobre la API simulada: sesiones, turnos con memoria, fallo, suspensión, reanudación y borrado.
import { describe, expect, it } from 'vitest';
import type { WorkflowApi } from './client';
import { createMockApi } from './mock';
import { mockPackageId } from './mockPackages';
import { messageText } from './mockSessions';
import type { RunEventDto, SessionDto } from './types';

const fast = (extra = {}) => createMockApi({ latencyMs: 0, eventDelayMs: 0, ...extra });

async function finish(api: WorkflowApi, runId: string): Promise<RunEventDto[]> {
  const seen: RunEventDto[] = [];
  await api.subscribeRun(runId, { signal: new AbortController().signal, onEvent: (e) => seen.push(e) });
  return seen;
}

async function turn(api: WorkflowApi, session: SessionDto, input: unknown) {
  const started = await api.startTurn(session.id, input as never);
  await finish(api, started.runId);
  return started;
}

describe('createMockApi: sesiones', () => {
  it('crea una sesión con conversationId y memoria vacía; el título sale del primer mensaje', async () => {
    const api = fast();
    const session = await api.createSession({ package: mockPackageId('support-chat') });
    expect(session).toMatchObject({ workflow: 'support-chat', conversationId: `sess-${session.id}`, memory: {}, items: [], turns: 0 });
    expect(session.title).toBe('support-chat');
    await turn(api, session, { message: 'Hola, tengo una duda sobre mi factura' });
    const after = await api.getSession(session.id);
    expect(after.title).toBe('Hola, tengo una duda sobre mi factura');
    expect(after.turns).toBe(1);
  });

  it('el segundo turno usa la memoria del primero (context.set simulado)', async () => {
    const api = fast();
    const session = await api.createSession({ package: mockPackageId('support-chat') });
    await turn(api, session, { message: 'me llamo Ana' });
    await turn(api, session, { message: '¿cómo me llamo?' });
    const after = await api.getSession(session.id);
    expect(after.items.map((t) => t.status)).toEqual(['completed', 'completed']);
    expect(after.items[1]!.output).toContain('Recuerdo que en el turno anterior dijiste «me llamo Ana»');
    expect(after.memory).toMatchObject({ lastInput: '¿cómo me llamo?', turns: 2 });
    const { result } = await api.getRun(after.items[1]!.runId);
    expect(result).toBe(after.items[1]!.output);
    expect(after.items[1]!.promptTokens).toBeGreaterThan(0);
    expect(after.items[1]!.durationMs).toBeGreaterThanOrEqual(0);
  });

  it('un turno que falla queda failed con su error y no toca la memoria', async () => {
    const api = fast();
    const session = await api.createSession({ package: mockPackageId('support-chat') });
    await turn(api, session, { message: 'uno' });
    await turn(api, session, { message: 'dos', $failAt: 'reply' });
    const after = await api.getSession(session.id);
    expect(after.items[1]).toMatchObject({ status: 'failed', error: expect.stringContaining('reply') });
    expect(after.memory.lastInput).toBe('uno');
  });

  it('responde 409 si hay un turno en curso y 404 si la sesión no existe', async () => {
    const api = fast({ eventDelayMs: 20 });
    const session = await api.createSession({ package: mockPackageId('support-chat') });
    await api.startTurn(session.id, { message: 'a' });
    await expect(api.startTurn(session.id, { message: 'b' })).rejects.toMatchObject({ status: 409 });
    await expect(api.getSession('nope')).rejects.toMatchObject({ status: 404 });
    await expect(api.createSession({ package: mockPackageId('no-existe') })).rejects.toMatchObject({ status: 404 });
  });

  it('cancelar el run deja el turno cancelled', async () => {
    const api = fast({ eventDelayMs: 30 });
    const session = await api.createSession({ package: mockPackageId('support-chat') });
    const { runId } = await api.startTurn(session.id, { message: 'a' });
    await api.cancelRun(runId);
    expect((await api.getSession(session.id)).items[0]).toMatchObject({ status: 'cancelled' });
  });

  it('una suspensión deja el turno suspended; reanudar sustituye el runId, guarda resumedFrom y completa', async () => {
    const api = fast();
    const session = await api.createSession({ package: mockPackageId('approval-flow') });
    const { runId } = await api.startTurn(session.id, { text: 'x' });
    await finish(api, runId);
    const suspended = (await api.getSession(session.id)).items[0]!;
    expect(suspended).toMatchObject({ status: 'suspended', runId, suspension: { stepId: 'approve', marker: 'approval' } });
    expect(suspended.suspension?.message).toContain('Revisa el borrador');

    // Respuesta rechazada: otro runId, vuelve a suspenderse con el motivo.
    const rejected = await api.resumeRun(runId, 'sí');
    await finish(api, rejected.runId);
    const again = (await api.getSession(session.id)).items[0]!;
    expect(again).toMatchObject({ status: 'suspended', runId: rejected.runId, resumedFrom: runId });
    expect(again.suspension?.rejectionReason).toContain('«approved»');

    const accepted = await api.resumeRun(rejected.runId, { approved: true });
    await finish(api, accepted.runId);
    const done = (await api.getSession(session.id)).items[0]!;
    expect(done).toMatchObject({ status: 'completed', runId: accepted.runId, resumedFrom: rejected.runId });
    expect(done.suspension).toBeUndefined();
  });

  it('descartar la suspensión deja el turno cancelled y libera la sesión', async () => {
    const api = fast();
    const session = await api.createSession({ package: mockPackageId('approval-flow') });
    const { runId } = await api.startTurn(session.id, { text: 'x' });
    await finish(api, runId);
    await api.discardSuspended(runId);
    expect((await api.getSession(session.id)).items[0]).toMatchObject({ status: 'cancelled' });
    await expect(api.startTurn(session.id, { text: 'y' })).resolves.toMatchObject({ n: 2 });
  });

  it('un título dado al crear no lo sustituye el primer mensaje; borrar con un turno en curso es 409 y con uno suspendido lo descarta', async () => {
    const api = fast({ eventDelayMs: 30 });
    const named = await api.createSession({ package: mockPackageId('support-chat'), title: 'Mi título' });
    const { runId } = await api.startTurn(named.id, { message: 'otra cosa' });
    expect((await api.getSession(named.id)).title).toBe('Mi título');
    await expect(api.deleteSession(named.id)).rejects.toMatchObject({ status: 409 });
    await finish(api, runId);

    const approval = await api.createSession({ package: mockPackageId('approval-flow') });
    const started = await api.startTurn(approval.id, { text: 'x' });
    await finish(api, started.runId);
    expect(await api.listSuspended()).toHaveLength(1);
    await api.deleteSession(approval.id);
    expect(await api.listSuspended()).toEqual([]);
  });

  it('lista por workflow, la más reciente primero, y borra', async () => {
    const api = fast();
    const first = await api.createSession({ package: mockPackageId('support-chat'), title: 'Primera' });
    await new Promise((r) => setTimeout(r, 5));
    const second = await api.createSession({ package: mockPackageId('support-chat'), title: 'Segunda' });
    await api.createSession({ package: mockPackageId('refine-loop') });
    expect((await api.listSessions(mockPackageId('support-chat'))).map((s) => s.title)).toEqual(['Segunda', 'Primera']);
    expect(await api.listSessions()).toHaveLength(3);
    await api.deleteSession(first.id, { conversation: true });
    expect((await api.listSessions(mockPackageId('support-chat'))).map((s) => s.id)).toEqual([second.id]);
    await expect(api.deleteSession(first.id)).rejects.toMatchObject({ status: 404 });
  });

  it('las suspensiones de sesión salen en /runs/suspended con resumable', async () => {
    const api = fast();
    const session = await api.createSession({ package: mockPackageId('approval-flow') });
    const { runId } = await api.startTurn(session.id, { text: 'x' });
    await finish(api, runId);
    expect(await api.listSuspended()).toEqual([expect.objectContaining({ runId, workflow: 'approval-flow', resumable: true })]);
  });
});

describe('messageText', () => {
  it('cadena, primera propiedad de texto (sin $…) o JSON compacto', () => {
    expect(messageText('hola')).toBe('hola');
    expect(messageText({ $failAt: 'x', message: 'hola' })).toBe('hola');
    expect(messageText({ n: 1 })).toBe('{"n":1}');
  });
});
