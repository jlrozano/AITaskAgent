import { useEffect, useMemo, useRef, useState } from "react";
import { ChatClient, ChatView, createRenderers, defaultRenderers, useChat, type HostAdapter, type Labels, type MarkdownOptions, type MermaidPattern, type MermaidThemeName, type RendererProps, type TextPart } from "@aitaskagent/chat";
import { loadRichMarkdown } from "@aitaskagent/chat/rich";
import { useFeatures, type Features } from "./features.ts";

// A chat with no document and no proposals: the host has nothing to lock or apply.
const host: HostAdapter = {
  setEditingLocked: () => {},
  applyProposal: () => ({ outcome: "failed", message: "Este chat no propone cambios." }),
};

interface ServerTool { name: string; description: string }
/** The reasoning option of the service of a role or provider (GET /api/chat/models); null when the service marks none. */
interface Reasoning { key: string; levels: string[]; closed: boolean; value: string | null }
interface ModelCatalog {
  defaultRole: string;
  roles: { name: string; provider: string; model: string; reasoning?: Reasoning | null }[];
  providers: { name: string; models: string[]; reasoning?: Reasoning | null }[];
}

/** The reasoning option that applies to the chosen model: the role's (the default one when nothing is chosen) or the provider's. */
function reasoningFor(catalog: ModelCatalog | null, model: string, picker: boolean): { info: Reasoning; owner: "rol" | "proveedor" } | null {
  if (!catalog) return null;
  const choice = picker ? model : "";
  if (choice.startsWith("model:")) {
    const provider = catalog.providers.find((p) => p.name === choice.slice(6).split("|")[0]);
    return provider?.reasoning ? { info: provider.reasoning, owner: "proveedor" } : null;
  }
  const roleName = choice.startsWith("role:") ? choice.slice(5) : catalog.defaultRole;
  const role = catalog.roles.find((r) => r.name === roleName);
  return role?.reasoning ? { info: role.reasoning, owner: "rol" } : null;
}
interface Pending { id: string; name: string; size: number; kind: string }

const ACCEPT = "image/*,.pdf,.txt,.md,.csv,.json,.yaml,.yml,.xml,.html,.cs,.ts,.tsx,.js,.py,.sql,.log";

const MERMAID_THEME_OPTIONS: [MermaidThemeName, string][] = [["colorful", "Colorido"], ["colorful-sketch", "Colorido + boceto"], ["clean", "Corporativo"], ["sketch", "Boceto (Excalidraw)"], ["auto", "Automático"], ["default", "Clásico"], ["neutral", "Neutro"], ["forest", "Bosque"], ["dark", "Oscuro"], ["base", "Base"]];

const ownLabels: Partial<Labels> = { placeholder: "Escribe aquí (prueba /demo)…", send: "Mandar", stop: "Parar" };

// "Markdown" off: the assistant text is drawn as plain text, by replacing the kit's `text` renderer.
function PlainText({ part }: RendererProps<TextPart>) {
  return <p className="atc-text" style={{ whiteSpace: "pre-wrap" }}>{part.text}</p>;
}
const plainRenderers = createRenderers(defaultRenderers, { text: PlainText });

async function getJson<T>(url: string): Promise<T | null> {
  try {
    const r = await fetch(url);
    return r.ok ? ((await r.json()) as T) : null;
  } catch {
    return null;
  }
}

