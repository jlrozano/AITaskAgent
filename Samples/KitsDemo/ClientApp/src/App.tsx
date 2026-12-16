import { useState } from "react";
// Kit 2: chat (chat-protocol/1). Kit 1: llm-config editor (llm-config-protocol/1). Both come from their source by alias (vite.config.ts).
import { createHttpClient, LlmConfigEditor } from "@aitaskagent/llm-config";
import "@aitaskagent/chat/chat.css";
import "@aitaskagent/llm-config/llm-config.css";
import { ChatDemo } from "./ChatDemo.tsx";

const configClient = createHttpClient({ baseUrl: "/api/llm-config" });

export function App() {
  const [tab, setTab] = useState<"chat" | "config">("chat");
  return (
    <main className="app">
      <h1>KitsDemo</h1>
      <nav className="app__tabs" role="tablist">
        <button role="tab" aria-selected={tab === "chat"} onClick={() => setTab("chat")}>Chat</button>
        <button role="tab" aria-selected={tab === "config"} onClick={() => setTab("config")}>Configuración</button>
      </nav>
      {/* Both stay mounted: switching tab keeps the conversation. The chat uses the default role saved in the other tab. */}
      <section hidden={tab !== "chat"}><ChatDemo /></section>
      <section hidden={tab !== "config"}><LlmConfigEditor client={configClient} /></section>
    </main>
  );
}
