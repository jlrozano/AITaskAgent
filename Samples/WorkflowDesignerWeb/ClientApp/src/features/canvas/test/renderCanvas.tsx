// Montaje de pruebas del lienzo: proveedores reales, API simulada y un documento cargado en cuanto hay catálogo.
import './setupCanvas';
import { render, renderHook, type RenderHookOptions } from '@testing-library/react';
import { useEffect, useState, type ReactNode } from 'react';
import { createMockApi, type MockApiOptions } from '../../../api/mock';
import type { WorkflowDocumentDto, WorkflowLayoutDto } from '../../../api/types';
import { AppProviders } from '../../../app/providers';
import { useCatalog, usePackages, useRun, useWorkflow, type RunValue, type WorkflowValue } from '../../../state';
import { WorkflowCanvas } from '../WorkflowCanvas';

export interface Probe {
  workflow: WorkflowValue;
  run: RunValue;
}

function Loader({ document, layout, children }: { document: WorkflowDocumentDto; layout: WorkflowLayoutDto; children: ReactNode }) {
  const { loading } = useCatalog();
  const { actions } = useWorkflow();
  const { open, current } = usePackages();
  const [ready, setReady] = useState(false);
  // Ejecutar necesita un paquete abierto: se abre uno del mock y el documento de la prueba se carga encima.
  useEffect(() => {
    void open('classify-and-route');
  }, [open]);
  useEffect(() => {
    if (loading || !current || ready) return;
    actions.load(document, layout, { fileName: 'test' });
    setReady(true);
  }, [loading, current, ready, actions, document, layout]);
  return ready ? children : null;
}

/** Expone el estado actual para las aserciones (se actualiza en cada render). */
function ProbeView({ probe }: { probe: Partial<Probe> }) {
  probe.workflow = useWorkflow();
  probe.run = useRun();
  return null;
}

export interface CanvasFixture {
  document: WorkflowDocumentDto;
  layout?: WorkflowLayoutDto;
  api?: MockApiOptions;
}

const fixedView = (layout?: WorkflowLayoutDto): WorkflowLayoutDto => ({ version: 1, positions: {}, ...layout, viewport: { x: 0, y: 0, zoom: 1 } });

function Providers({ fixture, children }: { fixture: CanvasFixture; children: ReactNode }) {
  const [api] = useState(() => createMockApi({ latencyMs: 0, eventDelayMs: 0, ...fixture.api }));
  return (
    <AppProviders api={api}>
      <Loader document={fixture.document} layout={fixedView(fixture.layout)}>
        {children}
      </Loader>
    </AppProviders>
  );
}

/** Lienzo con vista fija (0, 0, zoom 1): las coordenadas de pantalla coinciden con las del lienzo. */
export function renderCanvas(fixture: CanvasFixture) {
  const probe: Partial<Probe> = {};
  const utils = render(
    <Providers fixture={fixture}>
      <WorkflowCanvas />
      <ProbeView probe={probe} />
    </Providers>,
  );
  return { ...utils, probe: probe as Probe };
}

export function renderInCanvasProviders<T>(hook: () => T, fixture: CanvasFixture, options: Omit<RenderHookOptions<unknown>, 'wrapper'> = {}) {
  return renderHook(hook, { ...options, wrapper: ({ children }) => <Providers fixture={fixture}>{children}</Providers> });
}
