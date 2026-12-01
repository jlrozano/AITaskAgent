import { beforeEach, describe, expect, it, vi } from 'vitest';
import { DEFAULT_SIDE_PANEL, loadSidePanel, saveSidePanel } from './sidePanelState';

beforeEach(() => window.localStorage.clear());

describe('sidePanelState', () => {
  it('sin nada guardado devuelve el valor por defecto', () => {
    expect(loadSidePanel()).toEqual(DEFAULT_SIDE_PANEL);
  });

  it('guarda y recupera', () => {
    saveSidePanel({ collapsed: true, tab: 'inspector', width: 33 });
    expect(loadSidePanel()).toEqual({ collapsed: true, tab: 'inspector', width: 33 });
  });

  it('ignora datos corruptos o fuera de rango', () => {
    window.localStorage.setItem('workflowDesigner.sidePanel.v1', '{ no json');
    expect(loadSidePanel()).toEqual(DEFAULT_SIDE_PANEL);
    window.localStorage.setItem('workflowDesigner.sidePanel.v1', JSON.stringify({ collapsed: 'sí', tab: 'otra', width: 900 }));
    expect(loadSidePanel()).toEqual(DEFAULT_SIDE_PANEL);
    window.localStorage.setItem('workflowDesigner.sidePanel.v1', JSON.stringify({ collapsed: true, tab: 'inspector', width: 900 }));
    expect(loadSidePanel()).toEqual({ ...DEFAULT_SIDE_PANEL, collapsed: true, tab: 'inspector' });
  });

  it('lo guardado con las secciones plegables (sin pestaña) conserva plegado y ancho y usa la pestaña por defecto', () => {
    window.localStorage.setItem('workflowDesigner.sidePanel.v1', JSON.stringify({ collapsed: true, steps: false, inspector: true, width: 30 }));
    expect(loadSidePanel()).toEqual({ ...DEFAULT_SIDE_PANEL, collapsed: true, width: 30 });
  });

  it('funciona sin almacenamiento', () => {
    const get = vi.spyOn(Storage.prototype, 'getItem').mockImplementation(() => {
      throw new Error('bloqueado');
    });
    const set = vi.spyOn(Storage.prototype, 'setItem').mockImplementation(() => {
      throw new Error('bloqueado');
    });
    expect(loadSidePanel()).toEqual(DEFAULT_SIDE_PANEL);
    expect(() => saveSidePanel(DEFAULT_SIDE_PANEL)).not.toThrow();
    get.mockRestore();
    set.mockRestore();
  });
});
