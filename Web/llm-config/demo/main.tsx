// Página de demo: monta el editor contra el mock (`npm run demo`). El selector de tema fija data-theme como haría un anfitrión.
import { StrictMode, useEffect, useState } from "react";
import { createRoot } from "react-dom/client";
import { createHttpClient, LlmConfigEditor } from "../src/index.ts";
import "../src/llm-config.css";
import "./demo.css";

const client = createHttpClient({ baseUrl: "/api/llm-config" });

function Demo() {
  const [theme, setTheme] = useState<"auto" | "light" | "dark">("auto");
  const [saves, setSaves] = useState(0);
  useEffect(() => {
    if (theme === "auto") document.documentElement.removeAttribute("data-theme");
    else document.documentElement.setAttribute("data-theme", theme);
  }, [theme]);
  return (
    <main className="demo">
      <header className="demo__head">
        <h1>Configuración LLM</h1>
        <label>
          Tema{" "}
          <select value={theme} onChange={(e) => setTheme(e.target.value as typeof theme)}>
            <option value="auto">Automático</option>
            <option value="light">Claro</option>
            <option value="dark">Oscuro</option>
          </select>
        </label>
        <span className="demo__saves">{saves > 0 ? `Guardados: ${saves}` : ""}</span>
      </header>
      <LlmConfigEditor client={client} onSaved={() => setSaves((n) => n + 1)} />
    </main>
  );
}

createRoot(document.getElementById("root")!).render(
  <StrictMode>
    <Demo />
  </StrictMode>,
);
