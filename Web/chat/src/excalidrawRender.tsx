// Dibujo de una escena de Excalidraw como SVG (React, sin innerHTML: todo lo que viene del modelo pasa como atributo o texto de React).
// Se carga con import() diferido desde ExcalidrawBlock. Se pinta con trazo limpio (rectángulos, elipses, rombos, flechas, líneas,
// trazo libre y texto); `roughness` se ignora. Las imágenes y los marcos no se dibujan.
// Modo oscuro: igual que Excalidraw, el contenedor aplica `filter: invert(93%) hue-rotate(180deg)` (ver chat.css).
import { useCallback, useEffect, useLayoutEffect, useMemo, useRef, useState, type ReactNode } from "react";
import type { ExcalidrawElement, ExcalidrawScene } from "./excalidrawScene.ts";
import { wheelFactor } from "./mermaidViewport.ts";

const PAD = 24;
const num = (v: unknown, d = 0): number => (typeof v === "number" && Number.isFinite(v) ? v : d);
// Solo colores: nunca `url(...)` (provocaría peticiones) ni nada que no sea un color.
const COLOR = /^(?:#[0-9a-fA-F]{3,8}|transparent|[a-zA-Z]{3,24}|rgba?\([\d\s.,%/]+\))$/;
const color = (v: unknown, d: string): string => (typeof v === "string" && COLOR.test(v.trim()) ? v.trim() : d);

const FONTS: Record<number, string> = {
  1: '"Virgil", "Segoe Print", "Bradley Hand", "Comic Sans MS", cursive',
  2: 'system-ui, "Segoe UI", Helvetica, Arial, sans-serif',
  3: 'ui-monospace, "Cascadia Code", Consolas, monospace',
  5: '"Excalifont", "Segoe Print", "Bradley Hand", "Comic Sans MS", cursive',
  6: '"Nunito", system-ui, "Segoe UI", sans-serif',
  8: '"Comic Shanns", ui-monospace, Consolas, monospace',
};
const LINE_HEIGHT = 1.25;
const CHAR_W = 0.52;

export interface Bounds { x: number; y: number; width: number; height: number }

function abs(el: ExcalidrawElement): [number, number][] {
  const pts = Array.isArray(el.points) ? el.points.filter((p) => Array.isArray(p) && Number.isFinite(p[0]) && Number.isFinite(p[1])) : [];
  return pts.map((p) => [el.x + p[0], el.y + p[1]]);
}

function box(el: ExcalidrawElement): Bounds {
  const w = num(el.width), h = num(el.height);
  return { x: Math.min(el.x, el.x + w), y: Math.min(el.y, el.y + h), width: Math.abs(w), height: Math.abs(h) };
}

/** Rectángulo que contiene la escena entera, con margen. */
export function sceneBounds(scene: ExcalidrawScene): Bounds {
  let x0 = Infinity, y0 = Infinity, x1 = -Infinity, y1 = -Infinity;
  const add = (x: number, y: number) => { x0 = Math.min(x0, x); y0 = Math.min(y0, y); x1 = Math.max(x1, x); y1 = Math.max(y1, y); };
  for (const el of scene.elements) {
    if (el.type === "arrow" || el.type === "line" || el.type === "freedraw") {
      const p = abs(el);
      if (p.length) { p.forEach(([x, y]) => add(x, y)); continue; }
    }
    const b = box(el);
    add(b.x, b.y);
    add(b.x + b.width, b.y + b.height);
  }
  if (!Number.isFinite(x0)) return { x: 0, y: 0, width: 100, height: 60 };
  return { x: x0 - PAD, y: y0 - PAD, width: Math.max(1, x1 - x0 + 2 * PAD), height: Math.max(1, y1 - y0 + 2 * PAD) };
}

export function sceneBackground(scene: ExcalidrawScene): string {
  return color(scene.appState?.viewBackgroundColor, "#ffffff");
}

function wrap(text: string, maxChars: number): string[] {
  const out: string[] = [];
  for (const para of text.split("\n")) {
    let line = "";
    for (const word of para.split(/\s+/).filter(Boolean)) {
      if (line && (line + " " + word).length > maxChars) { out.push(line); line = word; }
      else line = line ? `${line} ${word}` : word;
    }
    out.push(line);
  }
  return out;
}

function dash(el: ExcalidrawElement): { strokeDasharray?: string; strokeLinecap?: "round" } {
  const w = Math.max(1, num(el.strokeWidth, 2));
  if (el.strokeStyle === "dashed") return { strokeDasharray: `${w * 4} ${w * 3}` };
  if (el.strokeStyle === "dotted") return { strokeDasharray: `${w} ${w * 2.5}`, strokeLinecap: "round" };
  return {};
}

function common(el: ExcalidrawElement) {
  const fillable = el.type === "rectangle" || el.type === "ellipse" || el.type === "diamond";
  const bg = fillable ? color(el.backgroundColor, "transparent") : "transparent";
  const stroke = color(el.strokeColor, "#1e1e1e");
  return {
    stroke,
    fill: bg,
    // Los rellenos no sólidos (rayado…) se aproximan con el color atenuado.
    fillOpacity: el.fillStyle && el.fillStyle !== "solid" ? 0.45 : 1,
    strokeWidth: Math.max(0.5, Math.min(12, num(el.strokeWidth, 2))),
    strokeLinejoin: "round" as const,
    ...dash(el),
  };
}

function arrowhead(kind: string | null | undefined, tip: [number, number], from: [number, number], sw: number, stroke: string, key: string): ReactNode {
  if (!kind) return null;
  const dx = tip[0] - from[0], dy = tip[1] - from[1];
  const len = Math.hypot(dx, dy) || 1;
  const ux = dx / len, uy = dy / len;
  const size = Math.min(len * 0.9, 12 + sw * 2);
  const rot = (a: number): [number, number] => [ux * Math.cos(a) - uy * Math.sin(a), ux * Math.sin(a) + uy * Math.cos(a)];
  const [lx, ly] = rot(Math.PI * 0.85), [rx, ry] = rot(-Math.PI * 0.85);
  const a: [number, number] = [tip[0] + lx * size, tip[1] + ly * size];
  const b: [number, number] = [tip[0] + rx * size, tip[1] + ry * size];
  if (kind === "triangle" || kind === "triangle_outline")
    return <path key={key} d={`M${tip[0]},${tip[1]}L${a[0]},${a[1]}L${b[0]},${b[1]}Z`} stroke={stroke} strokeWidth={sw} strokeLinejoin="round" fill={kind === "triangle" ? stroke : "none"} />;
  if (kind === "bar") {
    const px = -uy * size * 0.5, py = ux * size * 0.5;
    return <path key={key} d={`M${tip[0] + px},${tip[1] + py}L${tip[0] - px},${tip[1] - py}`} stroke={stroke} strokeWidth={sw} strokeLinecap="round" fill="none" />;
  }
  if (kind === "dot" || kind === "circle" || kind === "circle_outline")
    return <circle key={key} cx={tip[0] - ux * size * 0.4} cy={tip[1] - uy * size * 0.4} r={size * 0.35} stroke={stroke} strokeWidth={sw} fill={kind === "circle_outline" ? "none" : stroke} />;
  return <path key={key} d={`M${a[0]},${a[1]}L${tip[0]},${tip[1]}L${b[0]},${b[1]}`} stroke={stroke} strokeWidth={sw} strokeLinecap="round" strokeLinejoin="round" fill="none" />;
}

function pathOf(p: [number, number][], smooth: boolean): string {
  if (p.length === 0) return "";
  if (!smooth || p.length < 3) return `M${p.map(([x, y]) => `${x},${y}`).join("L")}`;
  let d = `M${p[0]![0]},${p[0]![1]}`;
  for (let i = 1; i < p.length - 1; i++) {
    const [cx, cy] = p[i]!, [nx, ny] = p[i + 1]!;
    const mx = (cx + nx) / 2, my = (cy + ny) / 2;
    d += `Q${cx},${cy} ${i === p.length - 2 ? `${nx},${ny}` : `${mx},${my}`}`;
  }
  return d;
}

function center(el: ExcalidrawElement): [number, number] {
  if (el.type === "arrow" || el.type === "line") {
    const p = abs(el);
    if (p.length) {
      const m = p[Math.floor((p.length - 1) / 2)]!, n = p[Math.ceil((p.length - 1) / 2)]!;
      return [(m[0] + n[0]) / 2, (m[1] + n[1]) / 2];
    }
  }
  const b = box(el);
  return [b.x + b.width / 2, b.y + b.height / 2];
}

function drawText(el: ExcalidrawElement, container: ExcalidrawElement | undefined, key: string): ReactNode {
  const size = Math.max(6, Math.min(200, num(el.fontSize, 20)));
  const raw = String(el.originalText ?? el.text ?? "");
  if (!raw.trim()) return null;
  let lines: string[];
  let cx: number, top: number, anchor: "start" | "middle" | "end";
  if (container) {
    const cb = box(container);
    const usable = container.type === "diamond" ? cb.width * 0.55 : container.type === "ellipse" ? cb.width * 0.78 : cb.width - 12;
    lines = wrap(raw, Math.max(4, Math.floor(usable / (size * CHAR_W))));
    const [ccx, ccy] = center(container);
    cx = ccx;
    top = ccy - (lines.length * size * LINE_HEIGHT) / 2;
    anchor = "middle";
    if (container.type === "arrow" || container.type === "line") top = ccy - (lines.length * size * LINE_HEIGHT) / 2;
  } else {
    lines = String(el.text ?? raw).split("\n");
    const w = num(el.width), align = el.textAlign;
    anchor = align === "center" ? "middle" : align === "right" ? "end" : "start";
    cx = anchor === "middle" ? el.x + w / 2 : anchor === "end" ? el.x + w : el.x;
    top = el.y;
  }
  return (
    <text key={key} fontSize={size} fontFamily={FONTS[num(el.fontFamily, 1)] ?? FONTS[1]} fill={color(el.strokeColor, "#1e1e1e")} textAnchor={anchor} dominantBaseline="central" style={{ whiteSpace: "pre" }}>
      {lines.map((l, i) => (
        <tspan key={i} x={cx} y={top + (i + 0.5) * size * LINE_HEIGHT}>{l}</tspan>
      ))}
    </text>
  );
}

function drawElement(el: ExcalidrawElement, byId: Map<string, ExcalidrawElement>, key: string): ReactNode {
  const props = common(el);
  const b = box(el);
  let shape: ReactNode = null;
  switch (el.type) {
    case "rectangle": {
      const r = el.roundness ? Math.min(32, Math.min(b.width, b.height) * 0.25) : 0;
      shape = <rect x={b.x} y={b.y} width={b.width} height={b.height} rx={r} ry={r} {...props} />;
      break;
    }
    case "ellipse":
      shape = <ellipse cx={b.x + b.width / 2} cy={b.y + b.height / 2} rx={b.width / 2} ry={b.height / 2} {...props} />;
      break;
    case "diamond": {
      const { x, y, width: w, height: h } = b;
      shape = <path d={`M${x + w / 2},${y}L${x + w},${y + h / 2}L${x + w / 2},${y + h}L${x},${y + h / 2}Z`} {...props} />;
      break;
    }
    case "line":
    case "arrow": {
      const p = abs(el);
      if (p.length < 2) return null;
      const smooth = !!el.roundness && p.length > 2;
      const sw = props.strokeWidth;
      shape = (
        <g>
          <path d={pathOf(p, smooth)} {...props} fill="none" strokeLinecap={props.strokeLinecap ?? "round"} />
          {el.type === "arrow" && arrowhead(el.endArrowhead === undefined ? "arrow" : el.endArrowhead, p[p.length - 1]!, p[p.length - 2]!, sw, props.stroke, "end")}
          {el.type === "arrow" && arrowhead(el.startArrowhead, p[0]!, p[1]!, sw, props.stroke, "start")}
        </g>
      );
      break;
    }
    case "freedraw": {
      const p = abs(el);
      if (p.length < 2) return null;
      shape = <path d={pathOf(p, false)} {...props} fill="none" strokeLinecap="round" />;
      break;
    }
    case "text": {
      const container = el.containerId ? byId.get(el.containerId) : undefined;
      shape = drawText(el, container, "t");
      if (!shape) return null;
      break;
    }
    default:
      return null;
  }
  const angle = num(el.angle);
  const [cx, cy] = el.type === "text" ? (el.containerId ? [0, 0] : [el.x + num(el.width) / 2, el.y + num(el.height) / 2]) : [b.x + b.width / 2, b.y + b.height / 2];
  const rotate = angle && !el.containerId && el.type !== "arrow" && el.type !== "line" ? `rotate(${(angle * 180) / Math.PI} ${cx} ${cy})` : undefined;
  const opacity = Math.max(0, Math.min(100, num(el.opacity, 100))) / 100;
  return (
    <g key={key} opacity={opacity < 1 ? opacity : undefined} transform={rotate}>
      {shape}
    </g>
  );
}

export interface ExcalidrawSvgProps {
  scene: ExcalidrawScene;
  label: string;
  /** Tamaño natural (ancho/alto fijos en píxeles) en lugar de rellenar el ancho del contenedor. */
  natural?: boolean;
}

/** La escena como `<svg>`. Los textos ligados a una forma se dibujan después de todas las formas, para quedar encima. */
export function ExcalidrawSvg({ scene, label, natural }: ExcalidrawSvgProps) {
  const b = useMemo(() => sceneBounds(scene), [scene]);
  const nodes = useMemo(() => {
    const byId = new Map<string, ExcalidrawElement>();
    for (const el of scene.elements) if (typeof el.id === "string") byId.set(el.id, el);
    const shapes = scene.elements.filter((e) => e.type !== "text");
    const texts = scene.elements.filter((e) => e.type === "text");
    return [...shapes, ...texts].map((el, i) => drawElement(el, byId, `${i}`));
  }, [scene]);
  const size = natural ? { width: b.width, height: b.height } : { width: "100%" as const };
  return (
    <svg className="atc-exc-svg" xmlns="http://www.w3.org/2000/svg" viewBox={`${b.x} ${b.y} ${b.width} ${b.height}`} preserveAspectRatio="xMidYMid meet" role="img" aria-label={label} data-testid="excalidraw-svg" {...size} style={natural ? undefined : { maxWidth: b.width }}>
      {nodes}
    </svg>
  );
}

export interface ExcalidrawStageProps {
  scene: ExcalidrawScene;
  dark: boolean;
  label: string;
  labels: { zoomIn: string; zoomOut: string; fit: string; actual: string; level: string };
}

const MIN_S = 0.1, MAX_S = 8;

/** Pantalla completa: rueda = zoom en el cursor, arrastrar = mover, +/−/0 con el teclado, y los botones de la barra. */
export function ExcalidrawStage({ scene, dark, label, labels }: ExcalidrawStageProps) {
  const stage = useRef<HTMLDivElement>(null);
  const b = useMemo(() => sceneBounds(scene), [scene]);
  const [v, setV] = useState({ s: 1, x: 0, y: 0 });
  const drag = useRef<{ id: number; px: number; py: number; x: number; y: number } | null>(null);

  const fit = useCallback(() => {
    const el = stage.current;
    const w = el?.clientWidth ?? 0, h = el?.clientHeight ?? 0;
    if (!(w > 0) || !(h > 0)) return setV({ s: 1, x: 0, y: 0 });
    const s = Math.min(2, Math.max(MIN_S, Math.min((w - 32) / b.width, (h - 32) / b.height)));
    setV({ s, x: (w - b.width * s) / 2, y: (h - b.height * s) / 2 });
  }, [b]);
  useLayoutEffect(fit, [fit]);

  const zoomAt = useCallback((factor: number, px?: number, py?: number) => {
    setV((c) => {
      const el = stage.current;
      const ox = px ?? (el?.clientWidth ?? 0) / 2, oy = py ?? (el?.clientHeight ?? 0) / 2;
      const s = Math.min(MAX_S, Math.max(MIN_S, c.s * factor));
      return { s, x: ox - ((ox - c.x) * s) / c.s, y: oy - ((oy - c.y) * s) / c.s };
    });
  }, []);

  // Listener nativo: React registra `wheel` como pasivo y no dejaría impedir el desplazamiento de la página de fondo.
  useEffect(() => {
    const el = stage.current;
    if (!el) return;
    const onWheel = (e: WheelEvent) => {
      e.preventDefault();
      const r = el.getBoundingClientRect();
      zoomAt(wheelFactor(e.deltaY, e.deltaMode), e.clientX - r.left, e.clientY - r.top);
    };
    el.addEventListener("wheel", onWheel, { passive: false });
    return () => el.removeEventListener("wheel", onWheel);
  }, [zoomAt]);

  const bg = sceneBackground(scene);
  return (
    <div className="atc-exc-full">
      <div className="atc-exc-bar" role="toolbar" aria-label={label}>
        <button type="button" className="atc-code-btn" aria-label={labels.zoomOut} title={labels.zoomOut} onClick={() => zoomAt(1 / 1.25)} data-testid="excalidraw-zoom-out">−</button>
        <span className="atc-exc-level" aria-label={labels.level} data-testid="excalidraw-zoom-level">{Math.round(v.s * 100)}%</span>
        <button type="button" className="atc-code-btn" aria-label={labels.zoomIn} title={labels.zoomIn} onClick={() => zoomAt(1.25)} data-testid="excalidraw-zoom-in">+</button>
        <button type="button" className="atc-code-btn" onClick={fit} data-testid="excalidraw-fit">{labels.fit}</button>
        <button type="button" className="atc-code-btn" onClick={() => zoomAt(1 / v.s)} data-testid="excalidraw-actual">{labels.actual}</button>
      </div>
      <div
        ref={stage}
        className="atc-exc-stage"
        data-dark={dark ? "true" : undefined}
        style={{ background: bg }}
        tabIndex={0}
        onKeyDown={(e) => {
          if (e.key === "+" || e.key === "=") zoomAt(1.25);
          else if (e.key === "-") zoomAt(1 / 1.25);
          else if (e.key === "0") fit();
        }}
        onPointerDown={(e) => {
          if (e.button !== 0) return;
          drag.current = { id: e.pointerId, px: e.clientX, py: e.clientY, x: v.x, y: v.y };
          e.currentTarget.setPointerCapture?.(e.pointerId);
        }}
        onPointerMove={(e) => {
          const d = drag.current;
          if (d && d.id === e.pointerId) setV((c) => ({ ...c, x: d.x + e.clientX - d.px, y: d.y + e.clientY - d.py }));
        }}
        onPointerUp={() => { drag.current = null; }}
        onPointerCancel={() => { drag.current = null; }}
        data-testid="excalidraw-stage"
      >
        <div className="atc-exc-canvas" style={{ width: b.width, height: b.height, transform: `translate(${v.x}px, ${v.y}px) scale(${v.s})` }}>
          <ExcalidrawSvg scene={scene} label={label} natural />
        </div>
      </div>
    </div>
  );
}
