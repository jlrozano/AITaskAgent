// Estado del panel lateral único (pestaña activa, columna plegada, ancho) y su persistencia en localStorage.
// Puro y tolerante: sin almacenamiento, o con datos corruptos, se usa el valor por defecto.
export type SideTabId = 'steps' | 'inspector';

export const SIDE_TABS: readonly { id: SideTabId; label: string }[] = [
  { id: 'steps', label: 'Pasos' },
  { id: 'inspector', label: 'Inspector' },
];

export interface SidePanelState {
  /** La columna entera plegada a un raíl estrecho. */
  collapsed: boolean;
  /** Pestaña visible: la paleta de tipos o el Inspector (una a la vez). */
  tab: SideTabId;
  /** Ancho de la columna en % del contenedor. */
  width: number;
}

export const DEFAULT_SIDE_PANEL: SidePanelState = { collapsed: false, tab: 'steps', width: 26 };
export const MIN_WIDTH_PERCENT = 10;
export const MAX_WIDTH_PERCENT = 60;

const KEY = 'workflowDesigner.sidePanel.v1';

const isTab = (value: unknown): value is SideTabId => SIDE_TABS.some((t) => t.id === value);

export function loadSidePanel(): SidePanelState {
  try {
    const raw = window.localStorage.getItem(KEY);
    if (!raw) return DEFAULT_SIDE_PANEL;
    const data = JSON.parse(raw) as Partial<Record<keyof SidePanelState, unknown>>;
    const width =
      typeof data.width === 'number' && data.width >= MIN_WIDTH_PERCENT && data.width <= MAX_WIDTH_PERCENT
        ? data.width
        : DEFAULT_SIDE_PANEL.width;
    return {
      collapsed: typeof data.collapsed === 'boolean' ? data.collapsed : DEFAULT_SIDE_PANEL.collapsed,
      // Lo guardado con las secciones plegables (`steps`/`inspector` booleanos) no trae pestaña: se parte de la de por defecto.
      tab: isTab(data.tab) ? data.tab : DEFAULT_SIDE_PANEL.tab,
      width,
    };
  } catch {
    return DEFAULT_SIDE_PANEL;
  }
}

export function saveSidePanel(state: SidePanelState): void {
  try {
    window.localStorage.setItem(KEY, JSON.stringify(state));
  } catch {
    // Modo privado o almacenamiento bloqueado: el panel funciona igual, solo no se recuerda.
  }
}
