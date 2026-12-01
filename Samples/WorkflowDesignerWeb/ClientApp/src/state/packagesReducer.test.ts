import { describe, expect, it } from 'vitest';
import type { TrustDto } from '../api/types';
import { initialPackagesState, isPackageDirty, isTrusted, packageTitle, packagesReducer, type OpenPackage, type PackagesAction, type PackagesState } from './packagesReducer';

const trust = (trusted: boolean, required = true): TrustDto => ({ trusted, required, hash: 'h1', mcp: [] });
const pkg: OpenPackage = { id: 'a'.repeat(32), name: 'demo', editId: 'edit-1', readOnly: false, trust: trust(true) };
const run = (state: PackagesState, ...actions: PackagesAction[]) => actions.reduce(packagesReducer, state);
const opened = (changed = false) => run(initialPackagesState, { type: 'opened', pkg, changed });

describe('packagesReducer', () => {
  it('carga la lista y recuerda el error', () => {
    expect(initialPackagesState.loading).toBe(true);
    const loaded = run(initialPackagesState, { type: 'listLoaded', list: [{ name: 'a', file: 'a.zip', updatedAt: 't', hasSecrets: false, open: false }] });
    expect(loaded).toMatchObject({ loading: false, error: null });
    expect(loaded.list).toHaveLength(1);
    expect(run(loaded, { type: 'listFailed', error: 'sin red' })).toMatchObject({ loading: false, error: 'sin red' });
  });

  it('abrir fija el paquete y parte de limpio, salvo que la copia ya traiga cambios (recuperada)', () => {
    expect(opened()).toMatchObject({ current: pkg, workingChanged: false, draftsDirty: false, prompt: null });
    expect(opened(true).workingChanged).toBe(true);
  });

  it('abrir otro paquete olvida los borradores y el diálogo pendiente', () => {
    const state = run(opened(true), { type: 'draftsDirty', dirty: true }, { type: 'prompt', prompt: { kind: 'trust' } }, { type: 'opened', pkg: { ...pkg, name: 'otro' }, changed: false });
    expect(state).toMatchObject({ workingChanged: false, draftsDirty: false, prompt: null });
    expect(state.current?.name).toBe('otro');
  });

  it('una escritura en la copia de trabajo y los borradores del panel ensucian; guardar limpia la copia', () => {
    const touched = run(opened(), { type: 'touched' });
    expect(touched.workingChanged).toBe(true);
    expect(run(touched, { type: 'saved' }).workingChanged).toBe(false);
    expect(run(opened(), { type: 'draftsDirty', dirty: true }).draftsDirty).toBe(true);
  });

  it('touched y draftsDirty no crean un estado nuevo si no cambia nada', () => {
    const touched = run(opened(), { type: 'touched' });
    expect(packagesReducer(touched, { type: 'touched' })).toBe(touched);
    const state = opened();
    expect(packagesReducer(state, { type: 'draftsDirty', dirty: false })).toBe(state);
  });

  it('guardar como cambia id y nombre del paquete abierto y deja la copia sin cambios', () => {
    const state = run(opened(true), { type: 'savedAs', id: 'b'.repeat(32), name: 'copia' });
    expect(state.current).toMatchObject({ id: 'b'.repeat(32), name: 'copia', editId: 'edit-1' });
    expect(state.workingChanged).toBe(false);
  });

  it('renombrar conserva los cambios; cerrar vuelve a no tener paquete ni cambios', () => {
    const renamed = run(opened(true), { type: 'renamed', name: 'nuevo' });
    expect(renamed.current?.name).toBe('nuevo');
    expect(renamed.workingChanged).toBe(true);
    expect(run(renamed, { type: 'closed' })).toMatchObject({ current: null, workingChanged: false, draftsDirty: false });
  });

  it('confiar cierra el diálogo de confianza; una configuración nueva sin confiar lo deja abierto con lo vigente', () => {
    const untrusted = { ...opened(), current: { ...pkg, trust: trust(false) } };
    const asked = run(untrusted, { type: 'prompt', prompt: { kind: 'trust' } });
    const stale = run(asked, { type: 'trust', trust: { ...trust(false), hash: 'h2' } });
    expect(stale.prompt).toEqual({ kind: 'trust' });
    expect(stale.current?.trust?.hash).toBe('h2');
    const done = run(asked, { type: 'trust', trust: trust(true) });
    expect(done.current?.trust?.trusted).toBe(true);
    expect(done.prompt).toBeNull();
    const conflict = run(untrusted, { type: 'prompt', prompt: { kind: 'conflict', reason: 'modified' } }, { type: 'trust', trust: trust(true) });
    expect(conflict.prompt).toMatchObject({ kind: 'conflict' });
  });
});

describe('isPackageDirty', () => {
  it('cuenta documento, copia de trabajo y borradores del panel', () => {
    const base = { current: pkg, workingChanged: false, draftsDirty: false };
    expect(isPackageDirty(base, false)).toBe(false);
    expect(isPackageDirty(base, true)).toBe(true);
    expect(isPackageDirty({ ...base, workingChanged: true }, false)).toBe(true);
    expect(isPackageDirty({ ...base, draftsDirty: true }, false)).toBe(true);
  });

  it('sin paquete abierto solo cuenta el documento', () => {
    expect(isPackageDirty({ current: null, workingChanged: true, draftsDirty: true }, false)).toBe(false);
    expect(isPackageDirty({ current: null, workingChanged: false, draftsDirty: false }, true)).toBe(true);
  });
});

describe('isTrusted', () => {
  it('se confía si no hay información, si ya se confió o si no hay nada que confirmar', () => {
    expect(isTrusted({ trust: null })).toBe(true);
    expect(isTrusted({ trust: trust(true) })).toBe(true);
    expect(isTrusted({ trust: trust(false, false) })).toBe(true);
    expect(isTrusted({ trust: trust(false, true) })).toBe(false);
  });
});

describe('packageTitle', () => {
  it('lleva ● solo con cambios y «Sin abrir» sin paquete', () => {
    expect(packageTitle('demo', false)).toBe('demo');
    expect(packageTitle('demo', true)).toBe('demo ●');
    expect(packageTitle(null, true)).toBe('Sin abrir');
  });
});
