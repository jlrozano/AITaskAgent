// Centro del diseñador: lienzo y, debajo, el panel inferior (Ejecución | YAML).
import { Suspense, lazy, useState } from 'react';
import { Group, Panel as ResizablePanel, Separator } from 'react-resizable-panels';
import { RunPanel } from '../features/runs';
import { YamlPreview } from '../features/workflows';
import { Tabs, tabPanelProps } from '../shared/ui';

// El lienzo arrastra @xyflow/react (~140 kB): se descarga aparte mientras el resto de la vista ya se pinta.
const WorkflowCanvas = lazy(() => import('../features/canvas').then((m) => ({ default: m.WorkflowCanvas })));

type BottomTab = 'run' | 'yaml';
const BOTTOM_TABS = [
  { id: 'run', label: 'Ejecución' },
  { id: 'yaml', label: 'YAML' },
] as const;

export function DesignerCenter() {
  const [bottom, setBottom] = useState<BottomTab>('run');
  return (
    <Group orientation="vertical">
      <ResizablePanel id="canvas" defaultSize="70" minSize={160} className="designer__pane">
        <Suspense fallback={<p className="app__loading">Cargando lienzo…</p>}>
          <WorkflowCanvas className="designer__canvas" />
        </Suspense>
      </ResizablePanel>
      <Separator className="resize-handle" aria-label="Redimensionar lienzo y panel inferior" />
      <ResizablePanel id="bottom" defaultSize="30" minSize={80} className="designer__pane">
        <section className="designer__bottom" aria-label="Ejecución y YAML">
          <Tabs tabs={BOTTOM_TABS} value={bottom} onChange={setBottom} label="Panel inferior" idPrefix="bottom" />
          <div className="designer__bottom-body" {...tabPanelProps('bottom', bottom)}>
            {bottom === 'run' ? (
              <RunPanel />
            ) : (
              <Suspense fallback={<p className="app__loading">Cargando…</p>}>
                <YamlPreview />
              </Suspense>
            )}
          </div>
        </section>
      </ResizablePanel>
    </Group>
  );
}
