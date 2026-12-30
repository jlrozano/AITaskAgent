// Carga diferida y OPCIONAL de Mermaid. Va en un punto de entrada aparte (`@jlrozano/aitaskagent-chat/mermaid`) para que un anfitrión sin
// los paquetes no los resuelva nunca: index.ts no lo importa.
//  - `loadMermaidViewer`: el visor del kit sobre react-super-mermaid (zoom, mover, pellizco, búsqueda, pantalla completa, temas,
//    descargas) como renderer de Streamdown para el lenguaje «mermaid». Peers opcionales: react-super-mermaid, mermaid (o el que trae
//    @streamdown/mermaid) y svg-pan-zoom (sin él, el diagrama se ve ajustado pero sin zoom ni mover).
//  - `loadMermaidPlugin`: el bloque Mermaid de Streamdown de antes (sin zoom ni barra), por compatibilidad.
import { createElement } from "react";
import type { CustomRenderer, CustomRendererProps, DiagramPlugin } from "streamdown";
import { MermaidViewer, strictMermaid, type MermaidLike, type MermaidViewerEngine, type PanZoomFactory } from "./MermaidViewer.tsx";

export interface MermaidLoadOptions {
  /** Configuración extra de Mermaid. `securityLevel` se fuerza siempre a "strict" (el diagrama viene de un modelo). */
  config?: Record<string, unknown>;
}

export interface MermaidViewerLoadOptions extends MermaidLoadOptions {
  /** Cómo obtener las piezas (por defecto `importMermaidViewerEngine`). Para pruebas o para un anfitrión que ya las tenga cargadas. */
  loadEngine?: () => Promise<MermaidViewerEngine | null>;
}

/** Importa @streamdown/mermaid y devuelve el plugin con `securityLevel: "strict"`; `null` si el paquete no está instalado. */
export async function loadMermaidPlugin(options: MermaidLoadOptions = {}): Promise<DiagramPlugin | null> {
  try {
    const m = await import("@streamdown/mermaid");
    return m.createMermaidPlugin({ config: { ...options.config, securityLevel: "strict" } }) as unknown as DiagramPlugin;
  } catch {
    return null;
  }
}

/** Mermaid con import diferido: el paquete `mermaid` (peer opcional) o, si falta, la instancia de @streamdown/mermaid. `null` sin ninguno. */
export async function importMermaid(): Promise<MermaidLike | null> {
  try {
    const m = (await import("mermaid")) as unknown as { default?: MermaidLike } & MermaidLike;
    const engine = m.default ?? m;
    if (typeof engine.render === "function" && typeof engine.initialize === "function") return engine;
  } catch {
    /* sin el paquete directo: se prueba el de @streamdown/mermaid */
  }
  try {
    const p = await import("@streamdown/mermaid");
    return p.createMermaidPlugin({ config: { securityLevel: "strict" } }).getMermaid() as unknown as MermaidLike;
  } catch {
    return null;
  }
}

/** svg-pan-zoom con import diferido; `null` si no está instalado. */
async function importSvgPanZoom(): Promise<PanZoomFactory | null> {
  try {
    const m = (await import("svg-pan-zoom")) as unknown as { default?: PanZoomFactory } & PanZoomFactory;
    const f = m.default ?? m;
    return typeof f === "function" ? f : null;
  } catch {
    return null;
  }
}

/**
 * Las piezas del visor, cada una con import diferido: react-super-mermaid, Mermaid (siempre envuelto con `securityLevel: "strict"`)
 * y svg-pan-zoom. `null` si falta react-super-mermaid o Mermaid. Nunca se usa la carga por CDN de la librería.
 */
export async function importMermaidViewerEngine(): Promise<MermaidViewerEngine | null> {
  const [lib, mermaid, svgPanZoom] = await Promise.all([
    import("react-super-mermaid").catch(() => null),
    importMermaid(),
    importSvgPanZoom(),
  ]);
  if (!lib?.MermaidViewer || !mermaid) return null;
  const tools = typeof lib.colorizeDiagram === "function"
    ? { colorizeDiagram: lib.colorizeDiagram, boostLegibility: lib.boostLegibility, renderDiagram: lib.renderDiagram, prepareSvgElement: lib.prepareSvgElement, rasterizeToBlob: lib.rasterizeToBlob, downloadBlob: lib.downloadBlob }
    : undefined;
  return { Viewer: lib.MermaidViewer, mermaid: strictMermaid(mermaid), svgPanZoom, ...(tools ? { tools } : {}) } as MermaidViewerEngine;
}

/** Renderer de Streamdown con el visor del kit sobre unas piezas ya cargadas. Para `MarkdownOptions.plugins.renderers`. */
export function createMermaidRenderer(engine: MermaidViewerEngine, options: MermaidLoadOptions = {}): CustomRenderer {
  const config = options.config;
  function MermaidBlock(props: CustomRendererProps) {
    return createElement(MermaidViewer, { ...props, engine, ...(config ? { config } : {}) });
  }
  return { language: "mermaid", component: MermaidBlock };
}

/**
 * El visor Mermaid del kit como renderer de Streamdown (`markdown={{ plugins: { renderers: [viewer] } }}`); `null` si no están
 * react-super-mermaid y Mermaid. Gana al plugin `mermaid` de Streamdown para los bloques ```mermaid. Opciones del visor (temas,
 * barra, persistencia): `MarkdownOptions.mermaidViewer`.
 */
export async function loadMermaidViewer(options: MermaidViewerLoadOptions = {}): Promise<CustomRenderer | null> {
  const engine = await (options.loadEngine ?? importMermaidViewerEngine)().catch(() => null);
  return engine ? createMermaidRenderer(engine, options) : null;
}

export { MermaidViewer, applyExtraPass, strictMermaid, type MermaidLike, type MermaidPostTools, type MermaidViewerEngine, type MermaidViewerProps, type PanZoomFactory, type PanZoomInstance } from "./MermaidViewer.tsx";
export type { MermaidToolbarOptions, MermaidViewerOptions } from "./mermaidContext.ts";
export { DEFAULT_MERMAID_PATTERN, DEFAULT_MERMAID_THEME, MERMAID_PATTERNS, MERMAID_THEMES, libraryThemeProps, type MermaidPattern, type MermaidThemeName } from "./mermaidThemes.ts";
export { inlineFrameHeight, fitScale } from "./mermaidViewport.ts";
