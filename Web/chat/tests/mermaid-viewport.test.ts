// Geometría y temas del visor Mermaid: funciones puras (alto del marco, ajuste, rueda, temas con strict forzado).
import { describe, expect, it } from "vitest";
import { fitScale, inlineFrameHeight, realPercent, wheelFactor } from "../src/mermaidViewport.ts";
import { DEFAULT_MERMAID_THEME, MERMAID_THEMES, cleanPalette, diagramKind, isMermaidTheme, libraryThemeProps, themeBackground } from "../src/mermaidThemes.ts";

describe("inlineFrameHeight: el diagrama entero sin recortar", () => {
  it("un diagrama pequeño: su alto real más el margen (sin ampliar)", () => {
    expect(inlineFrameHeight({ width: 400, height: 200 }, 900)).toBe(232);
  });
  it("uno más ancho que el marco: el alto del ajuste al ancho", () => {
    // 1800 → 868 px útiles: escala 0,482…; 600 × 0,482 + 32 = 321
    expect(inlineFrameHeight({ width: 1800, height: 600 }, 900)).toBe(321);
  });
  it("uno muy alto: se queda en el máximo (el ajuste lo reduce para verlo entero)", () => {
    expect(inlineFrameHeight({ width: 800, height: 4000 }, 900, { maxHeight: 560 })).toBe(560);
  });
  it("nunca por debajo del mínimo, ni con medidas vacías", () => {
    expect(inlineFrameHeight({ width: 400, height: 20 }, 900)).toBe(120);
    expect(inlineFrameHeight({ width: 0, height: 0 }, 900)).toBe(120);
    expect(inlineFrameHeight({ width: 400, height: 200 }, 0, { minHeight: 90 })).toBe(90);
  });
});

describe("fitScale", () => {
  it("cabe entero con el margen y no amplía por encima del 100 %", () => {
    expect(fitScale({ width: 200, height: 100 }, { width: 900, height: 500 })).toBe(1);
    expect(fitScale({ width: 1736, height: 100 }, { width: 900, height: 500 })).toBeCloseTo(0.5, 5);
    expect(fitScale({ width: 100, height: 936 }, { width: 900, height: 500 })).toBeCloseTo(0.5, 5);
  });
  it("medidas vacías: 1", () => expect(fitScale({ width: 0, height: 0 }, { width: 10, height: 10 })).toBe(1));
});

describe("wheelFactor y porcentaje", () => {
  it("rueda hacia arriba acerca, hacia abajo aleja, acotado por evento", () => {
    expect(wheelFactor(-100)).toBeGreaterThan(1);
    expect(wheelFactor(100)).toBeLessThan(1);
    expect(wheelFactor(-100000)).toBeCloseTo(Math.exp(0.6), 6);
    expect(wheelFactor(3, 1)).toBeCloseTo(wheelFactor(48), 9); // por líneas
  });
  it("porcentaje respecto al tamaño real", () => {
    expect(realPercent(0.1234)).toBe(12);
    expect(realPercent(Number.NaN)).toBe(100);
  });
});

describe("temas", () => {
  it("lista y defecto", () => {
    expect(MERMAID_THEMES).toEqual(expect.arrayContaining(["auto", "colorful", "sketch", "clean", "default", "neutral", "forest", "dark", "base"]));
    expect(DEFAULT_MERMAID_THEME).toBe("colorful");
    expect(MERMAID_THEMES.slice(0, 2)).toEqual(["colorful", "colorful-sketch"]);
    expect(isMermaidTheme("colorful-sketch")).toBe(true);
    expect(isMermaidTheme("clean")).toBe(true);
    expect(isMermaidTheme("loose")).toBe(false);
  });
  it("securityLevel es SIEMPRE strict, aunque el anfitrión pida otra cosa", () => {
    for (const t of MERMAID_THEMES) {
      expect(libraryThemeProps(t, false, { securityLevel: "loose" }).mermaidConfig.securityLevel, t).toBe("strict");
    }
  });
  it("clean: tema base de Mermaid con la paleta (variables --atc-* del anfitrión) y la librería en su tema nativo", () => {
    const vars: Record<string, string> = { "--atc-mermaid-node": "#abcdef", "--atc-accent": "#123456", "--atc-mermaid-text": "var(--x)" };
    const palette = cleanPalette(false, (n) => vars[n]);
    expect(palette.node).toBe("#abcdef");
    expect(palette.border).toBe("#123456");
    expect(palette.text).toBe("#1f2328"); // var() no lo resuelve Mermaid: se queda el de la base
    const p = libraryThemeProps("clean", false, {}, { palette });
    expect(p.theme).toBe("default");
    expect(p.mermaidConfig.theme).toBe("base");
    expect((p.mermaidConfig.themeVariables as Record<string, unknown>).primaryColor).toBe("#abcdef");
    expect(cleanPalette(true).background).toBe("#1e2227");
  });
  it("los temas de la librería pasan tal cual; los nativos llevan fuente legible", () => {
    expect(libraryThemeProps("sketch", true)).toEqual({ theme: "sketch", mermaidConfig: { securityLevel: "strict" } });
    expect(libraryThemeProps("forest", false).mermaidConfig.fontFamily).toContain("system-ui");
  });
  it("colorful-sketch: la librería en «sketch» (sin fuente del kit) más la pasada «colorize», con strict", () => {
    const p = libraryThemeProps("colorful-sketch", true, { securityLevel: "loose", fontFamily: "X" });
    expect(p).toEqual({ theme: "sketch", mermaidConfig: { securityLevel: "strict", fontFamily: "X" }, extra: "colorize" });
    expect(libraryThemeProps("sketch", false).extra).toBeUndefined();
    expect(libraryThemeProps("colorful", false).extra).toBeUndefined();
  });
  it("fondo de exportación y nombre del fichero", () => {
    expect(themeBackground("dark", false)).toBe("#1e2227");
    expect(themeBackground("colorful", true)).toBe("#1e2227");
    expect(themeBackground("neutral", true)).toBe("#ffffff");
    expect(themeBackground("colorful-sketch", true)).toBe("#1e2227");
    expect(themeBackground("colorful-sketch", false)).toBe("#ffffff");
    expect(diagramKind("%% x\nsequenceDiagram\n A->>B: x")).toBe("sequence");
    expect(diagramKind("---\ntitle: T\n---\nflowchart TD\nA-->B")).toBe("flowchart");
    expect(diagramKind("")).toBe("diagram");
  });
});
