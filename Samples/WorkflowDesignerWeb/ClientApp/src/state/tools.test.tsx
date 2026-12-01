// Tools del paquete abierto: un paquete sin confiar no las recibe y lo dice (no una lista vacía silenciosa).
import { act, renderHook, waitFor } from '@testing-library/react';
import type { ReactNode } from 'react';
import { describe, expect, it } from 'vitest';
import { createMockApi } from '../api/mock';
import { AppProviders } from '../app/providers';
import { TOOLS_TRUST_MESSAGE, useCatalog, usePackages, useTools } from '.';

function setup() {
  const api = createMockApi({ latencyMs: 0, eventDelayMs: 0, untrusted: ['approval-flow'] });
  const wrapper = ({ children }: { children: ReactNode }) => <AppProviders api={api}>{children}</AppProviders>;
  return { api, ...renderHook(() => ({ tools: useTools(), files: usePackages(), catalog: useCatalog() }), { wrapper }) };
}

describe('tools del paquete', () => {
  it('sin confiar no hay tools y trustRequired explica por qué; al confiar llegan', async () => {
    const { api, result } = setup();
    await waitFor(() => expect(result.current.catalog.loading).toBe(false));
    await act(() => result.current.files.open('approval-flow'));
    await waitFor(() => expect(result.current.tools.loading).toBe(false));
    expect(result.current.tools).toMatchObject({ tools: [], error: null, trustRequired: true, trustMessage: TOOLS_TRUST_MESSAGE });

    const { id, trust } = result.current.files.current!;
    const confirmed = await api.trustPackage(id, trust!.hash);
    await act(async () => {
      await result.current.files.ensureTrusted({ trust: confirmed });
    });
    await waitFor(() => expect(result.current.tools.trustRequired).toBe(false));
    await waitFor(() => expect(result.current.tools.loading).toBe(false));
    expect(result.current.tools.trustMessage).toBeNull();
    expect(result.current.tools.tools.length).toBeGreaterThan(0);
  });

  it('un paquete de confianza no pide confirmar nada', async () => {
    const { result } = setup();
    await waitFor(() => expect(result.current.catalog.loading).toBe(false));
    await act(() => result.current.files.open('refine-loop'));
    await waitFor(() => expect(result.current.tools.loading).toBe(false));
    expect(result.current.tools).toMatchObject({ trustRequired: false, trustMessage: null, error: null });
  });
});
