// @vitest-environment jsdom
// Visor Mermaid del kit sobre react-super-mermaid (simulada): lo que el kit pone alrededor de la librería.
import { afterEach, beforeAll, describe, expect, it, vi } from "vitest";
import { act, cleanup, fireEvent, render, screen, waitFor } from "@testing-library/react";
import { forwardRef, useEffect, useImperativeHandle, type ReactNode } from "react";
import { MessageList, defaultLabels, type ChatMessage, type MarkdownOptions, type RendererContext } from "../src/index.ts";
import { MermaidViewerContext, type MermaidViewerContextValue } from "../src/mermaidContext.ts";
import { MermaidViewer, createMermaidRenderer, loadMermaidViewer, strictMermaid, type MermaidLike, type MermaidPostTools, type MermaidViewerEngine, type PanZoomInstance } from "../src/mermaid.ts";

beforeAll(() => {
  const g = globalThis as Record<string, unknown>;
  g.ResizeObserver = class {
    observe() {}
    unobserve() {}
    disconnect() {}
  };
  g.IntersectionObserver = class {
    cb: (e: unknown[]) => void;
    constructor(cb: (e: unknown[]) => void) {
      this.cb = cb;
    }
    observe(el: Element) {
      this.cb([{ isIntersecting: true, target: el }]);
    }
    unobserve() {}
    disconnect() {}
    takeRecords() {
      return [];
    }
  };
});
afterEach(() => {
  cleanup();
  localStorage.clear();
});

/** react-super-mermaid simulada: registra sus props, crea la instancia de svg-pan-zoom con la fábrica que le pasa el kit y avisa onRender/onError. */
function fakeEngine(opts: { fail?: string; tools?: MermaidPostTools } = {}) {
  const props: Record<string, unknown>[] = [];
  const handle = { search: vi.fn(() => ({ current: 1, total: 2 })), next: vi.fn(() => ({ current: 2, total: 2 })), prev: vi.fn(() => ({ current: 1, total: 2 })), clearSearch: vi.fn(), downloadSvg: vi.fn(), downloadPng: vi.fn(async () => undefined) };
  type Spy = ReturnType<typeof vi.fn>;
  const instances: (Omit<PanZoomInstance, "fit" | "zoomBy" | "zoom" | "panBy" | "center" | "zoomAtPointBy" | "disableMouseWheelZoom"> & Record<"fit" | "zoomBy" | "zoom" | "panBy" | "center" | "zoomAtPointBy" | "disableMouseWheelZoom", Spy>)[] = [];
  const pzFactory = vi.fn((_svg: SVGSVGElement, _o: Record<string, unknown>) => {
    let zoom = 1;
    const inst = {
      getSizes: vi.fn(() => ({ width: 900, height: 400, realZoom: zoom * 0.5, viewBox: { width: 1600, height: 800 } })),
      getZoom: vi.fn(() => zoom),
      zoom: vi.fn((z: number) => (zoom = z)),
      zoomBy: vi.fn((f: number) => (zoom *= f)),
      zoomAtPointBy: vi.fn((f: number) => (zoom *= f)),
      panBy: vi.fn(),
      resize: vi.fn(),
      fit: vi.fn(),
      center: vi.fn(),
      enableMouseWheelZoom: vi.fn(),
      disableMouseWheelZoom: vi.fn(),
    };
    instances.push(inst as never);
    return inst as unknown as PanZoomInstance;
  });
  const Viewer = forwardRef(function FakeRsm(p: Record<string, unknown>, ref) {
    props.push(p);
    useImperativeHandle(ref, () => handle);
    const { code, onRender, onError, svgPanZoom } = p as { code: string; onRender: (s: unknown) => void; onError: (e: Error) => void; svgPanZoom?: { instance: (svg: unknown, o: unknown) => unknown } };
    useEffect(() => {
      if (opts.fail && code.includes(opts.fail)) {
        onError(new Error("Parse error on line 2"));
        return;
      }
      const svg = document.createElementNS("http://www.w3.org/2000/svg", "svg");
      svgPanZoom?.instance(svg, { onZoom: () => undefined });
      onRender(svg);
    }, [code, p.theme]);
    return <div data-testid="rsm" data-theme={String(p.theme)} />;
  });
  const engine: MermaidViewerEngine = { Viewer, mermaid: { initialize: vi.fn(), render: vi.fn() } as unknown as MermaidLike, svgPanZoom: pzFactory as never, ...(opts.tools ? { tools: opts.tools } : {}) };
  return { engine, props, handle, instances, pzFactory, last: () => props[props.length - 1]! };
}

