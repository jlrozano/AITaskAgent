// Lo que @xyflow/react necesita de jsdom y no trae. Lo importan los tests que montan el lienzo (también App.test);
// no toca el setup global. Idempotente.

// d3-drag lee `event.view.document` en mousedown, y los eventos van sin `view`: los de jsdom lo dejan en null y
// user-event lo fija con una propiedad propia no configurable (`assignProps`). Se completa con `window` en ambos casos.
const flags = globalThis as { __canvasViewPatched?: boolean };
if (!flags.__canvasViewPatched) {
  flags.__canvasViewPatched = true;
  const viewDescriptor = Object.getOwnPropertyDescriptor(UIEvent.prototype, 'view');
  if (viewDescriptor?.get) {
    const get = viewDescriptor.get;
    Object.defineProperty(UIEvent.prototype, 'view', {
      configurable: true,
      get(this: UIEvent) {
        return get.call(this) ?? window;
      },
    });
  }
  const define = Object.defineProperty;
  Object.defineProperty = function defineProperty<T>(target: T, key: PropertyKey, attributes: PropertyDescriptor & ThisType<unknown>): T {
    if (key === 'view' && target instanceof UIEvent && attributes.get) {
      const get = attributes.get;
      return define(target, key, { ...attributes, get: () => get() ?? window });
    }
    return define(target, key, attributes);
  } as typeof Object.defineProperty;
}

// Zoom del viewport al medir nodos (updateNodeInternals).
if (typeof window.DOMMatrixReadOnly === 'undefined') {
  class DOMMatrixReadOnlyStub {
    m22 = 1;
    constructor(transform?: string) {
      const scale = /scale\(([\d.]+)\)/.exec(transform ?? '');
      this.m22 = scale?.[1] ? Number(scale[1]) : 1;
    }
  }
  window.DOMMatrixReadOnly = DOMMatrixReadOnlyStub as unknown as typeof DOMMatrixReadOnly;
  globalThis.DOMMatrixReadOnly = window.DOMMatrixReadOnly;
}

if (typeof globalThis.ResizeObserver === 'undefined') {
  globalThis.ResizeObserver = class {
    observe() {}
    unobserve() {}
    disconnect() {}
  } as unknown as typeof ResizeObserver;
}

export {};
