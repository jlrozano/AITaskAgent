import { useState, type ReactNode } from "react";
// Kit 2: chat (chat-protocol/1). Kit 1: llm-config editor (llm-config-protocol/2). Both come from their source by alias (vite.config.ts).
import { createHttpClient, LlmConfigEditor } from "@jlrozano/aitaskagent-llm-config";
import "@jlrozano/aitaskagent-chat/chat.css";
import "@jlrozano/aitaskagent-llm-config/llm-config.css";
import { ChatDemo } from "./ChatDemo.tsx";
import { AgentsDemo } from "./AgentsDemo.tsx";
import { InvocationSettings } from "./InvocationSettings.tsx";
import { IconAgents, IconChat, IconSliders } from "./icons.tsx";
import { LANGS } from "./i18n/index.ts";
import { useT } from "./i18n/react.tsx";
import { llmConfigLabelsFor } from "./i18n/kitLabels.ts";
import { languageHeaders } from "./api.ts";

const configClient = createHttpClient({ baseUrl: "/api/llm-config", headers: languageHeaders });

type Tab = "chat" | "config" | "agents";

/** `?tab=agents` (or `config`) opens that tab directly. */
function initialTab(): Tab {
  const t = new URLSearchParams(window.location.search).get("tab");
  return t === "agents" || t === "config" ? t : "chat";
}

export function App() {
  const { t, lang, setLang } = useT();
  const [tab, setTab] = useState<Tab>(initialTab);
  // The agents tab opens a long SSE when it mounts: it is mounted on its first visit and, like the others, stays mounted.
  const [agentsOpened, setAgentsOpened] = useState(tab === "agents");
  const select = (t: Tab) => {
    setTab(t);
    if (t === "agents") setAgentsOpened(true);
  };
  const tabs: { id: Tab; label: string; icon: ReactNode }[] = [
    { id: "chat", label: t("app.tab.chat"), icon: <IconChat /> },
    { id: "config", label: t("app.tab.config"), icon: <IconSliders /> },
    { id: "agents", label: t("app.tab.agents"), icon: <IconAgents /> },
  ];
  return (
    <div className="app">
      <header className="app-bar">
        <span className="app-brand"><span className="app-brand__mark" aria-hidden="true" />KitsDemo</span>
        <nav className="app-tabs" role="tablist" aria-label={t("app.sections")}>
          {tabs.map((t) => (
            <button key={t.id} role="tab" aria-selected={tab === t.id} onClick={() => select(t.id)}>{t.icon}{t.label}</button>
          ))}
        </nav>
        <div className="app-lang" role="group" aria-label={t("app.language")} title={t("app.language")}>
          {LANGS.map((l) => (
            <button key={l} type="button" lang={l} aria-pressed={lang === l} onClick={() => setLang(l)} title={t(l === "en" ? "app.language.en" : "app.language.es")}>
              {l.toUpperCase()}
            </button>
          ))}
        </div>
      </header>
      {/* All three stay mounted: switching tab keeps the conversation. The chat uses the default profile saved in the config tab. */}
      <main className="app-main">
        <section className="app-pane" hidden={tab !== "chat"}><ChatDemo /></section>
        <section className="app-pane app-pane--scroll" hidden={tab !== "config"}><div className="app-config"><InvocationSettings active={tab === "config"} models={<LlmConfigEditor client={configClient} labels={llmConfigLabelsFor(lang)} />} /></div></section>
        <section className="app-pane" hidden={tab !== "agents"}>{agentsOpened && <AgentsDemo />}</section>
      </main>
    </div>
  );
}
