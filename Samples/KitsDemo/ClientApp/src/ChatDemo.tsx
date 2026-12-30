import { useEffect, useMemo, useRef, useState } from "react";
import { ChatClient, ChatView, createRenderers, defaultRenderers, useChat, type HostAdapter, type Labels, type MarkdownOptions, type MermaidPattern, type MermaidThemeName, type NoticeRenderers, type RendererProps, type TextPart } from "@jlrozano/aitaskagent-chat";
import { loadRichMarkdown } from "@jlrozano/aitaskagent-chat/rich";
import { useFeatures, type Features } from "./features.ts";
import { t as tNow, type Translate } from "./i18n/index.ts";
import { useT } from "./i18n/react.tsx";
import { chatLabelsFor } from "./i18n/kitLabels.ts";
import { apiFetch, getJson, languageHeaders } from "./api.ts";
import { IconPlus, IconReset } from "./icons.tsx";
import { Workbench } from "./Workbench.tsx";
import { CARD } from "./agentFlow.ts";
import { FileNotice, FilesContext, FilesList, deleteSessionFiles, useSessionFileLinks, useSessionFiles, type SessionFiles } from "./downloads.tsx";

/** The card of a file of create_download: the server sends it as a `notice` with code `kd.file`. */
const chatNoticeRenderers: NoticeRenderers = { [CARD.file]: FileNotice };

// A chat with no document and no proposals: the host has nothing to lock or apply.
const host: HostAdapter = {
  setEditingLocked: () => {},
  applyProposal: () => ({ outcome: "failed", message: tNow("chat.noProposals") }),
};

interface ServerTool { name: string; description: string }
/** The reasoning option of the service of a profile or provider (GET /api/chat/models); null when the service marks none. */
interface Reasoning { key: string; levels: string[]; closed: boolean; value: string | null }
interface ModelCatalog {
  defaultProfile: string;
  /** The server's tool-iteration limit of a turn, shown when the panel asks for none. */
  maxToolIterations: number;
  /** The server's time limit of a turn in minutes, shown when the panel asks for none. */
  turnTimeoutMinutes: number;
  profiles: { name: string; provider: string; model: string; reasoning?: Reasoning | null }[];
  providers: { name: string; models: string[]; reasoning?: Reasoning | null }[];
}

/** The reasoning option that applies to the chosen model: the profile's (the default one when nothing is chosen) or the provider's. */
function reasoningFor(catalog: ModelCatalog | null, model: string, picker: boolean): { info: Reasoning; owner: "profile" | "provider" } | null {
  if (!catalog) return null;
  const choice = picker ? model : "";
  if (choice.startsWith("model:")) {
    const provider = catalog.providers.find((p) => p.name === choice.slice(6).split("|")[0]);
    return provider?.reasoning ? { info: provider.reasoning, owner: "provider" } : null;
  }
  const profileName = choice.startsWith("profile:") ? choice.slice(8) : catalog.defaultProfile;
  const profile = catalog.profiles.find((p) => p.name === profileName);
  return profile?.reasoning ? { info: profile.reasoning, owner: "profile" } : null;
}
interface Pending { id: string; name: string; size: number; kind: string }

const ACCEPT = "image/*,.pdf,.txt,.md,.csv,.json,.yaml,.yml,.xml,.html,.cs,.ts,.tsx,.js,.py,.sql,.log";

const MERMAID_THEME_OPTIONS: [MermaidThemeName, Parameters<Translate>[0]][] = [["colorful", "chat.theme.colorful"], ["colorful-sketch", "chat.theme.colorfulSketch"], ["clean", "chat.theme.clean"], ["sketch", "chat.theme.sketch"], ["auto", "chat.theme.auto"], ["default", "chat.theme.default"], ["neutral", "chat.theme.neutral"], ["forest", "chat.theme.forest"], ["dark", "chat.theme.dark"], ["base", "chat.theme.base"]];

/** «Etiquetas propias»: what a host changes with `labels` (placeholder and buttons). */
const ownLabels = (t: Translate): Partial<Labels> => ({ placeholder: t("chat.own.placeholder"), send: t("chat.own.send"), stop: t("chat.own.stop") });

// "Markdown" off: the assistant text is drawn as plain text, by replacing the kit's `text` renderer.
function PlainText({ part }: RendererProps<TextPart>) {
  return <p className="atc-text" style={{ whiteSpace: "pre-wrap" }}>{part.text}</p>;
}
const plainRenderers = createRenderers(defaultRenderers, { text: PlainText });

