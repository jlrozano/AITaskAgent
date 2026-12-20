// Bloques de código del markdown: el CodeBlock de Streamdown (resaltado Shiki si está el plugin) con lo que añade el kit:
// alto máximo con desplazamiento vertical (`--atc-code-max-height`, cabecera fija), JSON/XML formateados al cerrarse el bloque,
// copiar (lo que se ve) y ampliar en la modal del kit los bloques largos. Mermaid y los lenguajes con renderer propio siguen
// con el componente de Streamdown.
import { createContext, isValidElement, useContext, useState, type ReactNode } from "react";
import { CodeBlock, defaultComponents, useIsCodeFenceIncomplete } from "streamdown";
import { formatCode, type CodeFormatOptions } from "../codeFormat.ts";
import { defaultLabels, type Labels } from "../labels.ts";
import { parseScene, titleFromMeta } from "../excalidrawScene.ts";
import { ExcalidrawBlock } from "./ExcalidrawBlock.tsx";
import { Modal } from "./Modal.tsx";

export interface CodeBlockContextValue extends CodeFormatOptions {
  labels?: Labels;
  /** Lenguajes con renderer propio (`plugins.renderers`): esos los pinta Streamdown. */
  rendererLanguages?: string[];
  /** El chat está en modo oscuro (deducido del color del texto heredado). */
  dark?: boolean;
  /** `MarkdownOptions.excalidraw`: `false` desactiva el visor de diagramas. */
  excalidraw?: boolean | { maxHeight?: number | string };
}
export const CodeBlockContext = createContext<CodeBlockContextValue>({});

/** A partir de cuántas líneas se ofrece «Ampliar». */
export const EXPAND_MIN_LINES = 12;

const DefaultCode = (defaultComponents as unknown as Record<string, (p: Record<string, unknown>) => ReactNode>).code!;

function rawText(children: unknown): string {
  if (typeof children === "string") return children;
  if (isValidElement(children)) {
    const c = (children.props as { children?: unknown }).children;
    if (typeof c === "string") return c;
  }
  return "";
}

/** Cadena de información de la valla (lo que sigue al lenguaje); la lleva el nodo hast que Streamdown pasa al componente. */
function metaOf(props: Record<string, unknown>): unknown {
  const node = props.node as { data?: { meta?: unknown }; properties?: { metastring?: unknown; metaString?: unknown } } | undefined;
  return node?.data?.meta ?? node?.properties?.metastring ?? node?.properties?.metaString;
}

/** Sustituye a `components.code` de Streamdown en el renderizador `text`. */
export function KitCode(props: Record<string, unknown> & { className?: string; children?: ReactNode }) {
  const ctx = useContext(CodeBlockContext);
  const incomplete = useIsCodeFenceIncomplete();
  const [copied, setCopied] = useState(false);
  const [full, setFull] = useState(false);
  const labels = ctx.labels ?? defaultLabels;
  const lang = /language-([^\s]+)/.exec(props.className ?? "")?.[1] ?? "";
  const block = "data-block" in props;
  if (!block || lang === "mermaid" || ctx.rendererLanguages?.includes(lang)) return <DefaultCode {...props} />;

  const raw = rawText(props.children);
  // Diagrama Excalidraw: solo con el bloque cerrado y una escena válida; si no, el bloque de código de siempre.
  const excOpt = ctx.excalidraw;
  const scene = !incomplete && excOpt !== false && (lang === "excalidraw" || lang === "json") ? parseScene(raw) : null;
  // Nunca durante el streaming: el bloque aún no está cerrado y el formato haría saltar el texto.
  const shown = incomplete ? raw : formatCode(raw, lang, ctx);
  const text = shown.replace(/\n+$/, "");
  const lines = text.split("\n").length;
  const copy = async () => {
    try {
      await navigator.clipboard.writeText(text);
      setCopied(true);
      setTimeout(() => setCopied(false), 1500);
    } catch {
      /* sin portapapeles */
    }
  };
  const body = <CodeBlock code={shown} language={lang} isIncomplete={incomplete} {...(props.className ? { className: props.className } : {})} />;
  const codeBlock = (
    <div className="atc-code" data-testid="code-block" data-lines={lines} data-formatted={shown !== raw ? "true" : undefined}>
      {body}
      {!incomplete && (
        <div className="atc-code-actions">
          <button type="button" className="atc-code-btn" aria-label={copied ? labels.copied : labels.codeCopy} title={copied ? labels.copied : labels.codeCopy} onClick={() => void copy()} data-testid="code-copy">
            {copied ? labels.copied : labels.copy}
          </button>
          {lines >= EXPAND_MIN_LINES && (
            <button type="button" className="atc-code-btn" aria-label={labels.codeExpand} title={labels.codeExpand} onClick={() => setFull(true)} data-testid="code-expand">
              <svg viewBox="0 0 16 16" width="13" height="13" aria-hidden="true" focusable="false"><path d="M9.5 2.5h4v4M13.5 2.5L9 7M6.5 13.5h-4v-4M2.5 13.5L7 9" fill="none" stroke="currentColor" strokeWidth="1.4" strokeLinecap="round" strokeLinejoin="round" /></svg>
            </button>
          )}
        </div>
      )}
      {full && (
        <Modal title={lang || labels.codeBlock} closeLabel={labels.close} onClose={() => setFull(false)} className="atc-code-modal" testIds={{ dialog: "code-fullscreen", backdrop: "code-fullscreen-backdrop", close: "code-fullscreen-close" }}>
          <div className="atc-md atc-code-expanded">{body}</div>
        </Modal>
      )}
    </div>
  );
  if (!scene) return codeBlock;
  const maxHeight = typeof excOpt === "object" ? excOpt.maxHeight : undefined;
  return <ExcalidrawBlock parsed={scene} title={titleFromMeta(metaOf(props))} labels={labels} dark={!!ctx.dark} maxHeight={maxHeight ?? "36rem"} fallback={codeBlock} />;
}
