// Estado del panel lateral: pestaña activa, plegado y ancho; se recuerda, y seleccionar un step abre su Inspector.
import { useCallback, useEffect, useRef, useState } from 'react';
import { useWorkflow } from '../state';
import { loadSidePanel, saveSidePanel, type SideTabId, type SidePanelState } from './sidePanelState';

export function useSidePanel() {
  const [state, setState] = useState<SidePanelState>(loadSidePanel);
  const { selection, document } = useWorkflow();

  useEffect(() => saveSidePanel(state), [state]);

  // Seleccionar un step (clic en el lienzo) pasa a la pestaña Inspector (no despliega la columna si el usuario la plegó).
  // Si la selección cambia porque la propia edición añadió un step (soltar o pulsar un tipo de la paleta), la pestaña se queda:
  // el usuario sigue en la paleta para añadir más. Esa edición se reconoce porque el documento cambia a la vez.
  const lastDocument = useRef(document);
  useEffect(() => {
    const edited = lastDocument.current !== document;
    lastDocument.current = document;
    if (selection && !edited) setState((s) => (s.tab === 'inspector' ? s : { ...s, tab: 'inspector' }));
  }, [selection, document]);

  const selectTab = useCallback((tab: SideTabId) => setState((s) => (s.tab === tab ? s : { ...s, tab })), []);
  const setCollapsed = useCallback((collapsed: boolean) => setState((s) => ({ ...s, collapsed })), []);
  /** Desde el raíl: despliega la columna en esa pestaña. */
  const reveal = useCallback((tab: SideTabId) => setState((s) => ({ ...s, collapsed: false, tab })), []);
  const setWidth = useCallback((width: number) => setState((s) => (Math.abs(s.width - width) < 0.5 ? s : { ...s, width })), []);

  return { state, selectTab, setCollapsed, reveal, setWidth };
}