export function ChatDemo() {
  const { t, lang, rich: richT } = useT();
  const [features, patch, reset] = useFeatures();
  const [sessionId, setSessionId] = useState(() => crypto.randomUUID());
  const [serverTools, setServerTools] = useState<ServerTool[]>([]);
  const [catalog, setCatalog] = useState<ModelCatalog | null>(null);
  const [rich, setRich] = useState<MarkdownOptions>({});
  const [pending, setPending] = useState<Pending[]>([]);
  const [uploadError, setUploadError] = useState<string | null>(null);

  useEffect(() => {
    void getJson<ServerTool[]>("/api/chat/tools").then((tools) => setServerTools(tools ?? []));
    void getJson<ModelCatalog>("/api/chat/models").then(setCatalog);
    // Mermaid and highlighting come ready-made from the kit's optional entry; each switch below picks what to pass.
    void loadRichMarkdown().then(setRich);
  }, []);

  // The language goes in `Accept-Language` (languageHeaders follows the page's), so the server writes its notices in it.
  const client = useMemo(() => new ChatClient({ baseUrl: `/api/chat/sessions/${sessionId}`, headers: languageHeaders }), [sessionId]);
  // The client writes a few texts of its own (connection lost, HTTP error): they follow the page's language like the view's.
  useEffect(() => client.setLabels(chatLabelsFor(lang)), [client, lang]);

  const reasoning = useMemo(() => reasoningFor(catalog, features.model, features.modelPicker), [catalog, features.model, features.modelPicker]);

  // What the server must respect travels in the turn's options: tools, model, reasoning and the uploaded files.
  const options = useMemo(() => {
    const tools = serverTools.map((t) => t.name).filter((n) => features.tools[n]);
    const o: Record<string, unknown> = { tools };
    if (features.modelPicker && features.model.startsWith("profile:")) o.profile = features.model.slice(8);
    if (features.modelPicker && features.model.startsWith("model:")) {
      const [profileId, modelId] = features.model.slice(6).split("|");
      o.modelRef = { profileId, modelId };
    }
    if (features.reasoningPicker && reasoning && features.reasoning !== "") o.reasoning = features.reasoning;
    if (features.maxToolIterations !== "") o.maxToolIterations = Number(features.maxToolIterations);
    if (features.turnTimeoutMinutes !== "") o.turnTimeoutMinutes = Number(features.turnTimeoutMinutes);
    if (features.goldfishMemory) o.forgetToolResults = true;
    if (features.attachments && pending.length) o.attachments = pending.map((p) => p.id);
    return o;
  }, [serverTools, features.tools, features.modelPicker, features.model, features.reasoningPicker, features.reasoning, reasoning, features.maxToolIterations, features.turnTimeoutMinutes, features.goldfishMemory, features.attachments, pending]);

  const chat = useChat({ client, host, sessionId, options });

  // The files of create_download belong to this conversation (`chat:<id>` on the server); listed again on each new card.
  const fileSid = `chat:${sessionId}`;
  const fileCards = useMemo(() => chat.state.messages.reduce((n, m) => n + m.parts.filter((p) => p.type === "notice" && p.code === CARD.file).length, 0), [chat.state.messages]);
  const files = useSessionFiles(fileSid, fileCards);
  const threadRef = useRef<HTMLDivElement>(null);
  useSessionFileLinks(threadRef, fileSid);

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
      const r = await apiFetch(`/api/chat/sessions/${sessionId}/attachments`, { method: "POST", body: form });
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
    await apiFetch(`/api/chat/sessions/${sessionId}/attachments/${id}`, { method: "DELETE" });
  }

  function newConversation() {
    deleteSessionFiles(fileSid);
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
          {t("chat.model")}{" "}
          <select value={features.model} onChange={(e) => patch({ model: e.target.value, reasoning: "" })} aria-label={t("chat.model")}>
            <option value="">{t("chat.model.default")}{catalog ? ` (${catalog.defaultProfile})` : ""}</option>
            {catalog && catalog.profiles.length > 0 && (
              <optgroup label={t("chat.model.profiles")}>
                {catalog.profiles.map((p) => <option key={p.name} value={`profile:${p.name}`}>{p.name} — {p.provider} / {p.model}</option>)}
              </optgroup>
            )}
            {catalog?.providers.filter((p) => p.models.length > 0).map((p) => (
              <optgroup key={p.name} label={t("chat.model.providerModels", { provider: p.name })}>
                {p.models.map((m) => <option key={m} value={`model:${p.name}|${m}`}>{p.name} / {m}</option>)}
              </optgroup>
            ))}
          </select>
        </label>
      )}
      {features.reasoningPicker && reasoning && (
        <label title={t("chat.reasoning.hint", { key: reasoning.info.key })}>
          {t("chat.reasoning")}{" "}
          <select value={features.reasoning} onChange={(e) => patch({ reasoning: e.target.value })} aria-label={t("chat.reasoning")}>
            <option value="">{t(reasoning.owner === "profile" ? "chat.reasoning.fromProfile" : "chat.reasoning.fromProvider", { value: reasoning.info.value ?? t("chat.reasoning.noValue") })}</option>
            {features.reasoning !== "" && !reasoning.info.levels.includes(features.reasoning) && <option value={features.reasoning}>{features.reasoning}</option>}
            {reasoning.info.levels.map((l) => <option key={l} value={l}>{l}</option>)}
          </select>
        </label>
      )}
    </div>
  );

  // The kit's texts for the UI language (English default or its Spanish set), and «Etiquetas propias» on top of either.
  const labels = useMemo<Partial<Labels> | undefined>(
    () => ({ ...chatLabelsFor(lang), ...(features.customLabels ? ownLabels(t) : {}) }),
    [lang, features.customLabels, t],
  );

  return (
    <Workbench id="chat" title={t("chat.panel")} side={<FeaturePanel features={features} patch={patch} reset={reset} serverTools={serverTools} defaultIterations={catalog?.maxToolIterations} defaultTimeout={catalog?.turnTimeoutMinutes} onNew={newConversation} files={files} />}>
      <div className="kd-chat" ref={threadRef}>
        <FilesContext.Provider value={files}>
        <ChatView
          chat={chat}
          noticeRenderers={chatNoticeRenderers}
          toolbar={toolbar || undefined}
          attachments={attachments}
          renderers={features.markdown ? undefined : plainRenderers}
          markdown={features.markdown ? markdown : undefined}
          labels={labels}
          feedbackLevel={level}
          showToolCalls={level ? undefined : features.showToolCalls}
          showThinking={level ? undefined : features.showThinking}
          toolInspector={level ? undefined : features.toolInspector}
          emptyState={features.customEmptyState ? <p className="kd-empty">{richT("chat.empty", { demo: <code>/demo</code>, demoFile: <code>{t("chat.empty.demoFile")}</code> })}</p> : undefined}
        />
        </FilesContext.Provider>
      </div>
    </Workbench>
  );
}

