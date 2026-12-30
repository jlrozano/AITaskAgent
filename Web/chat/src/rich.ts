// Entrada OPCIONAL «lista para usar» (`@jlrozano/aitaskagent-chat/rich`): las MarkdownOptions con Mermaid y resaltado de código (Shiki) ya montadas.
// No cambia el diseño del kit: index.ts no la importa, y cada pieza sigue siendo un peer opcional que se resuelve con import() diferido.
// Lo que falta se omite sin error: sin Mermaid el bloque ```mermaid se queda como código; sin @streamdown/code, sin resaltado.
// Mermaid: por defecto el visor del kit (react-super-mermaid: zoom, mover, pantalla completa, temas…); si no está, el bloque de
// Streamdown de antes (@streamdown/mermaid). `viewer: false` vuelve a ese bloque.
import type { CodeHighlighterPlugin, CustomRenderer, DiagramPlugin } from "streamdown";
import type { MarkdownOptions } from "./markdown.tsx";
import { loadMermaidPlugin, loadMermaidViewer, type MermaidLoadOptions } from "./mermaid.ts";

export interface RichMarkdownOptions {
  /** Configuración extra de Mermaid (`securityLevel` siempre "strict"). */
  mermaid?: MermaidLoadOptions;
  /** Visor Mermaid del kit (por defecto, sí). `false`: el bloque de Streamdown sin zoom ni barra. */
  viewer?: boolean;
  /** Pares [tema claro, tema oscuro] de Shiki; por defecto los de @streamdown/code (github-light / github-dark). */
  shikiTheme?: [string, string];
  /** Se mezcla encima: `components`, `rehypePlugins`, `mermaidTheme`, `mermaidViewer`, `imagePrefixes`; `plugins` se mezcla con los cargados. */
  markdown?: MarkdownOptions;
}

/** Importa @streamdown/code (peer opcional) y devuelve el plugin de resaltado; `null` si no está instalado. */
export async function loadCodePlugin(shikiTheme?: [string, string]): Promise<CodeHighlighterPlugin | null> {
  try {
    const m = await import("@streamdown/code");
    return (shikiTheme ? m.createCodePlugin({ themes: shikiTheme as never }) : m.code) as CodeHighlighterPlugin;
  } catch {
    return null;
  }
}

/**
 * Las `MarkdownOptions` con Mermaid y resaltado de código cargados (los que estén instalados). Se pasa tal cual a `ChatView.markdown`:
 * `useEffect(() => { void loadRichMarkdown().then(setMd); }, [])`. Resaltado: todos los lenguajes de Shiki (json, yaml, sql, csharp,
 * typescript, python, bash, powershell, xml, html, css, diff…), cada uno cargado al verlo por primera vez. Mermaid: `plugins.renderers`
 * lleva el visor del kit (gana al bloque de Streamdown) y `plugins.mermaid` el bloque de Streamdown, si están instalados.
 */
export async function loadRichMarkdown(options: RichMarkdownOptions = {}): Promise<MarkdownOptions> {
  const [viewer, mermaid, code]: [CustomRenderer | null, DiagramPlugin | null, CodeHighlighterPlugin | null] = await Promise.all([
    options.viewer === false ? Promise.resolve(null) : loadMermaidViewer(options.mermaid),
    loadMermaidPlugin(options.mermaid),
    loadCodePlugin(options.shikiTheme),
  ]);
  const base = options.markdown ?? {};
  // Los del anfitrión primero: Streamdown usa el primero que declara el lenguaje, así que uno suyo para «mermaid» gana al visor.
  const renderers = [...(base.plugins?.renderers ?? []), ...(viewer ? [viewer] : [])];
  return { ...base, plugins: { ...(mermaid ? { mermaid } : {}), ...(code ? { code } : {}), ...base.plugins, ...(renderers.length ? { renderers } : {}) } };
}
