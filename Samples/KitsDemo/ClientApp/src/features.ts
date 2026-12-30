import { useCallback, useEffect, useState } from "react";
import type { FeedbackLevel, MermaidPattern, MermaidThemeName } from "@jlrozano/aitaskagent-chat";

/** Every switch of the panel. The ones the server cares about travel in the turn's `options` (see ChatDemo); the rest are props of the kit. */
export interface Features {
  /** Tool name to on/off; only the tools the server lists are offered (GET /api/chat/tools). */
  tools: Record<string, boolean>;
  showToolCalls: boolean;
  toolInspector: boolean;
  showThinking: boolean;
  /** "off" leaves the three switches above in charge; any other level sets them and disables them (an explicit prop would win over the level). */
  feedbackLevel: "off" | FeedbackLevel;
  attachments: boolean;
  modelPicker: boolean;
  /** Selector of the reasoning of the turn, next to the model one. */
  reasoningPicker: boolean;
  /** Markdown of the assistant text; off draws it as plain text (a renderer of the host replaces `text`). */
  markdown: boolean;
  mermaid: boolean;
  /** Barra de herramientas del visor Mermaid (zoom, tema, buscar, código, descargas, pantalla completa). */
  mermaidToolbar: boolean;
  /** Tema inicial del visor Mermaid (`mermaidViewer.defaultTheme`); cambiarlo se aplica a los diagramas abiertos. */
  mermaidTheme: MermaidThemeName;
  /** Fondo inicial del marco Mermaid (`mermaidViewer.defaultPattern`): liso por defecto. */
  mermaidPattern: MermaidPattern;
  /** PNG con fondo transparente por defecto (`mermaidViewer.exportOptions.transparent`). */
  mermaidPngTransparent: boolean;
  codeHighlight: boolean;
  /** JSON válido con sangría al cerrarse el bloque (`MarkdownOptions.prettyJson`). */
  prettyJson: boolean;
  /** Alto máximo de los bloques de código (`MarkdownOptions.codeMaxHeight`). */
  codeMaxHeight: string;
  customLabels: boolean;
  customEmptyState: boolean;
  /** Chosen model: "" = default profile, "profile:<name>", "model:<provider>|<model>". */
  model: string;
  /** Chosen reasoning for the turn: "" = what the profile (or the provider) has; otherwise a value of the service's reasoning option. */
  reasoning: string;
  /** Tool-iteration limit of a turn, as typed: "" = the server's (KitsDemo:Chat:MaxToolIterations). */
  maxToolIterations: string;
  /** Time limit of a turn in minutes, as typed: "" = the server's (KitsDemo:Chat:TurnTimeoutMinutes). */
  turnTimeoutMinutes: string;
  /** true: each message starts without what the tools of the earlier ones read. */
  goldfishMemory: boolean;
}

export const defaultFeatures: Features = {
  tools: { get_current_time: true, web_fetch: true, web_search: true, create_download: true },
  showToolCalls: true,
  toolInspector: false,
  showThinking: true,
  feedbackLevel: "off",
  attachments: true,
  modelPicker: true,
  reasoningPicker: true,
  markdown: true,
  mermaid: true,
  mermaidToolbar: true,
  mermaidTheme: "colorful",
  mermaidPattern: "none",
  mermaidPngTransparent: false,
  codeHighlight: true,
  prettyJson: true,
  codeMaxHeight: "24rem",
  customLabels: false,
  customEmptyState: true,
  model: "",
  reasoning: "",
  maxToolIterations: "",
  turnTimeoutMinutes: "",
  goldfishMemory: false,
};

const KEY = "kitsdemo.features";

function load(): Features {
  try {
    const saved = JSON.parse(localStorage.getItem(KEY) ?? "{}") as Partial<Features>;
    // A choice saved before profiles ("role:<name>") is the same profile now.
    const model = typeof saved.model === "string" && saved.model.startsWith("role:") ? `profile:${saved.model.slice(5)}` : saved.model;
    return { ...defaultFeatures, ...saved, ...(model !== undefined ? { model } : {}), tools: { ...defaultFeatures.tools, ...saved.tools } };
  } catch {
    return defaultFeatures;
  }
}

/** The panel state, kept in localStorage. */
export function useFeatures(): [Features, (patch: Partial<Features>) => void, () => void] {
  const [features, setFeatures] = useState<Features>(load);
  useEffect(() => localStorage.setItem(KEY, JSON.stringify(features)), [features]);
  const patch = useCallback((p: Partial<Features>) => setFeatures((f) => ({ ...f, ...p })), []);
  const reset = useCallback(() => setFeatures(defaultFeatures), []);
  return [features, patch, reset];
}
