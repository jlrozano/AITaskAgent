// Visor Mermaid del kit sobre react-super-mermaid (temas «colorful» y «sketch», svg-pan-zoom con pellizco, búsqueda, tooltips,
// exportación SVG/PNG). La librería se usa SIN su barra (`toolbar={false}`: sus textos están en chino y no se traducen) y el kit
// pone alrededor lo que no trae o no encaja en el chat:
//  - el marco en línea con el alto justo para ver el diagrama ENTERO al cargar (la librería pide un padre con alto y no se reajusta);
//  - la barra en español (labels.ts) que maneja la librería por su ref y por la instancia de svg-pan-zoom;
//  - la rueda: en línea SIN modificador desplaza el hilo (regla del kit) y Ctrl/Cmd + rueda hace zoom; a pantalla completa, la rueda sola;
//  - pantalla completa en la modal accesible del kit (no la de la librería), con los mismos controles;
//  - copiar / ver el código, selector de tema persistente (+ «clean» con los colores --atc-*) y «auto» según el modo del chat;
//  - `securityLevel: "strict"` siempre (la librería usa "loose" por defecto), errores con MermaidError y streaming sin parpadeo.
import { useCallback, useContext, useEffect, useId, useLayoutEffect, useMemo, useRef, useState, type ComponentType, type KeyboardEvent as ReactKeyboardEvent, type Ref } from "react";
import { defaultLabels, type Labels } from "./labels.ts";
import { MermaidError } from "./markdown.tsx";
import { MermaidViewerContext, type MermaidToolbarOptions, type MermaidViewerOptions } from "./mermaidContext.ts";
import { paintRoughNodes } from "./mermaidColorSketch.ts";
import { DEFAULT_MERMAID_PATTERN, DEFAULT_MERMAID_THEME, MERMAID_PATTERNS, isMermaidPattern, MERMAID_THEMES, cleanPalette, diagramKind, isMermaidTheme, libraryThemeProps, themeBackground, type LibraryThemeProps, type MermaidPattern, type MermaidThemeName } from "./mermaidThemes.ts";
import { inlineFrameHeight, fitScale, realPercent, wheelFactor, type Size } from "./mermaidViewport.ts";
import { Modal } from "./renderers/Modal.tsx";

/** Lo mínimo de Mermaid que usa la librería (el módulo `mermaid` o la instancia de @streamdown/mermaid lo cumplen). */
export interface MermaidLike {
  initialize: (config: never) => void;
  render: (id: string, source: string) => Promise<{ svg: string }>;
}

/** Instancia de svg-pan-zoom (lo que usa el kit). */
export interface PanZoomInstance {
  getSizes(): { width: number; height: number; realZoom: number; viewBox: { width: number; height: number } };
  getZoom(): number;
  zoom(scale: number): void;
  zoomBy(factor: number): void;
  zoomAtPointBy(factor: number, point: { x: number; y: number }): void;
  panBy(delta: { x: number; y: number }): void;
  resize(): void;
  fit(): void;
  center(): void;
  enableMouseWheelZoom(): void;
  disableMouseWheelZoom(): void;
}
export type PanZoomFactory = (svg: SVGSVGElement, options: Record<string, unknown>) => PanZoomInstance;

/** Lo que el kit usa del `ref` del MermaidViewer de react-super-mermaid. */
interface RsmHandle {
  search: (term: string) => { current: number; total: number };
  next: () => { current: number; total: number };
  prev: () => { current: number; total: number };
  clearSearch: () => void;
  downloadSvg: (filename?: string) => void;
  downloadPng: (filename?: string, opts?: { scale?: number; background?: string; transparent?: boolean }) => Promise<void>;
}

/** Lo que carga `loadMermaidViewer`: el componente de la librería, Mermaid (con strict forzado) y svg-pan-zoom (o null). */
export interface MermaidViewerEngine {
  // eslint-disable-next-line @typescript-eslint/no-explicit-any
  Viewer: ComponentType<any>;
  mermaid: MermaidLike;
  svgPanZoom: PanZoomFactory | null;
  /**
   * Utilidades de la librería para los temas que combinan dos postprocesos («colorful-sketch»). Opcional: sin ellas ese tema se ve
   * como «sketch». `importMermaidViewerEngine` las rellena.
   */
  tools?: MermaidPostTools;
}

/** Funciones de react-super-mermaid que usa el kit para la pasada extra y su exportación PNG (mismos nombres que en la librería). */
export interface MermaidPostTools {
  colorizeDiagram: (root: ParentNode, opts?: { dark?: boolean }) => void;
  boostLegibility?: (svg: SVGSVGElement) => void;
  // eslint-disable-next-line @typescript-eslint/no-explicit-any
  renderDiagram?: (opts: any) => Promise<{ svg: SVGSVGElement }>;
  // eslint-disable-next-line @typescript-eslint/no-explicit-any
  prepareSvgElement?: (svg: SVGSVGElement) => any;
  // eslint-disable-next-line @typescript-eslint/no-explicit-any
  rasterizeToBlob?: (prepared: any, opts?: { scale?: number; background?: string; dark?: boolean }) => Promise<Blob>;
  downloadBlob?: (blob: Blob, filename: string) => void;
}

/** Aplica la pasada extra del tema (`LibraryThemeProps.extra`) sobre un SVG ya postprocesado por la librería. */
export function applyExtraPass(tools: MermaidPostTools | undefined, svg: SVGSVGElement, extra: LibraryThemeProps["extra"], dark: boolean): boolean {
  if (!extra || !tools?.colorizeDiagram || typeof svg?.querySelectorAll !== "function") return false;
  tools.colorizeDiagram(svg, { dark });
  paintRoughNodes(svg, { dark });
  tools.boostLegibility?.(svg);
  return true;
}