const wrap = (ctx: MermaidViewerContextValue, children: ReactNode) => <MermaidViewerContext.Provider value={ctx}>{children}</MermaidViewerContext.Provider>;
const FLOW = "flowchart LR\nA-->B";

describe("visor Mermaid: integración con la librería", () => {
  it("monta la librería sin su barra ni su teclado ni su pantalla completa, con strict y sin %% @check", () => {
    const f = fakeEngine();
    render(<MermaidViewer code={FLOW} engine={f.engine} config={{ securityLevel: "loose", flowchart: { curve: "linear" } }} />);
    const p = f.last();
    expect(p.toolbar).toBe(false);
    expect(p.keyboard).toBe(false);
    expect(p.fullscreen).toBe(false);
    expect(p.background).toBe(false);
    expect(p.checksFromSource).toBe(false);
    expect(p.nodeTips).toBe(true);
    expect((p.mermaidConfig as Record<string, unknown>).securityLevel).toBe("strict");
    expect(p.theme).toBe("colorful");
    expect((p.mermaid as { instance: unknown }).instance).toBe(f.engine.mermaid);
    // La rueda en línea es del hilo: svg-pan-zoom se crea sin su zoom de rueda.
    expect(f.instances[0]!.disableMouseWheelZoom).toHaveBeenCalled();
  });

  it("strictMermaid: cada initialize llega con strict y en cola antes de su render", async () => {
    const calls: string[] = [];
    const real = {
      initialize: vi.fn((c: Record<string, unknown>) => calls.push(`init:${c.theme}:${c.securityLevel}`)),
      render: vi.fn(async (id: string) => {
        calls.push(`render:${id}`);
        return { svg: "<svg/>" };
      }),
    };
    const m = strictMermaid(real as unknown as MermaidLike);
    m.initialize({ theme: "dark", securityLevel: "loose" } as never);
    const a = m.render("a", "x");
    m.initialize({ theme: "forest" } as never);
    const b = m.render("b", "y");
    await Promise.all([a, b]);
    expect(calls).toEqual(["init:dark:strict", "render:a", "init:forest:strict", "render:b"]);
  });

  it("streaming: con el bloque incompleto no monta la librería ni da error; al cerrarse la monta", () => {
    const f = fakeEngine({ fail: "-->" });
    const { rerender } = render(<MermaidViewer code={"flowchart LR\nA-->"} isIncomplete engine={f.engine} />);
    expect(screen.getByTestId("mermaid-pending").textContent).toContain(defaultLabels.mermaidRendering);
    expect(f.props).toHaveLength(0);
    expect(screen.queryByTestId("mermaid-error")).toBeNull();
    rerender(<MermaidViewer code={"flowchart LR\nA-->B"} engine={f.engine} />);
    expect(screen.getByTestId("mermaid-error")).toBeTruthy(); // la simulada falla con "-->": el error es el del kit
  });

  it("error de sintaxis: MermaidError del kit con el código fuente", () => {
    const f = fakeEngine({ fail: "MAL" });
    render(<MermaidViewer code={"graph TD\nMAL"} engine={f.engine} />);
    const err = screen.getByTestId("mermaid-error");
    expect(err.textContent).toContain(defaultLabels.mermaidError);
    expect(err.textContent).toContain("Parse error on line 2");
    expect(err.querySelector("pre code")?.textContent).toBe("graph TD\nMAL");
  });

  it("barra: zoom, ajustar, 1:1 y porcentaje sobre la instancia de svg-pan-zoom", async () => {
    const f = fakeEngine();
    render(<MermaidViewer code={FLOW} engine={f.engine} />);
    const pz = f.instances[f.instances.length - 1]!;
    fireEvent.click(screen.getByTestId("mermaid-zoom-in"));
    expect(pz.zoomBy).toHaveBeenCalledWith(1.25);
    fireEvent.click(screen.getByTestId("mermaid-zoom-out"));
    expect(pz.zoomBy).toHaveBeenCalledWith(0.8);
    fireEvent.click(screen.getByTestId("mermaid-actual"));
    expect(pz.zoom).toHaveBeenLastCalledWith(2); // realZoom = zoom/2 → 100 % real = zoom 2
    fireEvent.click(screen.getByTestId("mermaid-fit"));
    expect(pz.fit).toHaveBeenCalled();
    expect(pz.center).toHaveBeenCalled();
    await waitFor(() => expect(screen.getByTestId("mermaid-zoom").textContent).toMatch(/^\d+ %$/));
  });

  it("rueda en línea: sin Ctrl desplaza el hilo (no hace zoom); con Ctrl hace zoom en el punto", () => {
    const f = fakeEngine();
    render(<MermaidViewer code={FLOW} engine={f.engine} />);
    const pz = f.instances[f.instances.length - 1]!;
    const frame = screen.getByTestId("mermaid-frame");
    const plain = new WheelEvent("wheel", { deltaY: 100, bubbles: true, cancelable: true });
    frame.dispatchEvent(plain);
    expect(plain.defaultPrevented).toBe(false);
    expect(pz.zoomAtPointBy).not.toHaveBeenCalled();
    const ctrl = new WheelEvent("wheel", { deltaY: -100, ctrlKey: true, bubbles: true, cancelable: true });
    frame.dispatchEvent(ctrl);
    expect(ctrl.defaultPrevented).toBe(true);
    expect(pz.zoomAtPointBy).toHaveBeenCalled();
  });

  it("teclado con el marco enfocado: flechas mueven, + − 0 1 hacen zoom/ajuste; doble clic ajusta", () => {
    const f = fakeEngine();
    render(<MermaidViewer code={FLOW} engine={f.engine} />);
    const pz = f.instances[f.instances.length - 1]!;
    const frame = screen.getByTestId("mermaid-frame");
    fireEvent.keyDown(frame, { key: "ArrowLeft" });
    expect(pz.panBy).toHaveBeenLastCalledWith({ x: 40, y: 0 });
    fireEvent.keyDown(frame, { key: "ArrowDown", shiftKey: true });
    expect(pz.panBy).toHaveBeenLastCalledWith({ x: 0, y: -160 });
    fireEvent.keyDown(frame, { key: "+" });
    expect(pz.zoomBy).toHaveBeenLastCalledWith(1.25);
    pz.fit.mockClear();
    fireEvent.keyDown(frame, { key: "0" });
    expect(pz.fit).toHaveBeenCalledTimes(1);
    fireEvent.doubleClick(frame);
    expect(pz.fit).toHaveBeenCalledTimes(2);
  });

  it("copiar, ver código, descargas con el nombre del tipo de diagrama y el fondo del tema", async () => {
    const writeText = vi.fn(async () => undefined);
    Object.defineProperty(navigator, "clipboard", { value: { writeText }, configurable: true });
    const f = fakeEngine();
    render(<MermaidViewer code={FLOW} engine={f.engine} />);
    await act(async () => fireEvent.click(screen.getByTestId("mermaid-copy")));
    expect(writeText).toHaveBeenCalledWith(FLOW);
    expect(screen.getByTestId("mermaid-copy").getAttribute("aria-label")).toBe(defaultLabels.copied);
    fireEvent.click(screen.getByTestId("mermaid-source"));
    expect(screen.getByTestId("mermaid-source-code").textContent).toBe(FLOW);
    fireEvent.click(screen.getByTestId("mermaid-download-svg"));
    expect(f.handle.downloadSvg).toHaveBeenCalledWith("flowchart.svg");
    fireEvent.click(screen.getByTestId("mermaid-download-png"));
    expect(f.handle.downloadPng).toHaveBeenCalledWith("flowchart.png", { scale: 2, background: "#ffffff" });
  });

  it("buscar: la caja usa la búsqueda de la librería; Enter siguiente, Esc cierra y limpia", () => {
    const f = fakeEngine();
    render(<MermaidViewer code={FLOW} engine={f.engine} />);
    fireEvent.click(screen.getByTestId("mermaid-search"));
    const input = screen.getByTestId("mermaid-search-input");
    fireEvent.change(input, { target: { value: "B" } });
    expect(f.handle.search).toHaveBeenCalledWith("B");
    expect(screen.getByText("1/2")).toBeTruthy();
    fireEvent.keyDown(input, { key: "Enter" });
    expect(f.handle.next).toHaveBeenCalled();
    fireEvent.keyDown(input, { key: "Escape" });
    expect(f.handle.clearSearch).toHaveBeenCalled();
    expect(screen.queryByTestId("mermaid-search-input")).toBeNull();
  });

  it("barra configurable: false la quita; por botones se ocultan los pedidos", () => {
    const f = fakeEngine();
    const { rerender } = render(wrap({ options: { toolbar: false } }, <MermaidViewer code={FLOW} engine={f.engine} />));
    expect(screen.queryByRole("toolbar")).toBeNull();
    expect(screen.getByTestId("mermaid-frame")).toBeTruthy();
    rerender(wrap({ options: { toolbar: { download: false, fullscreen: false, theme: false } } }, <MermaidViewer code={FLOW} engine={f.engine} />));
    expect(screen.getByRole("toolbar")).toBeTruthy();
    expect(screen.queryByTestId("mermaid-download-svg")).toBeNull();
    expect(screen.queryByTestId("mermaid-fullscreen-open")).toBeNull();
    expect(screen.queryByTestId("mermaid-theme")).toBeNull();
    expect(screen.getByTestId("mermaid-zoom-in")).toBeTruthy();
  });

  it("etiquetas del chat (contexto) en la barra", () => {
    const f = fakeEngine();
    render(wrap({ labels: { ...defaultLabels, mermaidZoomIn: "Zoom in", mermaidThemeColorful: "Colorful" } }, <MermaidViewer code={FLOW} engine={f.engine} />));
    expect(screen.getByTestId("mermaid-zoom-in").getAttribute("aria-label")).toBe("Zoom in");
    expect(screen.getByRole("option", { name: "Colorful" })).toBeTruthy();
  });
});

