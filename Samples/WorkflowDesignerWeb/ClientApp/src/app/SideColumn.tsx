// Columna lateral única: pestañas «Pasos» (paleta) e «Inspector», una visible a la vez, o un raíl estrecho si se pliega.
// Los dos paneles siguen montados (el Inspector no pierde lo que se estaba editando al ir a la paleta); solo se oculta el inactivo.
import { Inspector } from '../features/inspector';
import { StepPalette } from '../features/palette';
import { Tabs, tabPanelProps } from '../shared/ui/Tabs';
import { SIDE_TABS, type SideTabId, type SidePanelState } from './sidePanelState';

const ID_PREFIX = 'side';

export interface SideColumnProps {
  state: SidePanelState;
  onSelectTab: (id: SideTabId) => void;
  onCollapse: () => void;
}

export function SideColumn({ state, onSelectTab, onCollapse }: SideColumnProps) {
  return (
    <aside className="side" aria-label="Panel lateral">
      <div className="side__bar">
        <Tabs tabs={SIDE_TABS} value={state.tab} onChange={onSelectTab} label="Secciones del panel lateral" idPrefix={ID_PREFIX} />
        <button type="button" className="side__fold" aria-label="Plegar panel lateral" title="Plegar panel lateral" onClick={onCollapse}>
          »
        </button>
      </div>
      <div {...tabPanelProps(ID_PREFIX, 'steps')} hidden={state.tab !== 'steps'} className="side__panel">
        <StepPalette />
      </div>
      <div {...tabPanelProps(ID_PREFIX, 'inspector')} hidden={state.tab !== 'inspector'} className="side__panel">
        <Inspector />
      </div>
    </aside>
  );
}

export interface SideRailProps {
  onReveal: (id: SideTabId) => void;
}

/** Panel plegado: una etiqueta vertical por pestaña, que reabre la columna en ella. */
export function SideRail({ onReveal }: SideRailProps) {
  return (
    <nav className="side-rail" aria-label="Panel lateral plegado">
      {SIDE_TABS.map((tab) => (
        <button key={tab.id} type="button" className="side-rail__tab" aria-label={`Abrir ${tab.label}`} onClick={() => onReveal(tab.id)}>
          {tab.label}
        </button>
      ))}
    </nav>
  );
}