/**
 * PNG de un tema con pasada extra: la exportación PNG de la librería vuelve a dibujar el diagrama sin etiquetas HTML (para no
 * «manchar» el canvas) y solo aplica el postproceso de SU tema, así que perdería la pasada del kit. Aquí se repite ese mismo
 * camino (render sin htmlLabels, strict) añadiendo la pasada. `false` si faltan utilidades: entonces exporta la librería.
 */
async function exportExtraPng(engine: MermaidViewerEngine, code: string, lib: LibraryThemeProps, dark: boolean, raster: PngRaster, filename: string, fontUrl?: string): Promise<boolean> {
  const t = engine.tools;
  if (!lib.extra || !t?.renderDiagram || !t.prepareSvgElement || !t.rasterizeToBlob || !t.downloadBlob || typeof document === "undefined") return false;
  const holder = document.createElement("div");
  holder.style.cssText = "position:absolute;left:-99999px;top:0;visibility:hidden;";
  document.body.appendChild(holder);
  try {
    const flowchart = { ...(lib.mermaidConfig.flowchart as object | undefined), htmlLabels: false };
    const { svg } = await t.renderDiagram({
      code,
      container: holder,
      theme: lib.theme,
      dark,
      mermaid: { instance: engine.mermaid },
      mermaidConfig: { ...lib.mermaidConfig, htmlLabels: false, flowchart, securityLevel: "strict" },
      injectStyles: false,
      ...(fontUrl ? { fontUrl } : {}),
    });
    applyExtraPass(t, svg, lib.extra, dark);
    t.downloadBlob(await t.rasterizeToBlob(t.prepareSvgElement(svg), { ...raster, dark }), filename);
    return true;
  } finally {
    holder.remove();
  }
}

export interface MermaidViewerProps {
  /** Código fuente del diagrama. */
  code: string;
  /** El bloque aún no se ha cerrado (streaming): no se dibuja ni se dan errores hasta que se cierre. */
  isIncomplete?: boolean;
  language?: string;
  meta?: string;
  engine: MermaidViewerEngine;
  /** Configuración extra de Mermaid; `securityLevel` se fuerza a "strict". */
  config?: Record<string, unknown>;
}

// --- Mermaid con strict forzado y en cola: `initialize` es global y dos diagramas con temas distintos se pisarían. ---
let queue: Promise<unknown> = Promise.resolve();

/**
 * Envuelve Mermaid para la librería: cada `initialize` se guarda con `securityLevel: "strict"` y se aplica justo antes de su
 * `render`, en una cola (la librería llama a initialize y a render seguidos, sin esperas entre medias).
 */
export function strictMermaid(m: MermaidLike): MermaidLike {
  let pending: Record<string, unknown> = { securityLevel: "strict" };
  return {
    initialize: (config: never) => {
      pending = { ...(config as Record<string, unknown>), securityLevel: "strict" };
    },
    render: (id: string, source: string) => {
      const cfg = pending;
      const run = queue.then(() => {
        m.initialize(cfg as never);
        return m.render(id, source);
      });
      queue = run.catch(() => undefined);
      return run;
    },
  };
}

// --- Tema elegido: inicial, guardado (persistKey) y compartido entre visores con la misma clave. ---
const THEME_EVENT = "atc-mermaid-theme";

function readPersisted(key: string | undefined): MermaidThemeName | undefined {
  if (!key || typeof localStorage === "undefined") return undefined;
  try {
    const v = localStorage.getItem(key);
    return isMermaidTheme(v) ? v : undefined;
  } catch {
    return undefined;
  }
}

function persist(key: string | undefined, theme: MermaidThemeName) {
  if (!key || typeof window === "undefined") return;
  try {
    localStorage.setItem(key, theme);
  } catch {
    /* almacenamiento no disponible: solo en memoria */
  }
  window.dispatchEvent(new CustomEvent(THEME_EVENT, { detail: { key, theme } }));
}

/** Tema actual: fijado (`theme`) > guardado > `defaultTheme` > `mermaidTheme` > "colorful". Si el anfitrión cambia el inicial, se aplica. */
export function useThemeChoice(opts: MermaidViewerOptions, fallback: MermaidThemeName | undefined): [MermaidThemeName, (t: MermaidThemeName) => void] {
  const offered = opts.themes?.length ? opts.themes : MERMAID_THEMES;
  const def = opts.defaultTheme ?? fallback ?? DEFAULT_MERMAID_THEME;
  const [theme, setTheme] = useState<MermaidThemeName>(() => {
    const saved = readPersisted(opts.persistKey);
    return saved && offered.includes(saved) ? saved : def;
  });
  const lastDefault = useRef(def);
  useEffect(() => {
    if (lastDefault.current === def) return;
    lastDefault.current = def;
    setTheme(def);
    persist(opts.persistKey, def);
  }, [def, opts.persistKey]);
  useEffect(() => {
    const key = opts.persistKey;
    if (!key || typeof window === "undefined") return undefined;
    const on = (e: Event) => {
      const d = (e as CustomEvent<{ key: string; theme: MermaidThemeName }>).detail;
      if (d?.key === key && isMermaidTheme(d.theme)) setTheme(d.theme);
    };
    window.addEventListener(THEME_EVENT, on);
    return () => window.removeEventListener(THEME_EVENT, on);
  }, [opts.persistKey]);
  const onChange = opts.onThemeChange;
  const choose = useCallback(
    (t: MermaidThemeName) => {
      setTheme(t);
      persist(opts.persistKey, t);
      onChange?.(t);
    },
    [opts.persistKey, onChange],
  );
  return [opts.theme ?? theme, choose];
}

