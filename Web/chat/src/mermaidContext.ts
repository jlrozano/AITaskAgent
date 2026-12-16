// Lo que el chat pasa al visor Mermaid (que pinta Streamdown con un renderer propio y no recibe las props del chat):
// etiquetas, modo claro/oscuro deducido y las opciones del anfitrión. Sin proveedor, el visor usa los valores por defecto.
import { createContext } from "react";
import type { Labels } from "./labels.ts";
import type { MermaidPattern, MermaidThemeName } from "./mermaidThemes.ts";

/** Botones de la barra del visor; cada uno se puede ocultar. `true` o ausente = todos. */
export interface MermaidToolbarOptions {
  /** −, porcentaje, +, Ajustar, 100 %. */
  zoom?: boolean;
  /** Selector de tema (oculto también si `theme` está fijado o solo hay un tema). */
  theme?: boolean;
  /** Selector de fondo (liso, puntos, cuadrícula); oculto también si `pattern` está fijado. */
  pattern?: boolean;
  /** Buscar texto dentro del diagrama (resalta y lleva a cada coincidencia). */
  search?: boolean;
  /** Ver/ocultar el código fuente. */
  source?: boolean;
  /** Copiar el código fuente. */
  copy?: boolean;
  /** Descargar SVG y PNG. */
  download?: boolean;
  /** Ampliar a pantalla completa (modal). */
  fullscreen?: boolean;
}

/** Opciones del visor Mermaid del kit (`MarkdownOptions.mermaidViewer`). Todas opcionales. */
export interface MermaidViewerOptions {
  /** Temas que ofrece el selector, en ese orden. Por defecto todos (`MERMAID_THEMES`). */
  themes?: MermaidThemeName[];
  /** Tema inicial si no hay uno guardado. Por defecto `MarkdownOptions.mermaidTheme` y, sin él, "colorful". Si cambia, se aplica a los visores abiertos. */
  defaultTheme?: MermaidThemeName;
  /** Tema fijado por el anfitrión: gana a todo y oculta el selector. */
  theme?: MermaidThemeName;
  /** Fondo inicial del marco si no hay uno guardado: "none" (por defecto, sin rejilla), "dots" o "grid". Solo en pantalla. */
  defaultPattern?: MermaidPattern;
  /** Fondo fijado por el anfitrión: gana a todo y oculta su selector. */
  pattern?: MermaidPattern;
  /** Clave de localStorage donde se guarda el tema elegido (y se comparte entre visores); el fondo, en `<clave>.pattern`. Sin ella no se guarda. */
  persistKey?: string;
  /** Barra de herramientas: `false` la oculta (siguen el ratón, el táctil y el teclado). Por defecto, completa. */
  toolbar?: boolean | MermaidToolbarOptions;
  /** Alto máximo del marco en línea, en píxeles (por defecto el menor de 560 y el 70 % de la ventana). */
  maxHeight?: number;
  /** Tooltips al pasar sobre un nodo (`%% @tip` en el código). Por defecto, sí: es texto plano. */
  tips?: boolean;
  /**
   * Pistas de diagnóstico `%% @check` escritas en el propio código (tarjetas con pasos, SQL y enlaces). Por defecto NO: el código lo
   * escribe un modelo y la librería pinta sus enlaces sin filtrar el esquema (y con textos en chino).
   */
  checks?: boolean;
  /** Fuente del tema «sketch»; sin ella la librería la descarga de jsDelivr (si falla, usa una cursiva del sistema). */
  fontUrl?: string;
  /** Se llama cuando el usuario elige un tema en el selector. */
  onThemeChange?: (theme: MermaidThemeName) => void;
  /**
   * PNG exportado: `transparent` (sin relleno; por defecto NO: con el fondo del tema se lee igual en cualquier sitio), `scale`
   * 1, 2 (por defecto) o 4, `background` (color de relleno; por defecto el del tema). El usuario puede cambiar fondo y escala en
   * el menú del botón PNG (se guarda en `<persistKey>.png`).
   */
  exportOptions?: { transparent?: boolean; scale?: 1 | 2 | 4; background?: string };
  /** Se llama cuando el usuario elige un fondo en el selector. */
  onPatternChange?: (pattern: MermaidPattern) => void;
}

export interface MermaidViewerContextValue {
  labels?: Labels;
  /** El chat está en modo oscuro (deducido del color del texto heredado). */
  dark?: boolean;
  /** `MarkdownOptions.mermaidTheme` (compatibilidad): tema inicial si `mermaidViewer.defaultTheme` no lo fija. */
  mermaidTheme?: MermaidThemeName;
  options?: MermaidViewerOptions;
}

export const MermaidViewerContext = createContext<MermaidViewerContextValue>({});
