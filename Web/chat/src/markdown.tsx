// Markdown del asistente (contenido NO confiable, sale de un modelo) con Streamdown: tolera bloques sin cerrar mientras
// llega el texto y recibe `isAnimating`. El saneado es el de Streamdown (rehype-raw → rehype-sanitize con el esquema por
// defecto de GitHub → rehype-harden); aquí solo se endurece: solo imágenes de los prefijos que indique el anfitrión y sin protocolos fuera de http(s)/mailto.
// Mermaid, Shiki, KaTeX… son plugins opcionales (`plugins`), nunca dependencias del kit (ver mermaid.ts).
import type { ReactNode } from "react";
import { renderToStaticMarkup } from "react-dom/server";
import type { MermaidViewerOptions } from "./mermaidContext.ts";
import { Streamdown, defaultRehypePlugins, defaultRemarkPlugins, type Components, type MermaidErrorComponentProps, type PluginConfig, type StreamdownProps } from "streamdown";

export type MarkdownPlugins = PluginConfig;
export type MarkdownComponents = Components;
export type MarkdownRehypePlugins = NonNullable<StreamdownProps["rehypePlugins"]>;

/** Lo que el anfitrión puede añadir al renderizador `text` sin sustituirlo (se pasa en `ChatView.markdown` o `RendererContext.markdown`). */
export interface MarkdownOptions {
  /** Plugins de Streamdown (`mermaid`, `code`, `math`, `cjk`, `renderers`). Sin `mermaid`, el bloque ```mermaid se queda como código. */
  plugins?: MarkdownPlugins;
  /** Componentes que sustituyen a elementos (`a`, `code`, `table`…); ganan a los del kit. */
  components?: MarkdownComponents;
  /** Plugins rehype EXTRA: se ejecutan después del saneado del kit (no lo sustituyen). Son responsables de lo que generan. */
  rehypePlugins?: MarkdownRehypePlugins;
  /** Tema de Mermaid: «auto» (por defecto) lo deduce del color de texto heredado del chat (`--atc-fg`/`color`). */
  mermaidTheme?: "auto" | "default" | "dark" | "neutral" | "forest";
  /**
   * Opciones del visor Mermaid del kit (`loadMermaidViewer` / `loadRichMarkdown`, en `plugins.renderers`): temas ofrecidos, tema
   * inicial o fijo, persistencia, barra de herramientas, alto máximo. Sin el visor no tienen efecto.
   */
  mermaidViewer?: MermaidViewerOptions;
  /**
   * Visor de diagramas Excalidraw: los bloques ```excalidraw (y los ```json cuyo contenido es una escena `"type": "excalidraw"`) se
   * pintan como SVG con copiar JSON, descargar `.excalidraw`, ver JSON y pantalla completa (zoom y mover). Por defecto, sí; `false`
   * los deja como código. Mientras el bloque no está cerrado, o si el JSON no es una escena válida, se ve el código normal.
   * `maxHeight`: alto máximo del diagrama en línea (número = píxeles o longitud CSS; por defecto 36rem).
   */
  excalidraw?: boolean | { maxHeight?: number | string };
  /**
   * Alto máximo de los bloques de código (número = píxeles, o cualquier longitud CSS: "24rem", "60vh"). Por encima se desplazan en
   * vertical con la cabecera fija. Por defecto la variable CSS `--atc-code-max-height` (24rem).
   */
  codeMaxHeight?: number | string;
  /** JSON válido (objeto o array) con sangría de 2 espacios al cerrarse el bloque; copiar copia lo que se ve. Por defecto, sí. */
  prettyJson?: boolean;
  /** XML bien formado que llega en una sola línea, indentado al cerrarse el bloque. Por defecto, sí. HTML y CSS no se reformatean. */
  prettyXml?: boolean;
  /**
   * Prefijos de ruta (del mismo origen, p. ej. `["/api/documents/"]`) cuyas imágenes `![alt](ruta)` sí se pintan. Sin ellos no se
   * pinta ninguna imagen; una URL externa o fuera de los prefijos se muestra como su texto alternativo (nunca provoca una petición).
   */
  imagePrefixes?: string[];
}

type Pluggable = MarkdownRehypePlugins[number];
type HNode = { type: string; value?: string; tagName?: string; children?: HNode[] };

// Saneado: el esquema de rehype-sanitize que trae Streamdown (el de GitHub: sin script/iframe/style ni on*, enlaces solo
// http(s)/mailto/relativos) SIN `img` (el texto del modelo no debe provocar peticiones a terceros al pintarse). El HTML
// crudo no se interpreta: se muestra como texto (`htmlAsText`), igual que hacía el renderizador anterior.
function strictSanitize(allowImages: boolean): Pluggable {
  const base = (defaultRehypePlugins as Record<string, Pluggable>).sanitize as [unknown, { tagNames?: string[] }];
  const schema = base[1];
  // Con `imagePrefixes` el `img` sobrevive al saneado, pero solo el componente `SafeImage` decide si se pinta (por prefijo).
  const tags = (schema.tagNames ?? []).filter((t) => t !== "img");
  return [base[0], { ...schema, tagNames: allowImages ? [...tags, "img"] : tags }] as unknown as Pluggable;
}

