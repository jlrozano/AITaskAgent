// Bloque de código ```excalidraw (o ```json con una escena) pintado como diagrama dentro del mensaje. El dibujo vive en
// `excalidrawRender.tsx`, que se importa con import() la primera vez: el paquete principal solo lleva este marco y la lectura de la escena.
import { useEffect, useState } from "react";
import type { ParsedScene } from "../excalidrawScene.ts";
import { diagramFileName } from "../excalidrawScene.ts";
import type { Labels } from "../labels.ts";
import { Modal } from "./Modal.tsx";

type RenderModule = typeof import("../excalidrawRender.tsx");
let cached: RenderModule | null = null;
let pending: Promise<RenderModule | null> | null = null;

/** Carga (una sola vez) el módulo de dibujo; null si falla (el bloque se queda como código). */
export function loadExcalidrawRender(): Promise<RenderModule | null> {
  pending ??= import("../excalidrawRender.tsx").then((m) => (cached = m)).catch(() => null);
  return pending;
}

export interface ExcalidrawBlockProps {
  parsed: ParsedScene;
  title?: string;
  labels: Labels;
  dark: boolean;
  /** Alto máximo del diagrama en línea (CSS: número = px). */
  maxHeight?: number | string;
  /** Lo que se muestra mientras carga el módulo y si no carga: el bloque de código normal. */
  fallback: React.ReactNode;
}

export function ExcalidrawBlock({ parsed, title, labels, dark, maxHeight, fallback }: ExcalidrawBlockProps) {
  const [mod, setMod] = useState<RenderModule | null>(cached);
  const [failed, setFailed] = useState(false);
  const [copied, setCopied] = useState(false);
  const [showJson, setShowJson] = useState(false);
  const [full, setFull] = useState(false);

  useEffect(() => {
    if (cached) return setMod(cached);
    let live = true;
    void loadExcalidrawRender().then((m) => {
      if (!live) return;
      if (m) setMod(m);
      else setFailed(true);
    });
    return () => { live = false; };
  }, []);

  const file = diagramFileName(title);
  const label = `${labels.excalidrawDiagram} ${file}`;
  if (failed) return <>{fallback}</>;
  // Mientras carga: hueco del tamaño aproximado (sin saltar de un bloque de código a un diagrama).
  if (!mod) return <div className="atc-exc atc-exc-loading" data-testid="excalidraw-loading" aria-busy="true">{labels.excalidrawLoading}</div>;

  const copy = async () => {
    try {
      await navigator.clipboard.writeText(parsed.json);
      setCopied(true);
      setTimeout(() => setCopied(false), 1500);
    } catch {
      /* sin portapapeles */
    }
  };
  const download = () => {
    const url = URL.createObjectURL(new Blob([parsed.json], { type: "application/json" }));
    const a = document.createElement("a");
    a.href = url;
    a.download = file;
    document.body.appendChild(a);
    a.click();
    a.remove();
    setTimeout(() => URL.revokeObjectURL(url), 1000);
  };
  const bg = mod.sceneBackground(parsed.scene);
  const frameMax = maxHeight === undefined ? undefined : typeof maxHeight === "number" ? `${maxHeight}px` : maxHeight;
  return (
    <div className="atc-exc" data-testid="excalidraw-block" data-file={file}>
      <div className="atc-exc-head">
        <span className="atc-exc-name" title={file}>{file}</span>
        <span className="atc-exc-actions">
          <button type="button" className="atc-code-btn" onClick={() => void copy()} aria-label={labels.excalidrawCopy} title={labels.excalidrawCopy} data-testid="excalidraw-copy">{copied ? labels.copied : labels.excalidrawCopy}</button>
          <button type="button" className="atc-code-btn" onClick={download} aria-label={labels.excalidrawDownload} title={labels.excalidrawDownload} data-testid="excalidraw-download">{labels.excalidrawDownload}</button>
          <button type="button" className="atc-code-btn" aria-pressed={showJson} onClick={() => setShowJson((s) => !s)} data-testid="excalidraw-json-toggle">{showJson ? labels.excalidrawHideJson : labels.excalidrawViewJson}</button>
          <button type="button" className="atc-code-btn" aria-label={labels.excalidrawFullscreen} title={labels.excalidrawFullscreen} onClick={() => setFull(true)} data-testid="excalidraw-expand">
            <svg viewBox="0 0 16 16" width="13" height="13" aria-hidden="true" focusable="false"><path d="M9.5 2.5h4v4M13.5 2.5L9 7M6.5 13.5h-4v-4M2.5 13.5L7 9" fill="none" stroke="currentColor" strokeWidth="1.4" strokeLinecap="round" strokeLinejoin="round" /></svg>
          </button>
        </span>
      </div>
      <div className="atc-exc-frame" data-dark={dark ? "true" : undefined} style={{ background: bg, ...(frameMax ? { maxHeight: frameMax } : {}) }}>
        <mod.ExcalidrawSvg scene={parsed.scene} label={label} />
      </div>
      {showJson && <pre className="atc-exc-json" data-testid="excalidraw-json"><code>{parsed.json}</code></pre>}
      {full && (
        <Modal title={file} closeLabel={labels.close} onClose={() => setFull(false)} className="atc-code-modal atc-exc-modal" testIds={{ dialog: "excalidraw-fullscreen", backdrop: "excalidraw-fullscreen-backdrop", close: "excalidraw-fullscreen-close" }}>
          <mod.ExcalidrawStage scene={parsed.scene} dark={dark} label={label} labels={{ zoomIn: labels.mermaidZoomIn, zoomOut: labels.mermaidZoomOut, fit: labels.mermaidFit, actual: labels.mermaidActualSize, level: labels.mermaidZoomLevel }} />
        </Modal>
      )}
    </div>
  );
}