describe("visor Mermaid: temas", () => {
  it("selector: cambia el tema de la librería, se guarda con persistKey y se comparte entre visores", () => {
    const f = fakeEngine();
    const onThemeChange = vi.fn();
    render(wrap({ options: { persistKey: "k.mmd", onThemeChange } }, <><MermaidViewer code={FLOW} engine={f.engine} /><MermaidViewer code={"graph TD\nX-->Y"} engine={f.engine} /></>));
    const [first] = screen.getAllByTestId("mermaid-theme");
    fireEvent.change(first!, { target: { value: "sketch" } });
    expect(onThemeChange).toHaveBeenCalledWith("sketch");
    expect(localStorage.getItem("k.mmd")).toBe("sketch");
    expect(screen.getAllByTestId("rsm").map((e) => e.dataset.theme)).toEqual(["sketch", "sketch"]);
  });

  it("al montar gana el guardado; el inicial del anfitrión, si cambia, se aplica", () => {
    localStorage.setItem("k2", "forest");
    const f = fakeEngine();
    const { rerender } = render(wrap({ options: { persistKey: "k2", defaultTheme: "neutral" } }, <MermaidViewer code={FLOW} engine={f.engine} />));
    expect(screen.getByTestId("rsm").dataset.theme).toBe("forest");
    rerender(wrap({ options: { persistKey: "k2", defaultTheme: "dark" } }, <MermaidViewer code={FLOW} engine={f.engine} />));
    expect(screen.getByTestId("rsm").dataset.theme).toBe("dark");
    expect(localStorage.getItem("k2")).toBe("dark");
  });

  it("theme fijado por el anfitrión: gana y oculta el selector; themes limita las opciones", () => {
    const f = fakeEngine();
    const { rerender } = render(wrap({ options: { theme: "neutral" } }, <MermaidViewer code={FLOW} engine={f.engine} />));
    expect(screen.getByTestId("rsm").dataset.theme).toBe("neutral");
    expect(screen.queryByTestId("mermaid-theme")).toBeNull();
    rerender(wrap({ options: { themes: ["clean", "dark"] } }, <MermaidViewer code={FLOW} engine={f.engine} />));
    expect(Array.from((screen.getByTestId("mermaid-theme") as HTMLSelectElement).options).map((o) => (o as HTMLOptionElement).value)).toEqual(["clean", "dark"]);
  });

  it("compatibilidad: mermaidTheme del markdown es el inicial; auto pasa el modo oscuro del chat a la librería", () => {
    const f = fakeEngine();
    render(wrap({ mermaidTheme: "auto", dark: true }, <MermaidViewer code={FLOW} engine={f.engine} />));
    expect(f.last().theme).toBe("auto");
    expect(f.last().dark).toBe(true);
  });

  it("clean: tema base de Mermaid con themeVariables y strict", () => {
    const f = fakeEngine();
    render(wrap({ options: { defaultTheme: "clean" } }, <MermaidViewer code={FLOW} engine={f.engine} />));
    const cfg = f.last().mermaidConfig as Record<string, unknown>;
    expect(cfg.theme).toBe("base");
    expect(cfg.securityLevel).toBe("strict");
    expect((cfg.themeVariables as Record<string, unknown>).primaryBorderColor).toBeTruthy();
  });
});