// --- Fondo elegido (liso / puntos / cuadrícula): igual que el tema, en `<persistKey>.pattern`. ---
const PATTERN_EVENT = "atc-mermaid-pattern";

/** Fondo actual: fijado (`pattern`) > guardado > `defaultPattern` > "none". */
export function usePatternChoice(opts: MermaidViewerOptions): [MermaidPattern, (p: MermaidPattern) => void] {
  const key = opts.persistKey ? `${opts.persistKey}.pattern` : undefined;
  const def = opts.defaultPattern ?? DEFAULT_MERMAID_PATTERN;
  const [pattern, setPattern] = useState<MermaidPattern>(() => {
    if (!key || typeof localStorage === "undefined") return def;
    try {
      const v = localStorage.getItem(key);
      return isMermaidPattern(v) ? v : def;
    } catch {
      return def;
    }
  });
  const lastDefault = useRef(def);
  useEffect(() => {
    if (lastDefault.current === def) return;
    lastDefault.current = def;
    setPattern(def);
  }, [def]);
  useEffect(() => {
    if (!key || typeof window === "undefined") return undefined;
    const on = (e: Event) => {
      const d = (e as CustomEvent<{ key: string; pattern: MermaidPattern }>).detail;
      if (d?.key === key && isMermaidPattern(d.pattern)) setPattern(d.pattern);
    };
    window.addEventListener(PATTERN_EVENT, on);
    return () => window.removeEventListener(PATTERN_EVENT, on);
  }, [key]);
  const onChange = opts.onPatternChange;
  const choose = useCallback(
    (p: MermaidPattern) => {
      setPattern(p);
      if (key && typeof window !== "undefined") {
        try {
          localStorage.setItem(key, p);
        } catch {
          /* solo en memoria */
        }
        window.dispatchEvent(new CustomEvent(PATTERN_EVENT, { detail: { key, pattern: p } }));
      }
      onChange?.(p);
    },
    [key, onChange],
  );
  return [opts.pattern ?? pattern, choose];
}

// --- Opciones del PNG (fondo transparente, escala): `exportOptions` del anfitrión y lo elegido, en `<persistKey>.png`. ---
export interface PngChoice {
  transparent: boolean;
  scale: 1 | 2 | 4;
}
export type PngRaster = { scale: 1 | 2 | 4; transparent: true } | { scale: 1 | 2 | 4; background: string };
const PNG_EVENT = "atc-mermaid-png";
const PNG_SCALES: readonly (1 | 2 | 4)[] = [1, 2, 4];
const isScale = (v: unknown): v is 1 | 2 | 4 => v === 1 || v === 2 || v === 4;

/** Lo que se pasa al rasterizado: transparente (sin relleno) o con el fondo del tema / del anfitrión. */
export function pngRaster(c: PngChoice, background: string): PngRaster {
  return c.transparent ? { scale: c.scale, transparent: true } : { scale: c.scale, background };
}

/** PNG: guardado > `exportOptions` > fondo opaco a 2x. */
export function usePngChoice(opts: MermaidViewerOptions): [PngChoice, (c: PngChoice) => void] {
  const key = opts.persistKey ? `${opts.persistKey}.png` : undefined;
  const e = opts.exportOptions;
  const def: PngChoice = { transparent: e?.transparent ?? false, scale: isScale(e?.scale) ? e.scale : 2 };
  const [choice, setChoice] = useState<PngChoice>(() => {
    if (!key || typeof localStorage === "undefined") return def;
    try {
      const v = JSON.parse(localStorage.getItem(key) ?? "null") as Partial<PngChoice> | null;
      return v && typeof v.transparent === "boolean" && isScale(v.scale) ? { transparent: v.transparent, scale: v.scale } : def;
    } catch {
      return def;
    }
  });
  // Si el anfitrión cambia `exportOptions`, se aplica (como `defaultTheme`).
  const defKey = `${def.transparent}|${def.scale}`;
  const lastDefault = useRef(defKey);
  useEffect(() => {
    if (lastDefault.current === defKey) return;
    lastDefault.current = defKey;
    setChoice({ transparent: def.transparent, scale: def.scale });
  }, [defKey, def.transparent, def.scale]);
  useEffect(() => {
    if (!key || typeof window === "undefined") return undefined;
    const on = (ev: Event) => {
      const d = (ev as CustomEvent<{ key: string; choice: PngChoice }>).detail;
      if (d?.key === key) setChoice(d.choice);
    };
    window.addEventListener(PNG_EVENT, on);
    return () => window.removeEventListener(PNG_EVENT, on);
  }, [key]);
  const choose = useCallback(
    (c: PngChoice) => {
      setChoice(c);
      if (!key || typeof window === "undefined") return;
      try {
        localStorage.setItem(key, JSON.stringify(c));
      } catch {
        /* solo en memoria */
      }
      window.dispatchEvent(new CustomEvent(PNG_EVENT, { detail: { key, choice: c } }));
    },
    [key],
  );
  return [choice, choose];
}

const PATTERN_LABEL: Record<MermaidPattern, keyof Labels> = { none: "mermaidPatternNone", dots: "mermaidPatternDots", grid: "mermaidPatternGrid" };

