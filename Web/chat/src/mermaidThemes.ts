// Temas del visor Mermaid. react-super-mermaid trae «colorful» y «sketch» (Excalidraw) y los nativos de Mermaid; el kit añade
// «clean» (corporativo/limpio: tema base de Mermaid con los colores --atc-*) y fuerza `securityLevel: "strict"` en todo lo que dibuja.

/** Temas del selector. «auto» sigue el modo claro/oscuro del chat con los temas nativos (default/dark), como el antiguo `mermaidTheme: "auto"`. */
export type MermaidThemeName = "auto" | "colorful" | "colorful-sketch" | "sketch" | "clean" | "default" | "neutral" | "forest" | "dark" | "base";

export const MERMAID_THEMES: readonly MermaidThemeName[] = ["colorful", "colorful-sketch", "clean", "sketch", "auto", "default", "neutral", "forest", "dark", "base"];

/** Tema por defecto del visor si el anfitrión no fija ninguno: el de la librería, que también sigue el modo oscuro del chat. */
export const DEFAULT_MERMAID_THEME: MermaidThemeName = "colorful";

/** Fondo del marco: liso, puntos o cuadrícula (`pattern` de react-super-mermaid). Solo en pantalla: nunca va en el SVG/PNG exportado. */
export type MermaidPattern = "none" | "dots" | "grid";
export const MERMAID_PATTERNS: readonly MermaidPattern[] = ["none", "dots", "grid"];
/** Sin rejilla por defecto: en un chat es ruido detrás del diagrama. */
export const DEFAULT_MERMAID_PATTERN: MermaidPattern = "none";
export function isMermaidPattern(v: unknown): v is MermaidPattern {
  return typeof v === "string" && (MERMAID_PATTERNS as readonly string[]).includes(v);
}

export function isMermaidTheme(v: unknown): v is MermaidThemeName {
  return typeof v === "string" && (MERMAID_THEMES as readonly string[]).includes(v);
}

/** Paleta de «clean»: colores sobrios, alto contraste; cada uno se puede sustituir con una variable CSS del anfitrión. */
export interface CleanPalette {
  background: string;
  node: string;
  border: string;
  text: string;
  line: string;
  accent: string;
  cluster: string;
  note: string;
}

const CLEAN_LIGHT: CleanPalette = { background: "#ffffff", node: "#eef4fc", border: "#1e6edc", text: "#1f2328", line: "#57606a", accent: "#f3effc", cluster: "#f6f8fa", note: "#fff8c5" };
const CLEAN_DARK: CleanPalette = { background: "#1e2227", node: "#1c2a3d", border: "#4c8dff", text: "#e6edf3", line: "#8b98a8", accent: "#2a2440", cluster: "#262c33", note: "#3b3320" };

/** Variables CSS que puede fijar el anfitrión para «clean» (si hay varias, gana la primera definida). */
const CLEAN_VARS: Record<keyof CleanPalette, string[]> = {
  background: ["--atc-mermaid-bg"],
  node: ["--atc-mermaid-node"],
  border: ["--atc-mermaid-border", "--atc-accent"],
  text: ["--atc-mermaid-text"],
  line: ["--atc-mermaid-line"],
  accent: ["--atc-mermaid-accent"],
  cluster: ["--atc-mermaid-cluster"],
  note: ["--atc-mermaid-note"],
};

/** Valor de color utilizable por Mermaid (khroma): no vacío y sin `var()`, que no sabe resolver. */
const usable = (v: string | undefined): v is string => !!v && !v.includes("var(") && v.length < 64;

/** Paleta de «clean» leída del elemento (variables --atc-mermaid-* y --atc-accent) sobre la base clara u oscura. */
export function cleanPalette(dark: boolean, read?: (name: string) => string | undefined): CleanPalette {
  const base = dark ? CLEAN_DARK : CLEAN_LIGHT;
  if (!read) return base;
  const out = { ...base };
  for (const key of Object.keys(CLEAN_VARS) as (keyof CleanPalette)[]) {
    for (const name of CLEAN_VARS[key]) {
      const v = read(name)?.trim();
      if (usable(v)) {
        out[key] = v;
        break;
      }
    }
  }
  return out;
}

export const DEFAULT_FONT = 'system-ui, -apple-system, "Segoe UI", Roboto, "Helvetica Neue", Arial, sans-serif';