describe("visor Mermaid: tema «Colorido + boceto»", () => {
  const tools = () => ({
    colorizeDiagram: vi.fn(),
    boostLegibility: vi.fn(),
    renderDiagram: vi.fn(async (o: { container: HTMLElement }) => {
      const svg = document.createElementNS("http://www.w3.org/2000/svg", "svg");
      o.container.appendChild(svg);
      return { svg };
    }),
    prepareSvgElement: vi.fn(() => ({ serialized: "<svg/>", width: 10, height: 10 })),
    rasterizeToBlob: vi.fn(async (_prepared: unknown, _opts?: unknown) => new Blob(["png"])),
    downloadBlob: vi.fn(),
  });

  it("la librería dibuja «sketch» con strict y el kit colorea encima en cada render (también en pantalla completa)", () => {
    const t = tools();
    const f = fakeEngine({ tools: t });
    render(wrap({ dark: true, options: { defaultTheme: "colorful-sketch" } }, <MermaidViewer code={FLOW} engine={f.engine} config={{ securityLevel: "loose" }} />));
    expect(f.last().theme).toBe("sketch");
    expect((f.last().mermaidConfig as Record<string, unknown>).securityLevel).toBe("strict");
    expect(t.colorizeDiagram).toHaveBeenCalledTimes(1);
    expect(t.colorizeDiagram.mock.calls[0]![1]).toEqual({ dark: true });
    expect(t.boostLegibility).toHaveBeenCalledTimes(1);
    fireEvent.click(screen.getByTestId("mermaid-fullscreen-open"));
    expect(t.colorizeDiagram).toHaveBeenCalledTimes(2);
  });

  it("los demás temas no llevan pasada extra; sin las utilidades el combinado se queda en «sketch» sin fallar", () => {
    const t = tools();
    const f = fakeEngine({ tools: t });
    render(wrap({ options: { defaultTheme: "colorful" } }, <MermaidViewer code={FLOW} engine={f.engine} />));
    expect(t.colorizeDiagram).not.toHaveBeenCalled();
    cleanup();
    const g = fakeEngine();
    render(wrap({ options: { defaultTheme: "colorful-sketch" } }, <MermaidViewer code={FLOW} engine={g.engine} />));
    expect(g.last().theme).toBe("sketch");
  });

  it("cambiar a «Colorido + boceto» desde el selector conserva la instancia del visor y aplica la pasada", () => {
    const t = tools();
    const f = fakeEngine({ tools: t });
    render(<MermaidViewer code={FLOW} engine={f.engine} />);
    expect(t.colorizeDiagram).not.toHaveBeenCalled();
    const select = screen.getByTestId("mermaid-theme") as HTMLSelectElement;
    expect(Array.from(select.options).map((o) => o.value).slice(0, 2)).toEqual(["colorful", "colorful-sketch"]);
    expect(select.options[1]!.textContent).toBe(defaultLabels.mermaidThemeColorfulSketch);
    fireEvent.change(select, { target: { value: "colorful-sketch" } });
    expect(f.last().theme).toBe("sketch");
    expect(t.colorizeDiagram).toHaveBeenCalledTimes(1);
  });

  it("PNG: se vuelve a dibujar sin etiquetas HTML y con strict, se colorea y se rasteriza; sin utilidades exporta la librería", async () => {
    const t = tools();
    const f = fakeEngine({ tools: t });
    render(wrap({ options: { defaultTheme: "colorful-sketch" } }, <MermaidViewer code={FLOW} engine={f.engine} />));
    t.colorizeDiagram.mockClear();
    await act(async () => fireEvent.click(screen.getByTestId("mermaid-download-png")));
    await waitFor(() => expect(t.downloadBlob).toHaveBeenCalled());
    const o = t.renderDiagram.mock.calls[0]![0] as unknown as { theme: string; code: string; mermaid: { instance: unknown }; mermaidConfig: Record<string, unknown> };
    expect(o.theme).toBe("sketch");
    expect(o.code).toBe(FLOW);
    expect(o.mermaid.instance).toBe(f.engine.mermaid);
    expect(o.mermaidConfig.securityLevel).toBe("strict");
    expect(o.mermaidConfig.htmlLabels).toBe(false);
    expect((o.mermaidConfig.flowchart as Record<string, unknown>).htmlLabels).toBe(false);
    expect(t.colorizeDiagram).toHaveBeenCalledTimes(1);
    expect(t.rasterizeToBlob.mock.calls[0]![1]).toEqual({ scale: 2, background: "#ffffff", dark: false });
    expect(t.downloadBlob.mock.calls[0]![1]).toBe("flowchart.png");
    expect(f.handle.downloadPng).not.toHaveBeenCalled();
    cleanup();
    const g = fakeEngine();
    render(wrap({ options: { defaultTheme: "colorful-sketch" } }, <MermaidViewer code={FLOW} engine={g.engine} />));
    await act(async () => fireEvent.click(screen.getByTestId("mermaid-download-png")));
    await waitFor(() => expect(g.handle.downloadPng).toHaveBeenCalledWith("flowchart.png", { scale: 2, background: "#ffffff" }));
  });
});