export function ChatDemo() {
  const [features, patch, reset] = useFeatures();
  const [sessionId, setSessionId] = useState(() => crypto.randomUUID());
  const [serverTools, setServerTools] = useState<ServerTool[]>([]);
  const [catalog, setCatalog] = useState<ModelCatalog | null>(null);
  const [rich, setRich] = useState<MarkdownOptions>({});
  const [pending, setPending] = useState<Pending[]>([]);
  const [uploadError, setUploadError] = useState<string | null>(null);

  useEffect(() => {
    void getJson<ServerTool[]>("/api/chat/tools").then((t) => setServerTools(t ?? []));
    void getJson<ModelCatalog>("/api/chat/models").then(setCatalog);
    // Mermaid and highlighting come ready-made from the kit's optional entry; each switch below picks what to pass.
    void loadRichMarkdown().then(setRich);
  }, []);

  const client = useMemo(() => new ChatClient({ baseUrl: `/api/chat/sessions/${sessionId}` }), [sessionId]);

  const reasoning = useMemo(() => reasoningFor(catalog, features.model, features.modelPicker), [catalog, features.model, features.modelPicker]);

  // What the server must respect travels in the turn's options: tools, model, reasoning and the uploaded files.
  const options = useMemo(() => {
    const tools = serverTools.map((t) => t.name).filter((n) => features.tools[n]);
    const o: Record<string, unknown> = { tools };
    if (features.modelPicker && features.model.startsWith("role:")) o.role = features.model.slice(5);
    if (features.modelPicker && features.model.startsWith("model:")) {
      const [profileId, modelId] = features.model.slice(6).split("|");
      o.modelRef = { profileId, modelId };
    }
    if (features.reasoningPicker && reasoning && features.reasoning !== "") o.reasoning = features.reasoning;
    if (features.attachments && pending.length) o.attachments = pending.map((p) => p.id);
    return o;
  }, [serverTools, features.tools, features.modelPicker, features.model, features.reasoningPicker, features.reasoning, reasoning, features.attachments, pending]);

  const chat = useChat({ client, host, sessionId, options });

  // The server takes the pending files when a turn starts: once there is one more user message, they are no longer pending.
  const users = chat.state.messages.filter((m) => m.role === "user").length;
  const seen = useRef(users);
  useEffect(() => {
    if (users > seen.current) setPending([]);
    seen.current = users;
  }, [users]);

  // Mermaid: el visor del kit (plugins.renderers) y, si no estuviera instalado, el bloque de Streamdown (plugins.mermaid).
  const markdown = useMemo<MarkdownOptions>(() => {
    const { mermaid, code, renderers } = rich.plugins ?? {};
    return {
      ...rich,
      plugins: { ...(features.mermaid && mermaid ? { mermaid } : {}), ...(features.mermaid && renderers ? { renderers } : {}), ...(features.codeHighlight && code ? { code } : {}) },
      mermaidViewer: { toolbar: features.mermaidToolbar, defaultTheme: features.mermaidTheme, defaultPattern: features.mermaidPattern, exportOptions: { transparent: features.mermaidPngTransparent }, persistKey: "kitsdemo.mermaidTheme" },
      prettyJson: features.prettyJson,
      codeMaxHeight: features.codeMaxHeight,
    };
  }, [rich, features.mermaid, features.codeHighlight, features.mermaidToolbar, features.mermaidTheme, features.mermaidPattern, features.mermaidPngTransparent, features.prettyJson, features.codeMaxHeight]);

  const level = features.feedbackLevel === "off" ? undefined : features.feedbackLevel;

  const [uploading, setUploading] = useState(false);
  async function upload(files: File[]) {
    setUploadError(null);
    setUploading(true);
    try {
    for (const file of files) {
      const form = new FormData();
      form.append("file", file);
      const r = await fetch(`/api/chat/sessions/${sessionId}/attachments`, { method: "POST", body: form });
      const body = (await r.json()) as Pending & { message?: string };
      if (r.ok) setPending((p) => [...p, body]);
      else setUploadError(`${file.name}: ${body.message ?? r.status}`);
    }
    } finally {
      setUploading(false);
    }
  }

  async function unattach(id: string) {
    setPending((p) => p.filter((a) => a.id !== id));
    await fetch(`/api/chat/sessions/${sessionId}/attachments/${id}`, { method: "DELETE" });
  }

  function newConversation() {
    chat.reset();
    setPending([]);
    setSessionId(crypto.randomUUID());
  }

  const attachments = features.attachments
    ? { items: pending, onAdd: upload, onRemove: (id: string) => void unattach(id), accept: ACCEPT, busy: uploading, ...(uploadError ? { error: uploadError } : {}) }
    : undefined;

  const toolbar = (features.modelPicker || (features.reasoningPicker && reasoning)) && (
    <div className="kd-toolbar">
      {features.modelPicker && (
        <label>
          Modelo{" "}
          <select value={features.model} onChange={(e) => patch({ model: e.target.value, reasoning: "" })} aria-label="Modelo">
            <option value="">Rol por defecto{catalog ? ` (${catalog.defaultRole})` : ""}</option>
            {catalog && catalog.roles.length > 0 && (
              <optgroup label="Roles">
                {catalog.roles.map((r) => <option key={r.name} value={`role:${r.name}`}>{r.name} — {r.provider} / {r.model}</option>)}
              </optgroup>
            )}
            {catalog?.providers.filter((p) => p.models.length > 0).map((p) => (
              <optgroup key={p.name} label={`Modelos de ${p.name}`}>
                {p.models.map((m) => <option key={m} value={`model:${p.name}|${m}`}>{p.name} / {m}</option>)}
              </optgroup>
            ))}
          </select>
        </label>
      )}
      {features.reasoningPicker && reasoning && (
        <label title={`Opción «${reasoning.info.key}» del servicio, solo para este turno`}>
          Razonamiento{" "}
          <select value={features.reasoning} onChange={(e) => patch({ reasoning: e.target.value })} aria-label="Razonamiento">
            <option value="">Del {reasoning.owner} ({reasoning.info.value ?? "sin valor"})</option>
            {features.reasoning !== "" && !reasoning.info.levels.includes(features.reasoning) && <option value={features.reasoning}>{features.reasoning}</option>}
            {reasoning.info.levels.map((l) => <option key={l} value={l}>{l}</option>)}
          </select>
        </label>
      )}
    </div>
  );

  return (
    <div className="kd-demo">
      <div className="kd-chat">
        <ChatView
          chat={chat}
          toolbar={toolbar || undefined}
          attachments={attachments}
          renderers={features.markdown ? undefined : plainRenderers}
          markdown={features.markdown ? markdown : undefined}
          labels={features.customLabels ? ownLabels : undefined}
          feedbackLevel={level}
          showToolCalls={level ? undefined : features.showToolCalls}
          showThinking={level ? undefined : features.showThinking}
          toolInspector={level ? undefined : features.toolInspector}
          emptyState={features.customEmptyState ? <p className="kd-empty">Escribe <code>/demo</code> para ver todos los bloques sin llamar a ningún modelo, o activa herramientas a la derecha y pregunta la hora.</p> : undefined}
        />
      </div>
      <FeaturePanel features={features} patch={patch} reset={reset} serverTools={serverTools} onNew={newConversation} />
    </div>
  );
}