/** Lo que recibe el `MermaidViewer` de react-super-mermaid para un tema del kit. */
export interface LibraryThemeProps {
  /** Tema de la librería («base» no está en su tipo pero lo pasa tal cual a Mermaid). */
  theme: string;
  /** Se pasa como `mermaidConfig`: la librería lo aplica ENCIMA de su configuración (Object.assign), así que `securityLevel` gana. */
  mermaidConfig: Record<string, unknown>;
  /**
   * Pasada del kit sobre el SVG ya dibujado por la librería, tras su propio postproceso. «colorful-sketch» la usa: la librería
   * dibuja «sketch» (trazo a mano de Mermaid, letra Virgil y, en secuencias, su sketchify) y el kit le aplica `colorizeDiagram`
   * (aristas, etiquetas, secuencias) y `paintRoughNodes` (los nodos a mano, que `colorizeDiagram` no ve).
   */
  extra?: "colorize";
}

/**
 * Tema del kit → props de la librería. `securityLevel` va SIEMPRE "strict" y al final: la librería usa "loose" por defecto y ni
 * `base` (la configuración del anfitrión) ni el tema pueden cambiarlo. Fuente legible para los temas nativos.
 */
export function libraryThemeProps(theme: MermaidThemeName, dark: boolean, base: Record<string, unknown> = {}, opts: { font?: string; palette?: CleanPalette } = {}): LibraryThemeProps {
  const fontFamily = usable(opts.font) ? opts.font : DEFAULT_FONT;
  const baseVars = (base.themeVariables as Record<string, unknown> | undefined) ?? {};
  if (theme === "clean") {
    const p = opts.palette ?? cleanPalette(dark);
    const themeVariables = {
      fontFamily,
      fontSize: "15px",
      darkMode: dark,
      background: p.background,
      mainBkg: p.node,
      primaryColor: p.node,
      primaryBorderColor: p.border,
      primaryTextColor: p.text,
      secondaryColor: p.accent,
      secondaryBorderColor: p.border,
      secondaryTextColor: p.text,
      tertiaryColor: p.cluster,
      tertiaryBorderColor: p.line,
      tertiaryTextColor: p.text,
      lineColor: p.line,
      textColor: p.text,
      nodeBorder: p.border,
      clusterBkg: p.cluster,
      clusterBorder: p.line,
      titleColor: p.text,
      edgeLabelBackground: p.background,
      noteBkgColor: p.note,
      noteTextColor: p.text,
      noteBorderColor: p.line,
      actorBkg: p.node,
      actorBorder: p.border,
      actorTextColor: p.text,
      actorLineColor: p.line,
      signalColor: p.text,
      signalTextColor: p.text,
      labelBoxBkgColor: p.node,
      labelBoxBorderColor: p.border,
      labelTextColor: p.text,
      loopTextColor: p.text,
      activationBkgColor: p.accent,
      activationBorderColor: p.border,
      sequenceNumberColor: p.background,
      ...baseVars,
    };
    return { theme: "default", mermaidConfig: { ...base, theme: "base", darkMode: dark, fontFamily, themeVariables, flowchart: { curve: "basis", padding: 12, ...(base.flowchart as object | undefined) }, securityLevel: "strict" } };
  }
  if (theme === "colorful-sketch") return { theme: "sketch", mermaidConfig: { ...base, securityLevel: "strict" }, extra: "colorize" };
  const native = theme === "colorful" || theme === "sketch" ? {} : { fontFamily };
  return { theme, mermaidConfig: { ...native, ...base, securityLevel: "strict" } };
}

/** Fondo de la exportación PNG para el tema (los oscuros, sobre blanco, saldrían ilegibles). */
export function themeBackground(theme: MermaidThemeName, dark: boolean, palette?: CleanPalette): string {
  if (theme === "clean") return (palette ?? cleanPalette(dark)).background;
  const darkBg = theme === "dark" || ((theme === "auto" || theme === "colorful" || theme === "colorful-sketch" || theme === "sketch") && dark);
  return darkBg ? "#1e2227" : "#ffffff";
}

/** Tipo de diagrama (primera palabra útil del código) para el nombre del fichero descargado. */
export function diagramKind(code: string): string {
  let front = false;
  for (const line of code.split(/\r?\n/)) {
    const t = line.trim();
    if (t === "---") {
      front = !front;
      continue;
    }
    if (front || !t || t.startsWith("%%")) continue;
    const m = /^[A-Za-z][\w-]*/.exec(t);
    if (m) return m[0].toLowerCase().replace(/diagram(?:-v2)?$/, "") || "diagram";
  }
  return "diagram";
}
