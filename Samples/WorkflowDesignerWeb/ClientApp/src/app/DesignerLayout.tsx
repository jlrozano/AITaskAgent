// Vista del diseñador: (lienzo / panel inferior) | panel lateral único con pestañas «Pasos» e «Inspector».
// El panel lateral es una columna redimensionable; plegado, queda un raíl estrecho fuera del grupo redimensionable.
import { Group, Panel as ResizablePanel, Separator } from 'react-resizable-panels';
import { DesignerCenter } from './DesignerCenter';
import { SideColumn, SideRail } from './SideColumn';
import { MAX_WIDTH_PERCENT } from './sidePanelState';
import { useSidePanel } from './useSidePanel';

export function DesignerLayout() {
  const { state, selectTab, setCollapsed, reveal, setWidth } = useSidePanel();

  if (state.collapsed) {
    return (
      <div className="designer-shell">
        <Group className="designer" orientation="horizontal">
          <ResizablePanel id="center" className="designer__pane">
            <DesignerCenter />
          </ResizablePanel>
        </Group>
        <SideRail onReveal={reveal} />
      </div>
    );
  }
  return (
    <div className="designer-shell">
      <Group
        className="designer"
        orientation="horizontal"
        // Solo se lee al montar: el ancho recordado. Después manda el usuario arrastrando.
        defaultLayout={{ center: 100 - state.width, side: state.width }}
        onLayoutChanged={(layout) => {
          const side = layout['side'];
          if (typeof side === 'number' && Number.isFinite(side)) setWidth(side);
        }}
      >
        <ResizablePanel id="center" minSize={320} className="designer__pane">
          <DesignerCenter />
        </ResizablePanel>
        <Separator className="resize-handle" aria-label="Redimensionar lienzo y panel lateral" />
        <ResizablePanel id="side" minSize={240} maxSize={`${MAX_WIDTH_PERCENT}`} className="designer__pane">
          <SideColumn state={state} onSelectTab={selectTab} onCollapse={() => setCollapsed(true)} />
        </ResizablePanel>
      </Group>
    </div>
  );
}
