// Plugins: tras instalar, el catálogo se vuelve a pedir y el resultado de «Validar» que había a la vista se repite
// (un step antes desconocido deja de dar error); un 202 no cambia nada.
import { act, renderHook, waitFor } from '@testing-library/react';
import type { ReactNode } from 'react';
import { describe, expect, it } from 'vitest';
import { createMockApi } from '../api/mock';
import type { TrustRequestDto, WorkflowDocumentDto } from '../api/types';
import { AppProviders } from '../app/providers';
import { useCatalog, useInstalledSummary, usePackages, usePlugins, useValidation, useWorkflow } from '.';

const DOC: WorkflowDocumentDto = { name: 'con-acme', steps: [{ id: 'echo', type: 'AcmeEcho', properties: {} }] };

function setup() {
  const api = createMockApi({ latencyMs: 0, eventDelayMs: 0 });
  const wrapper = ({ children }: { children: ReactNode }) => <AppProviders api={api}>{children}</AppProviders>;
  return renderHook(() => ({ sp: usePlugins(), catalog: useCatalog(), validation: useValidation(), workflow: useWorkflow(), files: usePackages() }), { wrapper });
}

const unknownTypeErrors = (remote: { message: string }[] | null) => (remote ?? []).filter((e) => /desconocido/.test(e.message));

describe('plugins: estado', () => {
  it('instalar recarga el catálogo y revalida: el step desconocido deja de dar error', async () => {
    const { result } = setup();
    await waitFor(() => expect(result.current.catalog.loading).toBe(false));
    await waitFor(() => expect(result.current.sp.loading).toBe(false));
    await act(() => result.current.files.open('classify-and-route'));
    act(() => result.current.workflow.actions.load(DOC, null, { fileName: 'con-acme' }));
    await act(() => result.current.validation.validate());
    expect(unknownTypeErrors(result.current.validation.remote)).toHaveLength(1);
    expect(result.current.catalog.byTag.AcmeEcho).toBeUndefined();

    // 202: se muestra, no se carga: nada cambia.
    let pending: TrustRequestDto | undefined;
    await act(async () => {
      const first = await result.current.sp.install({ id: 'Acme.Steps', version: '1.2.0' });
      if (first.kind === 'pending') pending = first.pending;
    });
    if (!pending) throw new Error('se esperaba pending');
    const shown = pending;
    expect(result.current.catalog.byTag.AcmeEcho).toBeUndefined();
    expect(unknownTypeErrors(result.current.validation.remote)).toHaveLength(1);

    await act(async () => {
      await result.current.sp.install({ id: 'Acme.Steps', version: '1.2.0', approvedSha512: shown.sha512, approvedClosure: shown.closure });
    });
    await waitFor(() => expect(result.current.catalog.byTag.AcmeEcho).toBeDefined());
    expect(result.current.catalog.byTag.AcmeEcho!.plugin).toEqual({ id: 'Acme.Steps', version: '1.2.0', origin: 'nuget' });
    await waitFor(() => expect(result.current.validation.remote).not.toBeNull());
    await waitFor(() => expect(unknownTypeErrors(result.current.validation.remote)).toEqual([]));
    expect(result.current.sp.list!.plugins).toHaveLength(1);
  });

  it('quitar vuelve a pedir la lista', async () => {
    const api = createMockApi({ latencyMs: 0, eventDelayMs: 0, plugins: { installed: ['Plain.Steps'] } });
    const wrapper = ({ children }: { children: ReactNode }) => <AppProviders api={api}>{children}</AppProviders>;
    const { result } = renderHook(() => usePlugins(), { wrapper });
    await waitFor(() => expect(result.current.list?.plugins).toHaveLength(1));
    await act(async () => {
      await result.current.remove('Plain.Steps');
    });
    // Cargado y quitado: sigue en la lista como «Reinicio necesario» hasta reiniciar.
    await waitFor(() => expect(result.current.list?.plugins[0]).toMatchObject({ id: 'Plain.Steps', state: 'restart-required', error: { code: 'removed' } }));
    expect(result.current.list?.restartRequired).toBe(true);
  });

  it('«Buscar de nuevo» descubre carpetas y recarga el catálogo; subir un .nupkg solo refresca el repositorio', async () => {
    const api = createMockApi({ latencyMs: 0, eventDelayMs: 0 });
    const wrapper = ({ children }: { children: ReactNode }) => <AppProviders api={api}>{children}</AppProviders>;
    const { result } = renderHook(() => ({ plugins: usePlugins(), summary: useInstalledSummary() }), { wrapper });
    await waitFor(() => expect(result.current.plugins.loading).toBe(false));
    await waitFor(() => expect(result.current.plugins.repository).not.toBeNull());
    expect(result.current.summary).toEqual({ plugins: 0, attention: 0 });

    await act(async () => {
      await result.current.plugins.addFile(new File([new Uint8Array(10)], 'Plain.Steps.1.0.0.nupkg'));
    });
    await waitFor(() => expect(result.current.plugins.repository?.packages).toHaveLength(1));
    expect(result.current.plugins.list?.plugins).toEqual([]);

    await act(async () => {
      await result.current.plugins.rescan();
    });
    await waitFor(() => expect(result.current.plugins.list?.plugins).toHaveLength(2));
    // Una carpeta pendiente de confianza y otra con error: las dos piden atención.
    expect(result.current.summary).toEqual({ plugins: 2, attention: 2 });

    await act(async () => {
      await result.current.plugins.removeFromRepository('Plain.Steps', '1.0.0');
    });
    await waitFor(() => expect(result.current.plugins.repository?.packages).toHaveLength(0));
  });
});