describe("visor Mermaid: fondo del marco y opciones del PNG", () => {
  it("«Colorido + boceto» con PNG transparente: su ruta propia rasteriza sin fondo", async () => {
    const t = {
      colorizeDiagram: vi.fn(),
      renderDiagram: vi.fn(async (o: { container: HTMLElement }) => {
        const svg = document.createElementNS("http://www.w3.org/2000/svg", "svg");
        o.container.appendChild(svg);
        return { svg };
      }),
      prepareSvgElement: vi.fn(() => ({ serialized: "<svg/>", width: 10, height: 10 })),
      rasterizeToBlob: vi.fn(async (_p: unknown, _o?: unknown) => new Blob(["png"])),
      downloadBlob: vi.fn(),
    };
    const f = fakeEngine({ tools: t });
    render(wrap({ options: { defaultTheme: "colorful-sketch", exportOptions: { transparent: true } } }, <MermaidViewer code={FLOW} engine={f.engine} />));
    await act(async () => fireEvent.click(screen.getByTestId("mermaid-download-png")));
    await waitFor(() => expect(t.downloadBlob).toHaveBeenCalled());
    expect(t.rasterizeToBlob.mock.calls[0]![1]).toEqual({ scale: 2, transparent: true, dark: false });
  });

  it("sin rejilla por defecto; el selector la cambia, se guarda en <persistKey>.pattern y se comparte", () => {
    const f = fakeEngine();
    const g = fakeEngine();
    render(wrap({ options: { persistKey: "k" } }, <><MermaidViewer code={FLOW} engine={f.engine} /><MermaidViewer code={FLOW} engine={g.engine} /></>));
    expect(f.last().pattern).toBe("none");
    fireEvent.change(screen.getAllByTestId("mermaid-pattern")[0]!, { target: { value: "grid" } });
    expect(f.last().pattern).toBe("grid");
    expect(g.last().pattern).toBe("grid");
    expect(localStorage.getItem("k.pattern")).toBe("grid");
  });

  it("defaultPattern inicial; pattern fijado por el anfitrión gana y oculta el selector; toolbar.pattern=false lo quita", () => {
    const f = fakeEngine();
    render(wrap({ options: { defaultPattern: "dots" } }, <MermaidViewer code={FLOW} engine={f.engine} />));
    expect(f.last().pattern).toBe("dots");
    cleanup();
    const g = fakeEngine();
    render(wrap({ options: { pattern: "grid" } }, <MermaidViewer code={FLOW} engine={g.engine} />));
    expect(g.last().pattern).toBe("grid");
    expect(screen.queryByTestId("mermaid-pattern")).toBeNull();
    cleanup();
    render(wrap({ options: { toolbar: { pattern: false } } }, <MermaidViewer code={FLOW} engine={fakeEngine().engine} />));
    expect(screen.queryByTestId("mermaid-pattern")).toBeNull();
  });

  it("PNG transparente y escala desde el menú (persistido); en oscuro avisa del texto claro", () => {
    const f = fakeEngine();
    render(wrap({ dark: true, options: { persistKey: "k" } }, <MermaidViewer code={FLOW} engine={f.engine} />));
    fireEvent.click(screen.getByTestId("mermaid-png-options"));
    fireEvent.click(screen.getByTestId("mermaid-png-transparent"));
    fireEvent.change(screen.getByTestId("mermaid-png-scale"), { target: { value: "4" } });
    expect(screen.getByTestId("mermaid-png-dark-hint")).toBeTruthy();
    fireEvent.click(screen.getByTestId("mermaid-download-png"));
    expect(f.handle.downloadPng).toHaveBeenCalledWith("flowchart.png", { scale: 4, transparent: true });
    expect(JSON.parse(localStorage.getItem("k.png")!)).toEqual({ transparent: true, scale: 4 });
    fireEvent.keyDown(screen.getByTestId("mermaid-png-menu"), { key: "Escape" });
    expect(screen.queryByTestId("mermaid-png-menu")).toBeNull();
  });

  it("exportOptions del anfitrión: valores iniciales y color de fondo", () => {
    const f = fakeEngine();
    render(wrap({ options: { exportOptions: { scale: 1, background: "#123456" } } }, <MermaidViewer code={FLOW} engine={f.engine} />));
    fireEvent.click(screen.getByTestId("mermaid-download-png"));
    expect(f.handle.downloadPng).toHaveBeenCalledWith("flowchart.png", { scale: 1, background: "#123456" });
    cleanup();
    const g = fakeEngine();
    render(wrap({ options: { exportOptions: { transparent: true } } }, <MermaidViewer code={FLOW} engine={g.engine} />));
    fireEvent.click(screen.getByTestId("mermaid-download-png"));
    expect(g.handle.downloadPng).toHaveBeenCalledWith("flowchart.png", { scale: 2, transparent: true });
  });
});

