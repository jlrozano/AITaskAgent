// Montaje de pruebas del diseñador con plantillas: proveedores reales, API simulada, un paquete abierto con un documento cargado
// encima, los diálogos de plantillas montados (como en `App`) y, si se pide, el lienzo y la paleta.
import '../features/canvas/test/setupCanvas';
import { render } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { useEffect, useState, type ReactNode } from 'react';
import { createMockApi, type MockApi, type MockApiOptions } from '../api/mock';
import type { StepNodeDto, WorkflowDocumentDto } from '../api/types';
import { AppProviders } from '../app/providers';
import { WorkflowCanvas } from '../features/canvas';
import { Inspector, ParametersForm } from '../features/inspector';
import { StepPalette } from '../features/palette';
import { TemplateDialogs } from '../features/templates';
import { useCatalog, useEnvironment, usePackages, useTemplateUi, useWorkflow, type EnvironmentValue, type PackagesValue, type TemplateUiValue, type WorkflowValue } from '../state';
import { step } from './documents';

/** a, b ; grp{ g1 } ; loop{ l1 } ; par{ branches: [p1] } ; sw{ cases.x: [x1] } (sin default: el catálogo lo declara). Lineal. */
export function templateDocument(): WorkflowDocumentDto {
  const script = (id: string): StepNodeDto => step(id, 'ScriptStep');
  return {
    name: 'plantillas',
    steps: [
      script('a'),
      script('b'),
      step('grp', 'GroupStep', { containers: { steps: [script('g1')] } }),
      step('loop', 'LoopStep', { containers: { steps: [script('l1')] } }),
      step('par', 'ParallelStep', { containers: { branches: [script('p1')] } }),
      step('sw', 'SwitchStep', { properties: { on: 'input.type' }, containers: { cases: { x: [script('x1')] } } }),
    ],
  };
}

export interface Probe {
  workflow: WorkflowValue;
  packages: PackagesValue;
  environment: EnvironmentValue;
  ui: TemplateUiValue;
}

export interface HarnessOptions {
  document?: WorkflowDocumentDto;
  api?: MockApiOptions;
  /** Qué más pintar: el lienzo, la paleta y el inspector. */
  show?: { canvas?: boolean; palette?: boolean; inspector?: boolean };
  children?: ReactNode;
}

function Loader({ document, children }: { document: WorkflowDocumentDto; children: ReactNode }) {
  const { loading } = useCatalog();
  const { actions } = useWorkflow();
  const { open, current } = usePackages();
  const [ready, setReady] = useState(false);
  useEffect(() => {
    void open('classify-and-route');
  }, [open]);
  useEffect(() => {
    if (loading || !current || ready) return;
    actions.load(document, { version: 1, positions: {}, viewport: { x: 0, y: 0, zoom: 1 } }, { fileName: 'test' });
    setReady(true);
  }, [loading, current, ready, actions, document]);
  return ready ? children : null;
}

function ProbeView({ probe }: { probe: Partial<Probe> }) {
  probe.workflow = useWorkflow();
  probe.packages = usePackages();
  probe.environment = useEnvironment();
  probe.ui = useTemplateUi();
  return null;
}

export function renderDesigner({ document = templateDocument(), api: apiOptions, show = {}, children }: HarnessOptions = {}) {
  const probe: Partial<Probe> = {};
  const api: MockApi = createMockApi({ latencyMs: 0, eventDelayMs: 0, ...apiOptions });
  const user = userEvent.setup();
  const utils = render(
    <AppProviders api={api}>
      <Loader document={document}>
        {show.palette && <StepPalette />}
        {show.canvas && <WorkflowCanvas />}
        {show.inspector && <Inspector />}
        {children}
        <TemplateDialogs ParametersForm={ParametersForm} />
        <ProbeView probe={probe} />
      </Loader>
    </AppProviders>,
  );
  return { ...utils, api, user, probe: probe as Probe };
}
