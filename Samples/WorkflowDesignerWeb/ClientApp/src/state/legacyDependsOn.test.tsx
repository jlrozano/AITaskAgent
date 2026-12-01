// YAML heredado con dependsOn: el diseñador ordena por la lista, pero no borra los dependsOn al guardar si no se
// normaliza explícitamente.
import { act, renderHook, waitFor } from '@testing-library/react';
import type { ReactNode } from 'react';
import { describe, expect, it } from 'vitest';
import { createMockApi } from '../api/mock';
import { mockPackageId } from '../api/mockPackages';
import { AppProviders } from '../app/providers';
import { findStep } from '../domain';
import { useCatalog, useWorkflow, usePackages } from '.';

function setup() {
  const api = createMockApi({ latencyMs: 0, eventDelayMs: 0 });
  const wrapper = ({ children }: { children: ReactNode }) => <AppProviders api={api}>{children}</AppProviders>;
  const hook = renderHook(() => ({ workflow: useWorkflow(), files: usePackages(), catalog: useCatalog() }), { wrapper });
  return { api, ...hook };
}

describe('YAML heredado con dependsOn', () => {
  it('se conserva tal cual al guardar sin normalizar, aunque se reordene', async () => {
    const { api, result } = setup();
    await waitFor(() => expect(result.current.catalog.loading).toBe(false));
    await act(() => result.current.files.open('legacy-depends-on'));
    expect(result.current.workflow.legacyDependsOn).toBe(true);
    // Escrito fetch, summarize, audit; el motor ejecuta fetch, audit, summarize.
    expect(result.current.workflow.executionOrder).toEqual(['fetch', 'audit', 'summarize']);

    act(() => result.current.workflow.actions.connect('fetch', 'audit'));
    expect(result.current.workflow.document.steps.map((s) => s.id)).toEqual(['fetch', 'audit', 'summarize']);
    await act(async () => {
      await result.current.files.save();
    });

    const saved = await api.getWorkflow(mockPackageId('legacy-depends-on'));
    expect(saved.document.steps.map((s) => s.id)).toEqual(['fetch', 'audit', 'summarize']);
    expect(findStep(saved.document, 'summarize')!.dependsOn).toEqual(['fetch']);
    expect(saved.yaml).toMatch(/dependsOn: \[fetch\]/);
  });

  it('Normalizar quita los dependsOn y deja de avisar', async () => {
    const { result } = setup();
    await waitFor(() => expect(result.current.catalog.loading).toBe(false));
    await act(() => result.current.files.open('legacy-depends-on'));
    act(() => result.current.workflow.actions.normalizeOrder());
    expect(result.current.workflow.document.steps.map((s) => s.id)).toEqual(['fetch', 'audit', 'summarize']);
    expect(result.current.workflow.legacyDependsOn).toBe(false);
    act(() => result.current.workflow.actions.undo());
    expect(result.current.workflow.legacyDependsOn).toBe(true);
    expect(result.current.workflow.document.steps.map((s) => s.id)).toEqual(['fetch', 'summarize', 'audit']);
  });
});
