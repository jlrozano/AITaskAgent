// Escenas de Excalidraw: lectura y validación (sin React ni dibujo). Esto es lo único de la función que viaja en el paquete principal;
// el dibujo (`excalidrawRender.tsx`) se carga con import() la primera vez que hay un diagrama que pintar.
//
// Convención de bloque (la que documenta el README y la skill de la demo):
//   ```excalidraw title=flujo-de-alta.excalidraw
//   { "type": "excalidraw", "version": 2, "elements": [ ... ] }
//   ```
// `title=` (en la cadena de información de la valla) da el nombre del fichero al descargar; con espacios, entre comillas. Sin él,
// `diagram.excalidraw`. También se reconoce un bloque ```json cuyo contenido sea una escena (`"type": "excalidraw"`).

/** Tope de elementos que se dibujan: una escena mayor es casi seguro basura (o un intento de colgar la pestaña). */
export const MAX_SCENE_ELEMENTS = 3000;
export const DEFAULT_DIAGRAM_FILE = "diagram.excalidraw";

export interface ExcalidrawElement {
  id?: string;
  type: string;
  x: number;
  y: number;
  width?: number;
  height?: number;
  angle?: number;
  strokeColor?: string;
  backgroundColor?: string;
  fillStyle?: string;
  strokeWidth?: number;
  strokeStyle?: string;
  opacity?: number;
  roundness?: { type?: number } | null;
  points?: [number, number][];
  text?: string;
  originalText?: string;
  fontSize?: number;
  fontFamily?: number;
  textAlign?: string;
  verticalAlign?: string;
  containerId?: string | null;
  startArrowhead?: string | null;
  endArrowhead?: string | null;
  isDeleted?: boolean;
}

export interface ExcalidrawScene {
  type: "excalidraw";
  elements: ExcalidrawElement[];
  appState?: { viewBackgroundColor?: string };
}

export interface ParsedScene {
  /** Elementos vivos y bien formados (sin `isDeleted`). */
  scene: ExcalidrawScene;
  /** El JSON de la escena entera con sangría de 2 espacios (lo que se copia, se descarga y se muestra). */
  json: string;
}

const isNum = (v: unknown): v is number => typeof v === "number" && Number.isFinite(v);

/** Escena válida de Excalidraw a partir de texto, o null (JSON roto, otro tipo de JSON, sin elementos dibujables). Nunca lanza. */
export function parseScene(text: string): ParsedScene | null {
  const t = text.trim();
  if (!t.startsWith("{") || !t.endsWith("}") || !/"type"\s*:\s*"excalidraw"/.test(t)) return null;
  let obj: unknown;
  try {
    obj = JSON.parse(t);
  } catch {
    return null;
  }
  if (!obj || typeof obj !== "object") return null;
  const o = obj as { type?: unknown; elements?: unknown; appState?: unknown };
  if (o.type !== "excalidraw" || !Array.isArray(o.elements) || o.elements.length > MAX_SCENE_ELEMENTS) return null;
  const elements = o.elements.filter(
    (e): e is ExcalidrawElement => !!e && typeof e === "object" && typeof (e as ExcalidrawElement).type === "string" && isNum((e as ExcalidrawElement).x) && isNum((e as ExcalidrawElement).y) && !(e as ExcalidrawElement).isDeleted,
  );
  if (elements.length === 0) return null;
  const appState = o.appState && typeof o.appState === "object" ? (o.appState as ExcalidrawScene["appState"]) : undefined;
  return { scene: { type: "excalidraw", elements, ...(appState ? { appState } : {}) }, json: JSON.stringify(obj, null, 2) };
}

/** Nombre de fichero de la cadena de información de la valla (`title=x.excalidraw` o `title="mi diagrama.excalidraw"`). */
export function titleFromMeta(meta: unknown): string | undefined {
  if (typeof meta !== "string") return undefined;
  const m = /(?:^|\s)title=(?:"([^"]*)"|'([^']*)'|(\S+))/.exec(meta);
  const v = (m?.[1] ?? m?.[2] ?? m?.[3] ?? "").trim();
  return v || undefined;
}

/** Nombre seguro para descargar: sin separadores de ruta ni caracteres reservados, y siempre con la extensión `.excalidraw`. */
export function diagramFileName(title: string | undefined): string {
  // eslint-disable-next-line no-control-regex
  let name = (title ?? "").replace(/[\\/:*?"<>|\u0000-\u001f]+/g, "-").replace(/^[.\s-]+/, "").trim();
  if (!name) return DEFAULT_DIAGRAM_FILE;
  if (!/\.excalidraw$/i.test(name)) name = `${name.replace(/\.json$/i, "")}.excalidraw`;
  return name;
}