function Check({ label, hint, checked, disabled, onChange }: { label: string; hint?: string; checked: boolean; disabled?: boolean; onChange: (v: boolean) => void }) {
  return (
    <label className="kd-check" title={hint}>
      <input type="checkbox" checked={checked} disabled={disabled} onChange={(e) => onChange(e.target.checked)} /> {label}
    </label>
  );
}

function FeaturePanel({ features, patch, reset, serverTools, onNew }: { features: Features; patch: (p: Partial<Features>) => void; reset: () => void; serverTools: ServerTool[]; onNew: () => void }) {
  const level = features.feedbackLevel !== "off";
  const have = new Set(serverTools.map((t) => t.name));
  const toolRows = [...serverTools, ...(have.has("web_search") ? [] : [{ name: "web_search", description: "No hay buscador configurado (KitsDemo:Search, ver README)." }])];
  return (
    <aside className="kd-panel" aria-label="Funcionalidades">
      <h2>Funcionalidades</h2>
      <fieldset>
        <legend>Herramientas (servidor)</legend>
        {toolRows.map((t) => (
          <Check key={t.name} label={t.name} hint={t.description} checked={have.has(t.name) && !!features.tools[t.name]} disabled={!have.has(t.name)} onChange={(v) => patch({ tools: { ...features.tools, [t.name]: v } })} />
        ))}
      </fieldset>
      <fieldset>
        <legend>Qué se ve de las herramientas</legend>
        <label className="kd-check">
          Nivel de feedback{" "}
          <select value={features.feedbackLevel} onChange={(e) => patch({ feedbackLevel: e.target.value as Features["feedbackLevel"] })}>
            <option value="off">sin nivel (casillas)</option>
            <option value="minimal">minimal</option>
            <option value="normal">normal</option>
            <option value="detailed">detailed</option>
          </select>
        </label>
        <Check label="Mostrar llamadas a herramientas" hint="showToolCalls" checked={level ? features.feedbackLevel !== "minimal" : features.showToolCalls} disabled={level} onChange={(v) => patch({ showToolCalls: v })} />
        <Check label="Inspector de herramientas" hint="toolInspector: entrada y salida en una modal" checked={level ? features.feedbackLevel === "detailed" : features.toolInspector} disabled={level} onChange={(v) => patch({ toolInspector: v })} />
        <Check label="Mostrar razonamiento" hint="showThinking" checked={level ? features.feedbackLevel === "detailed" : features.showThinking} disabled={level} onChange={(v) => patch({ showThinking: v })} />
      </fieldset>
      <fieldset>
        <legend>Entrada</legend>
        <Check label="Adjuntos" hint="Imágenes, PDF y ficheros de texto" checked={features.attachments} onChange={(v) => patch({ attachments: v })} />
        <Check label="Selector de modelo" hint="Rol o proveedor / modelo para el turno" checked={features.modelPicker} onChange={(v) => patch({ modelPicker: v })} />
        <Check label="Selector de razonamiento" hint="Nivel de razonamiento del turno (la opción que marca el servicio)" checked={features.reasoningPicker} onChange={(v) => patch({ reasoningPicker: v })} />
      </fieldset>
      <fieldset>
        <legend>Presentación</legend>
        <Check label="Markdown" hint="Apagado: texto plano" checked={features.markdown} onChange={(v) => patch({ markdown: v })} />
        <Check label="Mermaid" checked={features.mermaid} disabled={!features.markdown} onChange={(v) => patch({ mermaid: v })} />
        <Check label="Barra del visor Mermaid" hint="mermaidViewer.toolbar: zoom, tema, buscar, código, descargas y pantalla completa" checked={features.mermaidToolbar} disabled={!features.markdown || !features.mermaid} onChange={(v) => patch({ mermaidToolbar: v })} />
        <label className="kd-check" title="mermaidViewer.defaultTheme: se aplica también a los diagramas ya pintados">
          Tema Mermaid{" "}
          <select value={features.mermaidTheme} disabled={!features.markdown || !features.mermaid} onChange={(e) => patch({ mermaidTheme: e.target.value as MermaidThemeName })} aria-label="Tema Mermaid inicial">
            {MERMAID_THEME_OPTIONS.map(([v, l]) => <option key={v} value={v}>{l}</option>)}
          </select>
        </label>
        <label className="kd-check" title="mermaidViewer.defaultPattern: fondo del marco (solo en pantalla, nunca en la exportación)">
          Fondo Mermaid{" "}
          <select value={features.mermaidPattern} disabled={!features.markdown || !features.mermaid} onChange={(e) => patch({ mermaidPattern: e.target.value as MermaidPattern })} aria-label="Fondo Mermaid inicial">
            <option value="none">Liso</option>
            <option value="dots">Puntos</option>
            <option value="grid">Cuadrícula</option>
          </select>
        </label>
        <Check label="PNG transparente" hint="mermaidViewer.exportOptions.transparent: el PNG sale sin fondo (se cambia también en el menú del botón PNG)" checked={features.mermaidPngTransparent} disabled={!features.markdown || !features.mermaid} onChange={(v) => patch({ mermaidPngTransparent: v })} />
        <Check label="Resaltado de código" checked={features.codeHighlight} disabled={!features.markdown} onChange={(v) => patch({ codeHighlight: v })} />
        <Check label="Formatear JSON" hint="prettyJson: JSON válido con sangría al cerrarse el bloque (también XML de una línea)" checked={features.prettyJson} disabled={!features.markdown} onChange={(v) => patch({ prettyJson: v })} />
        <label className="kd-check" title="codeMaxHeight: por encima, el bloque se desplaza en vertical con la cabecera fija">
          Altura máx. de código{" "}
          <select value={features.codeMaxHeight} disabled={!features.markdown} onChange={(e) => patch({ codeMaxHeight: e.target.value })} aria-label="Altura máxima de código">
            <option value="16rem">16rem</option>
            <option value="24rem">24rem</option>
            <option value="60vh">60vh</option>
            <option value="none">Sin límite</option>
          </select>
        </label>
        <Check label="Etiquetas propias" hint="labels: placeholder y botones" checked={features.customLabels} onChange={(v) => patch({ customLabels: v })} />
        <Check label="Estado vacío propio" hint="emptyState" checked={features.customEmptyState} onChange={(v) => patch({ customEmptyState: v })} />
      </fieldset>
      <div className="kd-actions">
        <button type="button" onClick={onNew}>Nueva conversación</button>
        <button type="button" onClick={reset}>Valores por defecto</button>
      </div>
    </aside>
  );
}