const THEME_LABEL: Record<MermaidThemeName, keyof Labels> = {
  auto: "mermaidThemeAuto",
  colorful: "mermaidThemeColorful",
  "colorful-sketch": "mermaidThemeColorfulSketch",
  sketch: "mermaidThemeSketch",
  clean: "mermaidThemeClean",
  default: "mermaidThemeDefault",
  neutral: "mermaidThemeNeutral",
  forest: "mermaidThemeForest",
  dark: "mermaidThemeDark",
  base: "mermaidThemeBase",
};

export function toolbarFlags(t: MermaidViewerOptions["toolbar"]): Required<MermaidToolbarOptions> | null {
  if (t === false) return null;
  const o = typeof t === "object" ? t : {};
  return { zoom: o.zoom ?? true, theme: o.theme ?? true, pattern: o.pattern ?? true, search: o.search ?? true, source: o.source ?? true, copy: o.copy ?? true, download: o.download ?? true, fullscreen: o.fullscreen ?? true };
}

/** Visor completo de un bloque ```mermaid. */
export function MermaidViewer({ code, isIncomplete = false, engine, config }: MermaidViewerProps) {
  const ctx = useContext(MermaidViewerContext);
  const labels = ctx.labels ?? defaultLabels;
  const opts = ctx.options ?? {};
  const dark = !!ctx.dark;
  const [theme, chooseTheme] = useThemeChoice(opts, ctx.mermaidTheme);
  const [pattern, choosePattern] = usePatternChoice(opts);
  const [png, choosePng] = usePngChoice(opts);
  const root = useRef<HTMLDivElement>(null);
  // El error se refiere a un código y a un intento concretos: al cambiar el código (o al reintentar) deja de valer.
  const [failure, setFailure] = useState<{ code: string; attempt: number; message: string } | null>(null);
  const [attempt, setAttempt] = useState(0);
  const [full, setFull] = useState(false);
  // Variables CSS del anfitrión (tema «clean» y fuente), leídas tras montar.
  const [css, setCss] = useState<{ palette: ReturnType<typeof cleanPalette>; font?: string } | null>(null);
  useLayoutEffect(() => {
    const cs = root.current && typeof getComputedStyle === "function" ? getComputedStyle(root.current) : null;
    const read = (n: string) => cs?.getPropertyValue(n) || undefined;
    const font = (read("--atc-mermaid-font") ?? read("--atc-font"))?.trim();
    const palette = cleanPalette(dark, read);
    setCss((prev) => (prev && JSON.stringify(prev) === JSON.stringify({ palette, font }) ? prev : { palette, ...(font ? { font } : {}) }));
  }, [dark, theme]);
  const lib = useMemo(() => libraryThemeProps(theme, dark, config, { ...(css?.palette ? { palette: css.palette } : {}), ...(css?.font ? { font: css.font } : {}) }), [theme, dark, config, css]);
  const background = themeBackground(theme, dark, css?.palette);

  const error = failure && failure.code === code && failure.attempt === attempt ? failure.message : null;
  if (error && !isIncomplete) return <MermaidError chart={code} error={error} retry={() => setAttempt((n) => n + 1)} label={labels.mermaidError} />;

  const flags = toolbarFlags(opts.toolbar);
  const offered = (opts.themes?.length ? opts.themes : MERMAID_THEMES).filter((t, i, a) => a.indexOf(t) === i);
  const themeSelect = flags?.theme && !opts.theme && offered.length > 1 ? { value: theme, options: offered, onChange: chooseTheme } : undefined;
  const patternSelect = flags?.pattern && !opts.pattern ? { value: pattern, onChange: choosePattern } : undefined;
  const kind = diagramKind(code);
  const panel = (expanded: boolean) => (
    <MermaidPanel
      key={attempt}
      engine={engine}
      code={code}
      kind={kind}
      lib={lib}
      dark={dark}
      background={background}
      labels={labels}
      flags={flags}
      options={opts}
      expanded={expanded}
      themeSelect={themeSelect}
      pattern={pattern}
      patternSelect={patternSelect}
      png={png}
      onPngChange={choosePng}
      onError={(message: string) => setFailure({ code, attempt, message })}
      {...(!expanded && flags?.fullscreen ? { onFullscreen: () => setFull(true) } : {})}
    />
  );

  return (
    <div ref={root} className="atc-mmd" data-mmd-theme={theme} data-testid="mermaid-viewer">
      {isIncomplete || !code.trim() ? (
        <div className="atc-mmd-pending" role="status" data-testid="mermaid-pending">
          <span className="atc-mmd-spinner" aria-hidden="true" />
          {labels.mermaidRendering}
        </div>
      ) : (
        panel(false)
      )}
      {full && !isIncomplete && (
        <Modal title={labels.mermaidDiagram} closeLabel={labels.close} onClose={() => setFull(false)} className="atc-mmd-modal" testIds={{ dialog: "mermaid-fullscreen", backdrop: "mermaid-fullscreen-backdrop", close: "mermaid-fullscreen-close" }}>
          {panel(true)}
        </Modal>
      )}
    </div>
  );
}

