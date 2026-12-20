// Workspace simulado: el abierto, los recientes, las validaciones y los 409 que el backend daría al abrir otro.
import { describe, expect, it } from 'vitest';
import { ApiError } from './client';
import { createMockApi } from './mock';
import { MOCK_DEFAULT_WORKSPACE } from './mockWorkspace';

const make = (workspace = {}) => createMockApi({ latencyMs: 0, eventDelayMs: 0, workspace });
const failure = async (promise: Promise<unknown>): Promise<ApiError> => {
  try {
    await promise;
  } catch (e) {
    return e as ApiError;
  }
  throw new Error('Se esperaba un rechazo.');
};

describe('mock: getWorkspace', () => {
  it('por defecto es el de ejemplo en la ubicación por defecto, sin repositorio y sin recientes más que él', async () => {
    const info = await make().getWorkspace();
    expect(info).toMatchObject({ path: MOCK_DEFAULT_WORKSPACE, name: 'default', isDefault: true, isSample: true, source: 'default' });
    expect(info.gitRepository).toBeUndefined();
    expect(info.recent).toEqual([{ path: MOCK_DEFAULT_WORKSPACE, name: 'default', exists: true, current: true }]);
  });

  it('avisa del repositorio git que contiene al workspace', async () => {
    const info = await make({ workspace: 'C:\\repo\\ws', gitRoots: ['C:\\repo'] }).getWorkspace();
    expect(info.gitRepository).toBe('C:\\repo');
    expect(info.source).toBe('explicit');
  });
});

describe('mock: openWorkspace', () => {
  it('abre uno existente, lo pone el primero de los recientes y deja los paquetes del nuevo', async () => {
    const api = make({ otherWorkspaces: ['D:\\otro'] });
    const [first] = await api.listPackages();
    await api.openPackage(first!.id!);
    const info = await api.openWorkspace({ path: 'D:\\otro' });
    expect(info).toMatchObject({ path: 'D:\\otro', name: 'otro', isDefault: false, source: 'opened' });
    expect(info.recent.map((r) => r.path)).toEqual(['D:\\otro', MOCK_DEFAULT_WORKSPACE]);
    expect((await api.listPackages()).every((p) => !p.open)).toBe(true);
    // Vuelve al anterior.
    expect((await api.openWorkspace({ path: MOCK_DEFAULT_WORKSPACE })).isSample).toBe(true);
  });

  it('crea uno nuevo (sembrado) y no deja crear sobre uno que ya existe', async () => {
    const api = make();
    const created = await api.openWorkspace({ path: 'D:\\nuevo', create: true });
    expect(created).toMatchObject({ path: 'D:\\nuevo', isSample: true });
    await api.openWorkspace({ path: MOCK_DEFAULT_WORKSPACE });
    expect((await failure(api.openWorkspace({ path: 'D:\\nuevo', create: true }))).code).toBe('not_empty');
  });

  it('valida la ruta como el servidor y no cambia nada al rechazar', async () => {
    const api = make();
    const cases: [string, string, boolean?][] = [
      ['', 'invalid_path'],
      ['relativa\\carpeta', 'invalid_path'],
      ['C:\\', 'invalid_path'],
      [`${MOCK_DEFAULT_WORKSPACE}\\dentro`, 'nested_workspace', true],
      ['C:\\Users\\mock', 'nested_workspace'],
      ['D:\\no-existe', 'not_a_workspace'],
    ];
    for (const [path, code, create] of cases) {
      const error = await failure(api.openWorkspace({ path, create }));
      expect(error.status, path).toBe(400);
      expect(error.code, path).toBe(code);
    }
    expect((await api.getWorkspace()).path).toBe(MOCK_DEFAULT_WORKSPACE);
  });

  it('con una ejecución en curso es 409 runs_active', async () => {
    const api = make({ otherWorkspaces: ['D:\\otro'] });
    const [first] = await api.listPackages();
    await api.openPackage(first!.id!);
    await api.startRun({ package: first!.id!, source: 'working', input: {} });
    const error = await failure(api.openWorkspace({ path: 'D:\\otro' }));
    expect(error.status).toBe(409);
    expect(error.code).toBe('runs_active');
    expect((await api.getWorkspace()).path).toBe(MOCK_DEFAULT_WORKSPACE);
  });

  it('con cambios sin guardar es 409 unsaved_changes con los paquetes, y con discard abre', async () => {
    const api = make({ otherWorkspaces: ['D:\\otro'] });
    const [first] = await api.listPackages();
    await api.openPackage(first!.id!);
    // El zip cambió por fuera: la siguiente edición llega a la copia de trabajo pero no al zip (409) y queda pendiente.
    api.controls.touchSaved(first!.id!);
    expect((await failure(api.saveConfig(first!.id!, { Providers: {}, Profiles: {}, DefaultProfile: 'x' }))).status).toBe(409);
    const refused = await failure(api.openWorkspace({ path: 'D:\\otro' }));
    expect(refused.status).toBe(409);
    expect(refused.code).toBe('unsaved_changes');
    expect(refused.body.packages?.map((p) => p.id)).toEqual([first!.id!]);
    expect((await api.getWorkspace()).path).toBe(MOCK_DEFAULT_WORKSPACE);
    expect((await api.openWorkspace({ path: 'D:\\otro', discard: true })).path).toBe('D:\\otro');
  });

  it('abrir el mismo workspace no cambia nada ni exige confirmar', async () => {
    const api = make();
    const info = await api.openWorkspace({ path: MOCK_DEFAULT_WORKSPACE.toUpperCase() });
    expect(info.recent).toHaveLength(1);
  });

  it('guarda como mucho 10 recientes', async () => {
    const api = make();
    for (let i = 0; i < 12; i++) await api.openWorkspace({ path: `D:\\ws${i}`, create: true });
    const info = await api.getWorkspace();
    expect(info.recent).toHaveLength(10);
    expect(info.recent[0]!.path).toBe('D:\\ws11');
  });
});