/** El saneado del kit y detrás los rehype del anfitrión. NUNCA se pasan los del anfitrión solos: reemplazarían el saneado. */
export function safeRehypePlugins(extra: MarkdownRehypePlugins = [], allowImages = false): MarkdownRehypePlugins {
  return [strictSanitize(allowImages), ...extra];
}

/** Remark: los nodos `html` (en bloque o en línea) pasan a texto, para que se vean literales en vez de interpretarse. */
function htmlAsText() {
  const walk = (n: HNode): void => {
    if (n.type === "html") n.type = "text";
    n.children?.forEach(walk);
  };
  return (tree: HNode) => walk(tree);
}

/** Remark de Streamdown (gfm…) y el del kit. */
export function safeRemarkPlugins(): NonNullable<StreamdownProps["remarkPlugins"]> {
  return [...Object.values(defaultRemarkPlugins), htmlAsText] as NonNullable<StreamdownProps["remarkPlugins"]>;
}

// Streamdown pinta `strong` como <span class="font-semibold"> y los enlaces con rel="noreferrer": clases de Tailwind que el kit
// no trae. Se devuelven a elementos semánticos (negrita real; enlaces http(s)/mailto en pestaña nueva con rel seguro).
const Strong = ({ children }: { children?: ReactNode }) => <strong>{children}</strong>;
const Anchor = ({ href, children, title }: { href?: string; children?: ReactNode; title?: string }) => {
  const external = /^(?:https?:|mailto:)/i.test(href ?? "");
  return (
    <a href={href} title={title} {...(external ? { target: "_blank", rel: "noopener noreferrer nofollow" } : {})}>
      {children}
    </a>
  );
};

/** Componentes del kit y encima los del anfitrión (ganan los del anfitrión). */
export function safeComponents(extra: MarkdownComponents = {}, imagePrefixes: string[] = []): MarkdownComponents {
  return { strong: Strong, a: Anchor, img: makeSafeImage(imagePrefixes), ...extra } as MarkdownComponents;
}

/** ¿`src` es una ruta del mismo origen bajo alguno de los prefijos permitidos? Rechaza `//host`, `..` y esquemas. */
export function isAllowedImageSrc(src: string | undefined, prefixes: string[]): boolean {
  if (!src || !src.startsWith("/") || src.startsWith("//") || src.includes("\\")) return false;
  let path: string;
  try {
    path = decodeURIComponent(src.split(/[?#]/)[0]!);
  } catch {
    return false;
  }
  if (path.split("/").includes("..")) return false;
  return prefixes.some((p) => src.startsWith(p));
}

/** `img` del markdown: solo se pinta si su ruta es del mismo origen y de un prefijo permitido; si no, su texto alternativo. */
function makeSafeImage(prefixes: string[]) {
  return function SafeImage({ src, alt, title }: { src?: string | Blob; alt?: string; title?: string }) {
    const url = typeof src === "string" ? src : undefined;
    if (!isAllowedImageSrc(url, prefixes)) return alt ? <span className="atc-image-blocked">{alt}</span> : null;
    return <img className="atc-md-image" src={url} alt={alt ?? ""} title={title} loading="lazy" />;
  };
}

/** Error de diagrama = bloque de código con el mensaje y el código fuente; nunca un hueco. */
export function MermaidError({ chart, error, label }: MermaidErrorComponentProps & { label: string }) {
  return (
    <div className="atc-mermaid-error" role="alert" data-testid="mermaid-error">
      <p className="atc-mermaid-error-msg">{label}: {error}</p>
      <pre><code className="language-mermaid">{chart}</code></pre>
    </div>
  );
}

/**
 * Markdown (contenido no confiable) a HTML saneado, síncrono: la misma tubería que el renderizador `text` (saneado del kit,
 * HTML crudo como texto, sin imágenes, sin controles) renderizada con `react-dom/server`. Para pintar con
 * `dangerouslySetInnerHTML` fuera del chat. Sin Mermaid: el bloque ```mermaid sale como código. Restituye el export que
 * se retiró con la migración a Streamdown, con la misma firma `(md: string) => string`; `options` es aditivo.
 */
export function renderMarkdown(md: string, options: Pick<MarkdownOptions, "components" | "rehypePlugins"> = {}): string {
  return renderToStaticMarkup(
    <div className="atc-md">
      <Streamdown mode="static" controls={false} linkSafety={{ enabled: false }} components={safeComponents(options.components)} rehypePlugins={safeRehypePlugins(options.rehypePlugins)} remarkPlugins={safeRemarkPlugins()}>
        {md}
      </Streamdown>
    </div>,
  );
}