interface PanelProps {
  engine: MermaidViewerEngine;
  code: string;
  kind: string;
  lib: ReturnType<typeof libraryThemeProps>;
  dark: boolean;
  background: string;
  labels: Labels;
  flags: Required<MermaidToolbarOptions> | null;
  options: MermaidViewerOptions;
  expanded: boolean;
  themeSelect: { value: MermaidThemeName; options: MermaidThemeName[]; onChange: (t: MermaidThemeName) => void } | undefined;
  pattern: MermaidPattern;
  png: PngChoice;
  onPngChange: (c: PngChoice) => void;
  patternSelect: { value: MermaidPattern; onChange: (p: MermaidPattern) => void } | undefined;
  onError: (message: string) => void;
  onFullscreen?: () => void;
}

const sameSize = (a: Size, b: Size) => Math.abs(a.width - b.width) < 0.5 && Math.abs(a.height - b.height) < 0.5;

function defaultMaxHeight(): number {
  const vh = typeof window !== "undefined" && window.innerHeight > 0 ? window.innerHeight : 800;
  return Math.max(200, Math.min(560, Math.round(vh * 0.7)));
}

/** Barra + marco (la librería dentro) + código. Cada panel (en línea, pantalla completa) tiene su instancia y su vista. */
function MermaidPanel({ engine, code, kind, lib, dark, background, labels, flags, options, expanded, themeSelect, pattern, patternSelect, png, onPngChange, onError, onFullscreen }: PanelProps) {
  const [pngMenu, setPngMenu] = useState(false);
  const pngBox = useRef<HTMLSpanElement>(null);
  useEffect(() => {
    if (!pngMenu) return undefined;
    const away = (e: Event) => {
      if (pngBox.current && !pngBox.current.contains(e.target as Node)) setPngMenu(false);
    };
    document.addEventListener("pointerdown", away);
    return () => document.removeEventListener("pointerdown", away);
  }, [pngMenu]);
  const frameRef = useRef<HTMLDivElement>(null);
  const handle = useRef<RsmHandle | null>(null);
  const pz = useRef<PanZoomInstance | null>(null);
  const helpId = useId();
  const [width, setWidth] = useState(0);
  const [measuredHeight, setMeasuredHeight] = useState(0);
  const [content, setContent] = useState<Size | null>(null);
  const [pct, setPct] = useState(100);
  const [ready, setReady] = useState(false);
  const [showSource, setShowSource] = useState(false);
  const [copied, setCopied] = useState(false);
  const [search, setSearch] = useState<{ open: boolean; term: string; current: number; total: number }>({ open: false, term: "", current: 0, total: 0 });
  const fitMode = useRef(true);

  const syncPct = useCallback(() => {
    const p = pz.current;
    if (p) setPct(realPercent(p.getSizes().realZoom));
  }, []);

  /** Ajustar: el dibujo entero, centrado, con margen y sin pasar del 100 % (svg-pan-zoom amplía los pequeños si no). */
  const fit = useCallback(() => {
    const p = pz.current;
    if (!p) return;
    fitMode.current = true;
    p.resize();
    p.fit();
    p.center();
    const s = p.getSizes();
    const target = fitScale(s.viewBox, { width: s.width, height: s.height });
    if (s.realZoom > 0 && Math.abs(target - s.realZoom) > 1e-3) {
      p.zoom((p.getZoom() * target) / s.realZoom);
      p.center();
    }
    syncPct();
  }, [syncPct]);

  /** svg-pan-zoom envuelto: el kit guarda la instancia, desactiva la rueda en línea y se entera de cada zoom. */
  const factory = useMemo<PanZoomFactory | null>(() => {
    const real = engine.svgPanZoom;
    if (!real) return null;
    return (svg, o) => {
      const userZoom = o.onZoom as ((z: number) => void) | undefined;
      // svg-pan-zoom avisa de zoom y pan de forma diferida (con requestAnimationFrame), así que esos avisos no sirven para saber si
      // fue el usuario: el modo «ajustar» lo apagan los gestos (arrastre, rueda, teclas, botones), no los avisos.
      const inst = real(svg, {
        ...o,
        onZoom: (z: number) => {
          userZoom?.(z);
          syncPct();
        },
      });
      // La librería restaura la vista anterior justo después de crear la instancia (cambio de tema); si el usuario no había tocado
      // el zoom, se vuelve a ajustar (el dibujo de otro tema puede medir distinto).
      const settle = () => {
        if (fitMode.current && pz.current === inst) fit();
      };
      if (typeof requestAnimationFrame === "function") requestAnimationFrame(settle);
      else settle();
      if (!expanded) inst.disableMouseWheelZoom();
      pz.current = inst;
      const vb = inst.getSizes().viewBox;
      setContent((prev) => (prev && sameSize(prev, vb) ? prev : { width: vb.width, height: vb.height }));
      return inst;
    };
  }, [engine.svgPanZoom, expanded, syncPct, fit]);
  const panZoomSource = useMemo(() => (factory ? { instance: factory } : undefined), [factory]);
  const mermaidSource = useMemo(() => ({ instance: engine.mermaid }), [engine.mermaid]);

  // Ancho disponible (y alto, a pantalla completa).
  useLayoutEffect(() => {
    const el = frameRef.current;
    if (!el) return undefined;
    const measure = () => {
      setWidth((w) => (Math.abs(w - el.clientWidth) < 0.5 ? w : el.clientWidth));
      setMeasuredHeight((h) => (Math.abs(h - el.clientHeight) < 0.5 ? h : el.clientHeight));
    };
    measure();
    if (typeof ResizeObserver === "undefined") return undefined;
    const ro = new ResizeObserver(measure);
    ro.observe(el);
    return () => ro.disconnect();
  }, []);

  const inlineHeight = content ? inlineFrameHeight(content, width || content.width + 32, { maxHeight: options.maxHeight ?? defaultMaxHeight() }) : 160;

  // Cada vez que cambia el marco o el dibujo: svg-pan-zoom recalcula; en modo «ajustar» se vuelve a ajustar, con zoom manual se conserva.
  useLayoutEffect(() => {
    const p = pz.current;
    if (!p || !ready) return;
    if (fitMode.current) fit();
    else {
      p.resize();
      syncPct();
    }
  }, [inlineHeight, width, measuredHeight, content, ready, fit, syncPct]);

  // Rueda en línea: solo con Ctrl/Cmd (el pellizco del trackpad llega así); sin modificador sigue el scroll del hilo.
  useEffect(() => {
    const el = frameRef.current;
    if (!el || expanded) return undefined;
    const onWheel = (e: WheelEvent) => {
      const p = pz.current;
      if (!p || !(e.ctrlKey || e.metaKey)) return;
      e.preventDefault();
      const svg = el.querySelector("svg");
      const r = (svg ?? el).getBoundingClientRect();
      fitMode.current = false;
      p.zoomAtPointBy(wheelFactor(e.deltaY, e.deltaMode), { x: e.clientX - r.left, y: e.clientY - r.top });
    };
    el.addEventListener("wheel", onWheel, { passive: false });
    return () => el.removeEventListener("wheel", onWheel);
  }, [expanded]);

  // A pantalla completa la rueda sola hace zoom (svg-pan-zoom): es un gesto. La modal enfoca su caja después de montar: se espera
  // un frame para dejar el foco en el marco (las teclas funcionan al abrir).
  useEffect(() => {
    const el = frameRef.current;
    if (!el || !expanded) return undefined;
    const onWheel = () => {
      fitMode.current = false;
    };
    el.addEventListener("wheel", onWheel, { passive: true });
    const id = typeof requestAnimationFrame === "function" ? requestAnimationFrame(() => frameRef.current?.focus()) : 0;
    return () => {
      el.removeEventListener("wheel", onWheel);
      if (id) cancelAnimationFrame(id);
    };
  }, [expanded]);

  // Arrastrar (ratón o dedo) más de unos píxeles es un gesto: deja de reajustar solo.
  const press = useRef<{ x: number; y: number } | null>(null);

  const manual = () => {
    fitMode.current = false;
  };
  const zoomIn = () => {
    manual();
    pz.current?.zoomBy(1.25);
  };
  const zoomOut = () => {
    manual();
    pz.current?.zoomBy(0.8);
  };
  const actual = () => {
    const p = pz.current;
    if (!p) return;
    manual();
    const s = p.getSizes();
    if (s.realZoom > 0) p.zoom(p.getZoom() / s.realZoom);
    p.center();
    syncPct();
  };

  const onKeyDown = (e: ReactKeyboardEvent<HTMLDivElement>) => {
    if (e.altKey || e.ctrlKey || e.metaKey || e.target !== e.currentTarget) return;
    const step = e.shiftKey ? 160 : 40;
    const moves: Record<string, [number, number]> = { ArrowLeft: [step, 0], ArrowRight: [-step, 0], ArrowUp: [0, step], ArrowDown: [0, -step] };
    const m = moves[e.key];
    if (m) {
      manual();
      pz.current?.panBy({ x: m[0], y: m[1] });
    } else if (e.key === "+" || e.key === "=") zoomIn();
    else if (e.key === "-" || e.key === "_") zoomOut();
    else if (e.key === "0") fit();
    else if (e.key === "1") actual();
    else return;
    e.preventDefault();
    e.stopPropagation();
  };

  const copy = async () => {
    try {
      await navigator.clipboard?.writeText(code);
      setCopied(true);
      setTimeout(() => setCopied(false), 1500);
    } catch {
      /* sin portapapeles */
    }
  };
  const downloadSvg = () => {
    try {
      handle.current?.downloadSvg(`${kind}.svg`);
    } catch {
      /* nada que exportar todavía */
    }
  };
  const raster = pngRaster(png, options.exportOptions?.background ?? background);
  const downloadPng = () => {
    const libraryPng = () => void handle.current?.downloadPng(`${kind}.png`, raster).catch(() => undefined);
    if (!lib.extra) return libraryPng();
    void exportExtraPng(engine, code, lib, dark, raster, `${kind}.png`, options.fontUrl)
      .catch(() => false)
      .then((done) => (done ? undefined : libraryPng()));
  };

  const runSearch = (term: string) => {
    const r = term.trim() ? handle.current?.search(term) : (handle.current?.clearSearch(), { current: 0, total: 0 });
    setSearch((s) => ({ ...s, term, current: r?.current ?? 0, total: r?.total ?? 0 }));
  };
  const stepSearch = (back: boolean) => {
    const r = back ? handle.current?.prev() : handle.current?.next();
    if (r) setSearch((s) => ({ ...s, current: r.current, total: r.total }));
  };
  const closeSearch = () => {
    handle.current?.clearSearch();
    setSearch({ open: false, term: "", current: 0, total: 0 });
    frameRef.current?.focus();
  };

  const Viewer = engine.Viewer;
  return (
    <div className={`atc-mmd-panel${expanded ? " is-expanded" : ""}`} data-mmd-dark={dark ? "true" : "false"}>
      {flags && (
        <div className="atc-mmd-bar" role="toolbar" aria-label={labels.mermaidToolbar}>
          {flags.zoom && factory && (
            <div className="atc-mmd-group">
              <IconButton label={labels.mermaidZoomOut} onClick={zoomOut} testId="mermaid-zoom-out" icon={ICONS.minus} />
              <span className="atc-mmd-zoom" aria-label={`${labels.mermaidZoomLevel} ${pct} %`} data-testid="mermaid-zoom">{pct} %</span>
              <IconButton label={labels.mermaidZoomIn} onClick={zoomIn} testId="mermaid-zoom-in" icon={ICONS.plus} />
              <IconButton label={labels.mermaidFit} onClick={fit} testId="mermaid-fit" icon={ICONS.fit} text={labels.mermaidFit} />
              <IconButton label={labels.mermaidActualSize} onClick={actual} testId="mermaid-actual" text="1:1" />
            </div>
          )}
          <span className="atc-mmd-spacer" />
          {flags.search && <IconButton label={labels.mermaidSearch} onClick={() => (search.open ? closeSearch() : setSearch((s) => ({ ...s, open: true })))} pressed={search.open} testId="mermaid-search" icon={ICONS.search} />}
          {themeSelect && (
            <label className="atc-mmd-theme" title={labels.mermaidTheme}>
              <span className="atc-mmd-sr">{labels.mermaidTheme}</span>
              <svg viewBox="0 0 16 16" width="14" height="14" aria-hidden="true" focusable="false"><path d={ICONS.palette} fill="none" stroke="currentColor" strokeWidth="1.4" strokeLinecap="round" strokeLinejoin="round" /></svg>
              <select value={themeSelect.value} onChange={(e) => isMermaidTheme(e.target.value) && themeSelect.onChange(e.target.value)} data-testid="mermaid-theme">
                {themeSelect.options.map((t) => (
                  <option key={t} value={t}>{labels[THEME_LABEL[t]] as string}</option>
                ))}
              </select>
            </label>
          )}
          {patternSelect && (
            <label className="atc-mmd-theme atc-mmd-pattern" title={labels.mermaidPattern}>
              <span className="atc-mmd-sr">{labels.mermaidPattern}</span>
              <svg viewBox="0 0 16 16" width="14" height="14" aria-hidden="true" focusable="false"><path d={ICONS.grid} fill="none" stroke="currentColor" strokeWidth="1.4" strokeLinecap="round" strokeLinejoin="round" /></svg>
              <select value={patternSelect.value} onChange={(e) => isMermaidPattern(e.target.value) && patternSelect.onChange(e.target.value)} data-testid="mermaid-pattern">
                {MERMAID_PATTERNS.map((p) => (
                  <option key={p} value={p}>{labels[PATTERN_LABEL[p]] as string}</option>
                ))}
              </select>
            </label>
          )}
          {flags.source && <IconButton label={showSource ? labels.mermaidHideSource : labels.mermaidShowSource} onClick={() => setShowSource((s) => !s)} pressed={showSource} testId="mermaid-source" icon={ICONS.code} />}
          {flags.copy && <IconButton label={copied ? labels.copied : labels.mermaidCopySource} onClick={() => void copy()} testId="mermaid-copy" icon={copied ? ICONS.check : ICONS.copy} />}
          {flags.download && (
            <>
              <IconButton label={labels.mermaidDownloadSvg} onClick={downloadSvg} testId="mermaid-download-svg" icon={ICONS.download} text="SVG" />
              <span className="atc-mmd-png" ref={pngBox} onKeyDown={(e) => e.key === "Escape" && pngMenu && (e.stopPropagation(), setPngMenu(false))}>
                <IconButton label={png.transparent ? `${labels.mermaidDownloadPng} (${labels.mermaidPngTransparent.toLowerCase()})` : labels.mermaidDownloadPng} onClick={downloadPng} testId="mermaid-download-png" icon={ICONS.download} text="PNG" />
                <button type="button" className="atc-mmd-btn atc-mmd-caret" aria-label={labels.mermaidPngOptions} title={labels.mermaidPngOptions} aria-haspopup="true" aria-expanded={pngMenu} onClick={() => setPngMenu((o) => !o)} data-testid="mermaid-png-options">
                  <svg viewBox="0 0 16 16" width="10" height="10" aria-hidden="true" focusable="false"><path d="M4 6l4 4 4-4" fill="none" stroke="currentColor" strokeWidth="1.6" strokeLinecap="round" strokeLinejoin="round" /></svg>
                </button>
                {pngMenu && (
                  <span className="atc-mmd-menu" role="group" aria-label={labels.mermaidPngOptions} data-testid="mermaid-png-menu">
                    <label>
                      <input type="checkbox" checked={png.transparent} onChange={(e) => onPngChange({ ...png, transparent: e.target.checked })} data-testid="mermaid-png-transparent" />
                      {labels.mermaidPngTransparent}
                    </label>
                    <label>
                      {labels.mermaidPngScale}
                      <select value={png.scale} onChange={(e) => { const v = Number(e.target.value); if (isScale(v)) onPngChange({ ...png, scale: v }); }} data-testid="mermaid-png-scale">
                        {PNG_SCALES.map((s) => (
                          <option key={s} value={s}>{s}x</option>
                        ))}
                      </select>
                    </label>
                    {png.transparent && dark && <span className="atc-mmd-hint" data-testid="mermaid-png-dark-hint">{labels.mermaidPngDarkHint}</span>}
                  </span>
                )}
              </span>
            </>
          )}
          {onFullscreen && <IconButton label={labels.mermaidFullscreen} onClick={onFullscreen} testId="mermaid-fullscreen-open" icon={ICONS.expand} />}
        </div>
      )}
      {flags && search.open && (
        <div className="atc-mmd-search">
          <input
            type="search"
            autoFocus
            value={search.term}
            placeholder={labels.mermaidSearch}
            aria-label={labels.mermaidSearch}
            spellCheck={false}
            onChange={(e) => runSearch(e.target.value)}
            onKeyDown={(e) => {
              if (e.key === "Enter") {
                e.preventDefault();
                stepSearch(e.shiftKey);
              } else if (e.key === "Escape") {
                e.preventDefault();
                e.stopPropagation();
                closeSearch();
              }
            }}
            data-testid="mermaid-search-input"
          />
          <span className="atc-mmd-count" aria-live="polite">{search.total ? `${search.current}/${search.total}` : search.term.trim() ? "0" : ""}</span>
          <IconButton label={labels.mermaidSearchPrev} onClick={() => stepSearch(true)} testId="mermaid-search-prev" icon={ICONS.up} />
          <IconButton label={labels.mermaidSearchNext} onClick={() => stepSearch(false)} testId="mermaid-search-next" icon={ICONS.down} />
        </div>
      )}
      <div
        ref={frameRef}
        className="atc-mmd-frame"
        style={expanded ? undefined : { height: inlineHeight }}
        tabIndex={0}
        role="group"
        aria-roledescription={labels.mermaidDiagram}
        aria-label={`${labels.mermaidDiagram} (${kind})`}
        aria-describedby={helpId}
        title={labels.mermaidKeyboardHelp}
        data-testid="mermaid-frame"
        onKeyDown={onKeyDown}
        onDoubleClick={fit}
        onPointerDown={(e) => (press.current = { x: e.clientX, y: e.clientY })}
        onPointerMove={(e) => {
          if (press.current && Math.hypot(e.clientX - press.current.x, e.clientY - press.current.y) > 3) {
            fitMode.current = false;
            press.current = null;
          }
        }}
        onPointerUp={() => (press.current = null)}
        onPointerCancel={() => (press.current = null)}
      >
        <Viewer
          ref={handle as Ref<RsmHandle>}
          code={code}
          theme={lib.theme}
          dark={dark}
          toolbar={false}
          keyboard={false}
          fullscreen={false}
          background={false}
          pattern={pattern}
          panZoom={!!factory}
          mermaid={mermaidSource}
          svgPanZoom={panZoomSource}
          mermaidConfig={lib.mermaidConfig}
          nodeTips={options.tips ?? true}
          checksFromSource={options.checks ?? false}
          {...(options.fontUrl ? { fontUrl: options.fontUrl } : {})}
          onRender={(svg: SVGSVGElement) => {
            applyExtraPass(engine.tools, svg, lib.extra, dark);
            setReady(true);
          }}
          onError={(e: Error) => onError(e.message.replace(/\s+/g, " ").trim() || "Error")}
        />
        <span id={helpId} className="atc-mmd-sr">{labels.mermaidKeyboardHelp}</span>
      </div>
      {showSource && (
        <pre className="atc-mmd-source" data-testid="mermaid-source-code">
          <code className="language-mermaid">{code}</code>
        </pre>
      )}
    </div>
  );
}

