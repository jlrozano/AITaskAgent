import { useEffect, useMemo, useRef, useState, type CSSProperties } from "react";
import { Streamdown, type MermaidErrorComponentProps } from "streamdown";
import { MermaidError, safeComponents, safeRehypePlugins, safeRemarkPlugins } from "../markdown.tsx";
import type { RendererProps } from "../registry.ts";
import type { TextPart as Part } from "../state.ts";
import { useViewerGuards } from "../viewerGuards.ts";
import { MermaidViewerContext, type MermaidViewerContextValue } from "../mermaidContext.ts";
import { CodeBlockContext, KitCode, type CodeBlockContextValue } from "./CodeBlock.tsx";

/** Luminancia aproximada de un `rgb()/rgba()` calculado; null si no se puede leer. */
function isLightColor(css: string): boolean | null {
  const m = /rgba?\(\s*(\d+)[ ,]+(\d+)[ ,]+(\d+)/.exec(css);
  if (!m) return null;
  return (0.2126 * +m[1]! + 0.7152 * +m[2]! + 0.0722 * +m[3]!) / 255 > 0.5;
}

// `codeBlockMaxHeight={0}`: Streamdown pone por defecto un max-height de 400px en línea en cada bloque; el alto lo decide la
// variable CSS `--atc-code-max-height` (MarkdownOptions.codeMaxHeight), y en la modal «Ampliar» no hay límite.
// `tableMaxHeight={0}`: lo mismo con las tablas (300px en línea por defecto). Streamdown cuenta con la clase Tailwind `overflow-y-auto` para que
// la caja haga scroll; el kit no trae Tailwind, así que una tabla de más de 300px se salía de su caja y pisaba el texto siguiente. El tope
// opcional es la variable CSS `--atc-table-max-height` (chat.css).
/** Constante: Streamdown compara sus props por referencia (memo); un objeto nuevo por render lo pintaría siempre de nuevo. */
const LINK_SAFETY = { enabled: false } as const;

/** Texto del asistente como markdown (Streamdown, saneado); el del usuario, como texto plano. */
export function TextPart({ part, message, ctx }: RendererProps<Part>) {
  const md = ctx.markdown;
  const ref = useRef<HTMLDivElement>(null);
  const [autoTheme, setAutoTheme] = useState<"default" | "dark">("default");
  useViewerGuards(ref);
  const assistant = message.role === "assistant";
  // Tema del anfitrión: el texto hereda `--atc-fg`/`color`; si es claro, el fondo es oscuro y Mermaid usa su tema oscuro.
  useEffect(() => {
    if (!assistant || !ref.current || typeof getComputedStyle !== "function") return;
    const light = isLightColor(getComputedStyle(ref.current).color);
    if (light !== null) setAutoTheme(light ? "dark" : "default");
  });
  const theme = md?.mermaidTheme && md.mermaidTheme !== "auto" ? md.mermaidTheme : autoTheme;
  const rehypePlugins = useMemo(() => safeRehypePlugins(md?.rehypePlugins, !!md?.imagePrefixes?.length), [md?.rehypePlugins, md?.imagePrefixes]);
  // Bloques de código del kit (alto máximo, formato, copiar, ampliar); un `code` del anfitrión gana.
  const components = useMemo(() => safeComponents({ code: KitCode, ...md?.components } as never, md?.imagePrefixes), [md?.components, md?.imagePrefixes]);
  const remarkPlugins = useMemo(() => safeRemarkPlugins(), []);
  const label = ctx.labels.mermaidError;
  const mermaid = useMemo(
    () => ({ config: { securityLevel: "strict", theme }, errorComponent: (p: MermaidErrorComponentProps) => <MermaidError {...p} label={label} /> }),
    [theme, label],
  );
  // Lo que necesita el visor Mermaid del kit (renderer de Streamdown, que no recibe las props del chat).
  const viewerCtx = useMemo<MermaidViewerContextValue>(
    () => ({ labels: ctx.labels, dark: autoTheme === "dark", ...(md?.mermaidTheme ? { mermaidTheme: md.mermaidTheme } : {}), ...(md?.mermaidViewer ? { options: md.mermaidViewer } : {}) }),
    [ctx.labels, autoTheme, md?.mermaidTheme, md?.mermaidViewer],
  );
  const codeCtx = useMemo<CodeBlockContextValue>(() => {
    const langs = (md?.plugins?.renderers ?? []).flatMap((r) => (Array.isArray(r.language) ? r.language : [r.language]));
    return { labels: ctx.labels, dark: autoTheme === "dark", rendererLanguages: langs, ...(md?.excalidraw !== undefined ? { excalidraw: md.excalidraw } : {}), ...(md?.prettyJson !== undefined ? { prettyJson: md.prettyJson } : {}), ...(md?.prettyXml !== undefined ? { prettyXml: md.prettyXml } : {}) };
  }, [ctx.labels, autoTheme, md?.excalidraw, md?.plugins?.renderers, md?.prettyJson, md?.prettyXml]);
  const maxH = md?.codeMaxHeight;
  const style = maxH !== undefined ? ({ "--atc-code-max-height": typeof maxH === "number" ? `${maxH}px` : maxH } as CSSProperties) : undefined;
  if (!assistant) return <p className="atc-text atc-text-user">{part.text}</p>;
  // `isAnimating`: el turno sigue en curso y esta es la última parte del mensaje (la que está recibiendo texto).
  const last = message.parts[message.parts.length - 1];
  const isAnimating = message.status === "streaming" && last?.id === part.id;
  return (
    <div className="atc-text atc-md" ref={ref} style={style} data-streaming={isAnimating ? "true" : undefined}>
      <CodeBlockContext.Provider value={codeCtx}>
      <MermaidViewerContext.Provider value={viewerCtx}>
      <Streamdown
        isAnimating={isAnimating}
        // Streamdown cierra los marcadores abiertos («**», «***», «`») siempre que el modo sea "streaming", aunque el turno
        // haya terminado: un texto ya completo con un «***» literal acababa con otro «***» al final. Solo mientras llega.
        parseIncompleteMarkdown={isAnimating}
        plugins={md?.plugins}
        components={components}
        rehypePlugins={rehypePlugins}
        remarkPlugins={remarkPlugins}
        mermaid={mermaid}
        controls={false}
        codeBlockMaxHeight={0}
        tableMaxHeight={0}
        linkSafety={LINK_SAFETY}
      >
        {part.text}
      </Streamdown>
      </MermaidViewerContext.Provider>
      </CodeBlockContext.Provider>
    </div>
  );
}