function Check({ label, hint, checked, disabled, onChange }: { label: string; hint?: string; checked: boolean; disabled?: boolean; onChange: (v: boolean) => void }) {
  return (
    <label className="kd-check" title={hint}>
      <input type="checkbox" checked={checked} disabled={disabled} onChange={(e) => onChange(e.target.checked)} /> {label}
    </label>
  );
}

function FeaturePanel({ features, patch, reset, serverTools, defaultIterations, defaultTimeout, onNew, files }: { features: Features; patch: (p: Partial<Features>) => void; reset: () => void; serverTools: ServerTool[]; defaultIterations?: number; defaultTimeout?: number; onNew: () => void; files: SessionFiles }) {
  const { t } = useT();
  const level = features.feedbackLevel !== "off";
  const have = new Set(serverTools.map((tool) => tool.name));
  const toolRows = [...serverTools, ...(have.has("web_search") ? [] : [{ name: "web_search", description: t("chat.tools.noSearch") }])];
  return (
    <>
      <fieldset>
        <legend>{t("chat.tools")}</legend>
        {toolRows.map((tool) => (
          <Check key={tool.name} label={tool.name} hint={tool.description} checked={have.has(tool.name) && !!features.tools[tool.name]} disabled={!have.has(tool.name)} onChange={(v) => patch({ tools: { ...features.tools, [tool.name]: v } })} />
        ))}
        <label className="kd-field" title={t("chat.maxToolIterations.hint")}>
          {t("chat.maxToolIterations")}{" "}
          <input type="number" min={1} max={1000} step={1} value={features.maxToolIterations} placeholder={defaultIterations?.toString()} onChange={(e) => patch({ maxToolIterations: e.target.value })} />
        </label>
        <label className="kd-field" title={t("chat.turnTimeout.hint")}>
          {t("chat.turnTimeout")}{" "}
          <input type="number" min={1} max={1440} step={1} value={features.turnTimeoutMinutes} placeholder={defaultTimeout?.toString()} onChange={(e) => patch({ turnTimeoutMinutes: e.target.value })} />
        </label>
        <Check label={t("chat.goldfish")} hint={t("chat.goldfish.hint")} checked={features.goldfishMemory} onChange={(v) => patch({ goldfishMemory: v })} />
      </fieldset>
      <fieldset>
        <legend>{t("chat.toolsView")}</legend>
        <label className="kd-check">
          {t("chat.feedbackLevel")}{" "}
          <select value={features.feedbackLevel} onChange={(e) => patch({ feedbackLevel: e.target.value as Features["feedbackLevel"] })}>
            <option value="off">{t("chat.feedbackLevel.off")}</option>
            <option value="minimal">minimal</option>
            <option value="normal">normal</option>
            <option value="detailed">detailed</option>
          </select>
        </label>
        <Check label={t("chat.showToolCalls")} hint="showToolCalls" checked={level ? features.feedbackLevel !== "minimal" : features.showToolCalls} disabled={level} onChange={(v) => patch({ showToolCalls: v })} />
        <Check label={t("chat.toolInspector")} hint={t("chat.toolInspector.hint")} checked={level ? features.feedbackLevel === "detailed" : features.toolInspector} disabled={level} onChange={(v) => patch({ toolInspector: v })} />
        <Check label={t("chat.showThinking")} hint="showThinking" checked={level ? features.feedbackLevel === "detailed" : features.showThinking} disabled={level} onChange={(v) => patch({ showThinking: v })} />
      </fieldset>
      <fieldset>
        <legend>{t("chat.input")}</legend>
        <Check label={t("chat.attachments")} hint={t("chat.attachments.hint")} checked={features.attachments} onChange={(v) => patch({ attachments: v })} />
        <Check label={t("chat.modelPicker")} hint={t("chat.modelPicker.hint")} checked={features.modelPicker} onChange={(v) => patch({ modelPicker: v })} />
        <Check label={t("chat.reasoningPicker")} hint={t("chat.reasoningPicker.hint")} checked={features.reasoningPicker} onChange={(v) => patch({ reasoningPicker: v })} />
      </fieldset>
      <fieldset>
        <legend>{t("chat.display")}</legend>
        <Check label="Markdown" hint={t("chat.markdown.hint")} checked={features.markdown} onChange={(v) => patch({ markdown: v })} />
        <Check label="Mermaid" checked={features.mermaid} disabled={!features.markdown} onChange={(v) => patch({ mermaid: v })} />
        <Check label={t("chat.mermaidToolbar")} hint={t("chat.mermaidToolbar.hint")} checked={features.mermaidToolbar} disabled={!features.markdown || !features.mermaid} onChange={(v) => patch({ mermaidToolbar: v })} />
        <label className="kd-check" title={t("chat.mermaidTheme.hint")}>
          {t("chat.mermaidTheme")}{" "}
          <select value={features.mermaidTheme} disabled={!features.markdown || !features.mermaid} onChange={(e) => patch({ mermaidTheme: e.target.value as MermaidThemeName })} aria-label={t("chat.mermaidTheme.aria")}>
            {MERMAID_THEME_OPTIONS.map(([v, l]) => <option key={v} value={v}>{t(l)}</option>)}
          </select>
        </label>
        <label className="kd-check" title={t("chat.mermaidPattern.hint")}>
          {t("chat.mermaidPattern")}{" "}
          <select value={features.mermaidPattern} disabled={!features.markdown || !features.mermaid} onChange={(e) => patch({ mermaidPattern: e.target.value as MermaidPattern })} aria-label={t("chat.mermaidPattern.aria")}>
            <option value="none">{t("chat.pattern.none")}</option>
            <option value="dots">{t("chat.pattern.dots")}</option>
            <option value="grid">{t("chat.pattern.grid")}</option>
          </select>
        </label>
        <Check label={t("chat.pngTransparent")} hint={t("chat.pngTransparent.hint")} checked={features.mermaidPngTransparent} disabled={!features.markdown || !features.mermaid} onChange={(v) => patch({ mermaidPngTransparent: v })} />
        <Check label={t("chat.codeHighlight")} checked={features.codeHighlight} disabled={!features.markdown} onChange={(v) => patch({ codeHighlight: v })} />
        <Check label={t("chat.prettyJson")} hint={t("chat.prettyJson.hint")} checked={features.prettyJson} disabled={!features.markdown} onChange={(v) => patch({ prettyJson: v })} />
        <label className="kd-check" title={t("chat.codeMaxHeight.hint")}>
          {t("chat.codeMaxHeight")}{" "}
          <select value={features.codeMaxHeight} disabled={!features.markdown} onChange={(e) => patch({ codeMaxHeight: e.target.value })} aria-label={t("chat.codeMaxHeight.aria")}>
            <option value="16rem">16rem</option>
            <option value="24rem">24rem</option>
            <option value="60vh">60vh</option>
            <option value="none">{t("chat.codeMaxHeight.none")}</option>
          </select>
        </label>
        <Check label={t("chat.customLabels")} hint={t("chat.customLabels.hint")} checked={features.customLabels} onChange={(v) => patch({ customLabels: v })} />
        <Check label={t("chat.customEmptyState")} hint="emptyState" checked={features.customEmptyState} onChange={(v) => patch({ customEmptyState: v })} />
      </fieldset>
      <FilesList files={files} />
      <div className="kd-actions kd-actions--pinned">
        <button type="button" onClick={onNew}><IconPlus />{t("chat.newConversation")}</button>
        <button type="button" onClick={reset}><IconReset />{t("chat.defaults")}</button>
      </div>
    </>
  );
}