function IconButton({ label, onClick, icon, text, pressed, testId }: { label: string; onClick: () => void; icon?: string; text?: string; pressed?: boolean; testId: string }) {
  return (
    <button type="button" className="atc-mmd-btn" aria-label={label} title={label} onClick={onClick} aria-pressed={pressed} data-testid={testId}>
      {icon && (
        <svg viewBox="0 0 16 16" width="14" height="14" aria-hidden="true" focusable="false">
          <path d={icon} fill="none" stroke="currentColor" strokeWidth="1.5" strokeLinecap="round" strokeLinejoin="round" />
        </svg>
      )}
      {text && <span aria-hidden="true">{text}</span>}
    </button>
  );
}

const ICONS = {
  minus: "M3.5 8h9",
  plus: "M8 3.5v9M3.5 8h9",
  fit: "M2.5 6V2.5H6M10 2.5h3.5V6M13.5 10v3.5H10M6 13.5H2.5V10",
  grid: "M2.5 2.5h11v11h-11zM6.2 2.5v11M9.8 2.5v11M2.5 6.2h11M2.5 9.8h11",
  expand: "M9.5 2.5h4v4M13.5 2.5L9 7M6.5 13.5h-4v-4M2.5 13.5L7 9",
  code: "M5.5 4.5L2 8l3.5 3.5M10.5 4.5L14 8l-3.5 3.5",
  copy: "M5.5 5.5V3a.5.5 0 01.5-.5h7a.5.5 0 01.5.5v7a.5.5 0 01-.5.5h-2.5M3 5.5h7a.5.5 0 01.5.5v7a.5.5 0 01-.5.5H3a.5.5 0 01-.5-.5V6a.5.5 0 01.5-.5z",
  check: "M3 8.5l3 3 7-7",
  download: "M8 2.5v8M4.5 7L8 10.5 11.5 7M3 13.5h10",
  search: "M7 12a5 5 0 100-10 5 5 0 000 10zM10.5 10.5L14 14",
  up: "M4 10l4-4 4 4",
  down: "M4 6l4 4 4-4",
  palette: "M8 2a6 6 0 100 12c.8 0 1.2-.5 1.2-1.1 0-.6-.4-.9-.4-1.5 0-.6.5-1 1.1-1H12a2 2 0 002-2C14 4.6 11.3 2 8 2zM4.8 8.2h.01M6.2 5.2h.01M9.6 4.8h.01M11.6 7h.01",
};
