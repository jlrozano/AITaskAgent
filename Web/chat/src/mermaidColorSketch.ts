// Color para los diagramas con trazo a mano («colorful-sketch»). Con `look: "handDrawn"` Mermaid dibuja los nodos con rough.js
// dentro de `g.rough-node` (no `g.node`) y el relleno es un trazo grueso, no un `fill`: `colorizeDiagram` de la librería no
// los ve y solo colorea aristas, etiquetas y secuencias. Esta pasada pinta esos nodos con la paleta de Excalidraw (la misma que
// usa el «sketch» de la librería para los actores de las secuencias) y deja intactos los que el autor ya coloreó con classDef/style.

/** Paleta tipo Excalidraw: relleno pastel y trazo saturado. */
export const SKETCH_NODE_PALETTE: readonly { fill: string; stroke: string }[] = [
  { fill: "#a5d8ff", stroke: "#1971c2" },
  { fill: "#b2f2bb", stroke: "#2f9e44" },
  { fill: "#ffd8a8", stroke: "#e8590c" },
  { fill: "#d0bfff", stroke: "#6741d9" },
  { fill: "#99e9f2", stroke: "#0c8599" },
  { fill: "#ffc9c9", stroke: "#e03131" },
  { fill: "#ffec99", stroke: "#f08c00" },
  { fill: "#eebefa", stroke: "#9c36b5" },
];
/** Tinta del texto sobre los rellenos pastel (en claro y en oscuro: el relleno es claro en los dos). */
export const SKETCH_INK = "#1e1e1e";

const shapes = (node: Element) => Array.from(node.querySelectorAll(":scope > g.label-container > path, :scope > path"));
/** Color «de relleno» que Mermaid dio al nodo: el `fill` si lo hay o el trazo grueso de rough.js. */
function fillOf(node: Element): string | null {
  for (const p of shapes(node)) {
    const fill = p.getAttribute("fill");
    if (fill && fill !== "none") return fill.toLowerCase();
    if (Number(p.getAttribute("stroke-width") ?? 0) >= 2 && p.getAttribute("stroke")) return p.getAttribute("stroke")!.toLowerCase();
  }
  return null;
}

/** Clases que pone Mermaid; cualquier otra en el nodo es un classDef del autor. */
const OWN_CLASS = /^(rough-node|default|node|statediagram-.*|state-.*|flowchart-.*|label-container|basic|outer-path)$/;
const authorClassed = (n: Element) => Array.from(n.classList).some((c) => !OWN_CLASS.test(c));

/**
 * Pinta los nodos dibujados a mano. Se respetan los que coloreó el autor: los que llevan una clase suya (classDef) y los que
 * no tienen el color del tema (`style`), que es el más repetido entre los demás. Devuelve cuántos nodos pintó.
 */
export function paintRoughNodes(svg: Element, opts: { dark?: boolean } = {}): number {
  const nodes = Array.from(svg.querySelectorAll("g.rough-node")).filter((n) => !authorClassed(n));
  const count = new Map<string, number>();
  for (const n of nodes) {
    const f = fillOf(n);
    if (f) count.set(f, (count.get(f) ?? 0) + 1);
  }
  let themeFill: string | null = null;
  for (const [f, c] of count) if (themeFill === null || c > count.get(themeFill)!) themeFill = f;
  let painted = 0;
  for (const n of nodes) {
    const f = fillOf(n);
    if (f === null || f !== themeFill) continue;
    const entry = SKETCH_NODE_PALETTE[painted % SKETCH_NODE_PALETTE.length]!;
    for (const p of shapes(n)) {
      const fill = p.getAttribute("fill");
      if (fill && fill !== "none") (p as SVGElement).style.fill = entry.fill;
      const stroke = p.getAttribute("stroke");
      if (stroke && stroke !== "none") (p as SVGElement).style.stroke = Number(p.getAttribute("stroke-width") ?? 0) >= 2 ? entry.fill : entry.stroke;
    }
    // En oscuro el relleno rayado deja ver el fondo negro entre trazos: el texto lleva un halo del color del nodo para leerse.
    const halo = opts.dark ? `0 0 2px ${entry.fill}, 0 0 4px ${entry.fill}, 0 0 6px ${entry.fill}` : "";
    for (const el of Array.from(n.querySelectorAll(".label div, .label span, .nodeLabel, .label p"))) {
      (el as HTMLElement).style.setProperty("color", SKETCH_INK, "important");
      if (halo) (el as HTMLElement).style.textShadow = halo;
    }
    for (const el of Array.from(n.querySelectorAll("text, tspan"))) {
      const s = (el as SVGElement).style;
      s.setProperty("fill", SKETCH_INK, "important");
      if (opts.dark) {
        s.setProperty("stroke", entry.fill);
        s.setProperty("stroke-width", "4px");
        s.setProperty("paint-order", "stroke");
        s.setProperty("stroke-linejoin", "round");
      }
    }
    painted++;
  }
  return painted;
}
