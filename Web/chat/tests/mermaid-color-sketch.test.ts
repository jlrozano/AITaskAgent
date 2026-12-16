// @vitest-environment jsdom
// Pasada de color sobre los nodos dibujados a mano (tema «Colorido + boceto»).
import { describe, expect, it } from "vitest";
import { SKETCH_INK, SKETCH_NODE_PALETTE, paintRoughNodes } from "../src/mermaidColorSketch.ts";

/** Nodo como lo dibuja Mermaid con look "handDrawn": relleno = trazo grueso de rough.js, contorno = trazo fino. */
const node = (cls: string, fill: string, label = "N") =>
  `<g class="${cls}"><g class="basic label-container"><path d="M0 0" stroke="${fill}" stroke-width="4" fill="none"></path><path d="M0 0" stroke="#9370DB" stroke-width="1.3" fill="none"></path></g><g class="label"><foreignObject><div><span class="nodeLabel"><p>${label}</p></span></div></foreignObject></g></g>`;
function svgWith(...nodes: string[]) {
  const host = document.createElement("div");
  host.innerHTML = `<svg xmlns="http://www.w3.org/2000/svg"><g class="nodes">${nodes.join("")}</g></svg>`;
  return host.querySelector("svg")!;
}
const paths = (svg: SVGSVGElement, i: number) => Array.from(svg.querySelectorAll("g.rough-node")[i]!.querySelectorAll("path")) as SVGPathElement[];

describe("paintRoughNodes", () => {
  it("pinta con la paleta los nodos del tema: relleno (trazo grueso) pastel, contorno saturado y texto en tinta", () => {
    const svg = svgWith(node("rough-node default", "#ECECFF"), node("rough-node  statediagram-state", "#ECECFF"));
    expect(paintRoughNodes(svg)).toBe(2);
    const [fill0, line0] = paths(svg, 0);
    expect(fill0!.style.stroke).toBe(hexToRgb(SKETCH_NODE_PALETTE[0]!.fill));
    expect(line0!.style.stroke).toBe(hexToRgb(SKETCH_NODE_PALETTE[0]!.stroke));
    expect(paths(svg, 1)[0]!.style.stroke).toBe(hexToRgb(SKETCH_NODE_PALETTE[1]!.fill));
    expect((svg.querySelector(".nodeLabel") as HTMLElement).style.color).toBe(hexToRgb(SKETCH_INK));
  });

  it("respeta lo que coloreó el autor: classDef (clase propia) y style (otro color que el del tema)", () => {
    const svg = svgWith(node("rough-node default client", "#e0f2fe"), node("rough-node default", "#ECECFF"), node("rough-node default", "#ECECFF"), node("rough-node default", "#ffcccc"));
    expect(paintRoughNodes(svg)).toBe(2);
    expect(paths(svg, 0)[0]!.style.stroke).toBe("");
    expect(paths(svg, 3)[0]!.style.stroke).toBe("");
  });

  it("en oscuro el texto lleva halo del color del nodo (el rayado deja ver el fondo)", () => {
    const svg = svgWith(node("rough-node default", "#ECECFF"));
    paintRoughNodes(svg, { dark: true });
    expect((svg.querySelector(".nodeLabel") as HTMLElement).style.textShadow).toContain("0 0 2px");
  });

  it("sin nodos a mano no hace nada", () => {
    expect(paintRoughNodes(svgWith('<g class="node default"><rect></rect></g>'))).toBe(0);
  });
});

function hexToRgb(hex: string) {
  const n = parseInt(hex.slice(1), 16);
  return `rgb(${(n >> 16) & 255}, ${(n >> 8) & 255}, ${n & 255})`;
}