describe("visor Mermaid: pantalla completa", () => {
  it("abre la modal del kit con los mismos controles y la rueda de svg-pan-zoom; Esc cierra y devuelve el foco", async () => {
    const f = fakeEngine();
    render(<MermaidViewer code={FLOW} engine={f.engine} />);
    const open = screen.getByTestId("mermaid-fullscreen-open");
    open.focus();
    fireEvent.click(open);
    const dialog = screen.getByTestId("mermaid-fullscreen");
    expect(dialog.getAttribute("role")).toBe("dialog");
    expect(dialog.querySelector("[data-testid=mermaid-zoom-in]")).toBeTruthy();
    expect(dialog.querySelector("[data-testid=mermaid-fullscreen-open]")).toBeNull();
    expect(screen.getAllByTestId("rsm")).toHaveLength(2);
    // La instancia de la pantalla completa no desactiva la rueda.
    expect(f.instances[f.instances.length - 1]!.disableMouseWheelZoom).not.toHaveBeenCalled();
    fireEvent.keyDown(document, { key: "Escape" });
    await waitFor(() => expect(screen.queryByTestId("mermaid-fullscreen")).toBeNull());
    expect(document.activeElement).toBe(open);
  });
});

describe("visor Mermaid en el chat (renderer de Streamdown)", () => {
  const ctx = (markdown: MarkdownOptions): RendererContext => ({ labels: defaultLabels, busy: false, applyProposal: vi.fn(), discardProposal: vi.fn(), answerQuestion: vi.fn(), markdown });
  const msg = (text: string, status: ChatMessage["status"] = "done"): ChatMessage => ({ id: "m", role: "assistant", status, parts: [{ type: "text", id: "t", text }] });

  it("un bloque ```mermaid se pinta con el visor (gana al plugin) y recibe las opciones del markdown", async () => {
    const f = fakeEngine();
    const md: MarkdownOptions = { plugins: { renderers: [createMermaidRenderer(f.engine)] }, mermaidViewer: { defaultTheme: "forest" } };
    const { container } = render(<MessageList messages={[msg("Mira:\n\n```mermaid\nflowchart LR\nA-->B\n```\n")]} ctx={ctx(md)} />);
    await waitFor(() => expect(screen.getByTestId("mermaid-viewer")).toBeTruthy());
    expect(String(f.last().code).trim()).toBe("flowchart LR\nA-->B");
    expect(f.last().theme).toBe("forest");
    expect(container.querySelector("[data-streamdown='mermaid-block']")).toBeNull();
  });

  it("streaming: el bloque sin cerrar muestra el hueco; al cerrarse, el visor", async () => {
    const f = fakeEngine();
    const md: MarkdownOptions = { plugins: { renderers: [createMermaidRenderer(f.engine)] } };
    const partial = "texto\n\n```mermaid\nflowchart LR\nA-->";
    const { rerender } = render(<MessageList messages={[msg(partial, "streaming")]} ctx={ctx(md)} />);
    await waitFor(() => expect(screen.getByTestId("mermaid-pending")).toBeTruthy());
    expect(f.props).toHaveLength(0);
    rerender(<MessageList messages={[msg(partial + "B\n```\n")]} ctx={ctx(md)} />);
    await waitFor(() => expect(screen.getByTestId("rsm")).toBeTruthy());
    expect(screen.queryByTestId("mermaid-error")).toBeNull();
  });

  it("loadMermaidViewer: null si no hay piezas; renderer para «mermaid» si las hay", async () => {
    expect(await loadMermaidViewer({ loadEngine: async () => null })).toBeNull();
    const f = fakeEngine();
    const r = await loadMermaidViewer({ loadEngine: async () => f.engine });
    expect(r?.language).toBe("mermaid");
  });
});
