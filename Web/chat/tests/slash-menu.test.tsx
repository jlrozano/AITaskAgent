// @vitest-environment jsdom
// Menú `/` del cuadro de mensaje (prop `slashEntries` de ChatView): se abre al escribir `/` al principio, filtra por prefijo y
// por texto, se maneja con el teclado y el ratón, inserta `/nombre ` y sin la prop no cambia nada.
import { afterEach, describe, expect, it, vi } from "vitest";
import { readFileSync } from "node:fs";
import { resolve } from "node:path";
import { useState } from "react";
import { cleanup, fireEvent, render, screen } from "@testing-library/react";
import { ChatClient, ChatView, labelsEs, filterSlashEntries, SLASH_SECTION_LIMIT, useChat, useSlashMenu, type AnswerRequest, type ChatComposerApi, type MessageRequest, type ServerEvent, type SlashEntry } from "../src/index.ts";

class RecordingClient extends ChatClient {
  sent: string[] = [];
  constructor() {
    super({ baseUrl: "" });
  }
  override async send(request: MessageRequest | AnswerRequest, _onEvent: (e: ServerEvent) => void): Promise<void> {
    if ("text" in request && typeof request.text === "string") this.sent.push(request.text);
  }
}

const entries: SlashEntry[] = [
  { kind: "command", name: "help", description: "Lista los comandos y las skills." },
  { kind: "command", name: "create-agent", description: "Crea un agente a partir de una descripción.", usage: "/create-agent <qué debe hacer>" },
  { kind: "command", name: "delete-agent", description: "Quita un agente de la biblioteca.", usage: "/delete-agent <nombre>" },
  { kind: "skill", name: "excalidraw-diagrams", description: "Devuelve un diagrama de Excalidraw.", usage: "/excalidraw-diagrams <qué dibujar>" },
];

function App({ client, ...props }: Partial<Parameters<typeof ChatView>[0]> & { client?: ChatClient }) {
  const chat = useChat({ client: client ?? new RecordingClient() });
  return <ChatView chat={chat} labels={labelsEs} {...props} />;
}

const box = () => screen.getByRole("combobox") as HTMLTextAreaElement;
const type = (text: string) => fireEvent.change(box(), { target: { value: text } });
const options = () => screen.queryAllByRole("option");
const names = () => options().filter((o) => o.querySelector(".atc-slash-name")).map((o) => o.querySelector(".atc-slash-name")!.textContent);
const headers = () => [...document.querySelectorAll(".atc-slash-header")].map((h) => h.textContent);
const subheaders = () => [...document.querySelectorAll(".atc-slash-subheader")].map((h) => h.textContent);
const moreRows = () => [...document.querySelectorAll<HTMLElement>(".atc-slash-more")];
const active = () => options().find((o) => o.getAttribute("aria-selected") === "true")!;
const many = (kind: string, n: number, prefix = kind, group?: string): SlashEntry[] => Array.from({ length: n }, (_, i) => ({ kind, name: `${prefix}${i + 1}`, description: `Descripción ${prefix} ${i + 1}`, group }));
const key = (k: string, init: Partial<KeyboardEventInit> = {}) => fireEvent.keyDown(box(), { key: k, ...init });

afterEach(() => {
  cleanup();
  vi.restoreAllMocks();
});

describe("filterSlashEntries", () => {
  it("pone primero los que empiezan por lo escrito y después los que lo contienen en el nombre o la descripción", () => {
    expect(filterSlashEntries(entries, "").map((e) => e.name)).toEqual(["help", "create-agent", "delete-agent", "excalidraw-diagrams"]);
    expect(filterSlashEntries(entries, "de").map((e) => e.name)).toEqual(["delete-agent", "create-agent", "excalidraw-diagrams"]);
    // Sin mayúsculas ni acentos.
    expect(filterSlashEntries(entries, "DESCRIPCION").map((e) => e.name)).toEqual(["create-agent"]);
    expect(filterSlashEntries(entries, "zzz")).toEqual([]);
  });
});

describe("ChatView: prop slashEntries", () => {
  it("sin la prop el cuadro es el de siempre: sin combobox ni menú al escribir /", () => {
    render(<App />);
    const area = screen.getByRole("textbox", { name: labelsEs.placeholder });
    fireEvent.change(area, { target: { value: "/" } });
    expect(screen.queryByRole("listbox")).toBeNull();
    expect(area.getAttribute("aria-expanded")).toBeNull();
  });

  it("se abre con / al principio, con distintivo de tipo y pista de uso, y se cierra al pasar a los argumentos", () => {
    render(<App slashEntries={entries} />);
    expect(box().getAttribute("aria-expanded")).toBe("false");
    type("hola /");
    expect(screen.queryByRole("listbox")).toBeNull();

    type("/");
    const list = screen.getByRole("listbox", { name: labelsEs.slashMenu });
    expect(box().getAttribute("aria-expanded")).toBe("true");
    expect(box().getAttribute("aria-controls")).toBe(list.id);
    expect(names()).toEqual(["/help", "/create-agent", "/delete-agent", "/excalidraw-diagrams"]);
    const skill = options()[3]!;
    // La sección ya dice la clase: comandos y skills no llevan distintivo propio.
    expect(skill.querySelector(".atc-slash-kind")).toBeNull();
    expect(headers()).toEqual([labelsEs.slashSectionCommands, labelsEs.slashSectionSkills]);
    expect(skill.querySelector(".atc-slash-usage")!.textContent).toBe("/excalidraw-diagrams <qué dibujar>");

    type("/create-agent algo");
    expect(screen.queryByRole("listbox")).toBeNull();
  });

  it("filtra mientras se escribe el nombre y avisa cuando nada coincide", () => {
    render(<App slashEntries={entries} />);
    type("/ex");
    expect(names()).toEqual(["/excalidraw-diagrams"]);
    type("/agente");
    expect(names()).toEqual(["/create-agent", "/delete-agent"]);
    type("/foo");
    expect(options()).toHaveLength(0);
    expect(screen.getByRole("status").textContent).toBe(labelsEs.slashNoMatch);
  });

  it("↑/↓ mueven la selección (con vuelta) y la anuncian con aria-activedescendant; Enter inserta /nombre sin enviar", () => {
    const client = new RecordingClient();
    render(<App client={client} slashEntries={entries} />);
    type("/");
    expect(options()[0]!.getAttribute("aria-selected")).toBe("true");
    expect(box().getAttribute("aria-activedescendant")).toBe(options()[0]!.id);
    key("ArrowDown");
    key("ArrowDown");
    expect(options()[2]!.getAttribute("aria-selected")).toBe("true");
    expect(box().getAttribute("aria-activedescendant")).toBe(options()[2]!.id);
    key("ArrowUp");
    key("ArrowUp");
    key("ArrowUp");
    expect(options()[3]!.getAttribute("aria-selected")).toBe("true");
    key("Enter");
    expect(box().value).toBe("/excalidraw-diagrams ");
    expect(screen.queryByRole("listbox")).toBeNull();
    expect(client.sent).toEqual([]);
  });

  it("Tab también inserta, y con el menú cerrado Enter envía como siempre", async () => {
    const client = new RecordingClient();
    render(<App client={client} slashEntries={entries} />);
    type("/he");
    key("Tab");
    expect(box().value).toBe("/help ");
    key("Enter");
    await vi.waitFor(() => expect(client.sent).toEqual(["/help"]));
  });

  it("con el nombre ya completo, Enter envía tal cual (un comando sin argumentos no pide dos Enter)", async () => {
    const client = new RecordingClient();
    render(<App client={client} slashEntries={entries} />);
    type("/help");
    expect(names()[0]).toBe("/help");
    key("Enter");
    await vi.waitFor(() => expect(client.sent).toEqual(["/help"]));
  });

  it("Esc cierra el menú y escribir lo vuelve a abrir; sin coincidencias Enter envía lo escrito", async () => {
    const client = new RecordingClient();
    render(<App client={client} slashEntries={entries} />);
    type("/de");
    key("Escape");
    expect(screen.queryByRole("listbox")).toBeNull();
    expect(box().getAttribute("aria-expanded")).toBe("false");
    type("/del");
    expect(names()).toEqual(["/delete-agent"]);

    type("/foo");
    key("Enter");
    await vi.waitFor(() => expect(client.sent).toEqual(["/foo"]));
  });

  it("con el ratón: pasar por encima selecciona y pulsar inserta sin quitar el foco al cuadro", () => {
    render(<App slashEntries={entries} />);
    box().focus();
    type("/");
    fireEvent.mouseMove(options()[1]!);
    expect(options()[1]!.getAttribute("aria-selected")).toBe("true");
    const down = fireEvent.mouseDown(options()[1]!);
    expect(down).toBe(false); // preventDefault: el foco sigue en el cuadro.
    expect(box().value).toBe("/create-agent ");
    expect(document.activeElement).toBe(box());
  });

  it("con la lista vacía no abre nada", () => {
    render(<App slashEntries={[]} />);
    type("/");
    expect(screen.queryByRole("listbox")).toBeNull();
  });

  it("Esc solo vale para el texto de ese momento: cambiarlo y volver a él abre el menú otra vez", () => {
    render(<App slashEntries={entries} />);
    type("/de");
    key("Escape");
    expect(screen.queryByRole("listbox")).toBeNull();
    type("/d");
    type("/de");
    expect(names()).toEqual(["/delete-agent", "/create-agent", "/excalidraw-diagrams"]);
  });

  it("el Esc que consume el menú no llega a los manejadores del anfitrión; con el menú cerrado sí", () => {
    const outer = vi.fn();
    render(
      <div onKeyDown={(e) => e.key === "Escape" && outer()}>
        <App slashEntries={entries} />
      </div>,
    );
    type("/de");
    key("Escape");
    expect(outer).not.toHaveBeenCalled();
    key("Escape");
    expect(outer).toHaveBeenCalledTimes(1);
  });

  it("una región viva fija, presente antes de abrir el menú, anuncia cuántas entradas hay o que nada coincide", () => {
    render(<App slashEntries={entries} />);
    const status = screen.getByRole("status");
    expect(status.textContent).toBe("");
    type("/");
    expect(screen.getByRole("status")).toBe(status);
    expect(status.textContent).toBe("4 resultados");
    type("/ex");
    expect(status.textContent).toBe("1 resultado");
    type("/zzz");
    expect(status.textContent).toBe(labelsEs.slashNoMatch);
    type("hola");
    expect(status.textContent).toBe("");
  });

  it("una clase de entrada del anfitrión se pinta con su propio nombre", () => {
    render(<App slashEntries={[...entries, { kind: "prompt", name: "resumen", description: "Plantilla de resumen." }]} />);
    type("/res");
    const badge = options()[0]!.querySelector(".atc-slash-kind")!;
    expect([badge.textContent, badge.getAttribute("data-kind")]).toEqual(["prompt", "prompt"]);
  });

  it("un composer propio recibe las entradas y monta el mismo menú con useSlashMenu", async () => {
    const client = new RecordingClient();
    function MyComposer({ api }: { api: ChatComposerApi }) {
      const [text, setText] = useState("");
      const slash = useSlashMenu(api.slashEntries, text, setText, api.labels);
      return (
        <div style={{ position: "relative" }}>
          {slash.menu}
          <textarea
            {...slash.inputProps}
            aria-label="mío"
            value={text}
            onChange={(e) => setText(e.target.value)}
            onKeyDown={(e) => {
              if (slash.onKeyDown(e)) return;
              if (e.key === "Enter") {
                e.preventDefault();
                api.send(text);
              }
            }}
          />
        </div>
      );
    }
    render(<App client={client} slashEntries={entries} composer={(api) => <MyComposer api={api} />} />);
    type("/he");
    expect(names()).toEqual(["/help"]);
    key("Tab");
    expect(box().value).toBe("/help ");
    key("Enter");
    await vi.waitFor(() => expect(client.sent).toEqual(["/help"]));
  });
});

describe("menú /: secciones, subgrupos y tope por sección", () => {
  it("agrupa en secciones con cabecera (comandos, skills, agentes y después otras clases) sin mostrar las vacías", () => {
    const mixed: SlashEntry[] = [
      { kind: "prompt", name: "resumen", description: "Plantilla." },
      { kind: "agent", name: "analista", description: "Analiza." },
      { kind: "skill", name: "dibujar", description: "Dibuja." },
      { kind: "command", name: "help", description: "Ayuda." },
    ];
    render(<App slashEntries={mixed} />);
    type("/");
    expect(headers()).toEqual([labelsEs.slashSectionCommands, labelsEs.slashSectionSkills, labelsEs.slashSectionAgents, "prompt"]);
    expect(names()).toEqual(["/help", "/dibujar", "/analista", "/resumen"]);
    const groups = screen.getAllByRole("group");
    expect(groups).toHaveLength(4);
    expect(groups[0]!.getAttribute("aria-labelledby")).toBe(document.querySelector(".atc-slash-header")!.id);
    type("/dib");
    expect(headers()).toEqual([labelsEs.slashSectionSkills]);
  });

  it("los agentes se subagrupan por group: catálogo, biblioteca, conversación, otros por orden alfabético y sin grupo al final", () => {
    const agents: SlashEntry[] = [
      { kind: "agent", name: "sin-grupo", description: "x" },
      { kind: "agent", name: "zeta", description: "x", group: "zeta" },
      { kind: "agent", name: "conv", description: "x", group: "conversation" },
      { kind: "agent", name: "lib", description: "x", group: "library" },
      { kind: "agent", name: "alfa", description: "x", group: "alfa" },
      { kind: "agent", name: "cat", description: "x", group: "catalog" },
    ];
    render(<App slashEntries={agents} />);
    type("/");
    expect(subheaders()).toEqual([labelsEs.slashGroupCatalog, labelsEs.slashGroupLibrary, labelsEs.slashGroupConversation, "alfa", "zeta"]);
    // Son 6: el tope deja fuera la última (la sin grupo) hasta desplegar.
    expect(names()).toEqual(["/cat", "/lib", "/conv", "/alfa", "/zeta"]);
    fireEvent.mouseDown(moreRows()[0]!);
    expect(names()).toEqual(["/cat", "/lib", "/conv", "/alfa", "/zeta", "/sin-grupo"]);
  });

  it("enseña 5 entradas por sección y una fila «N más» que se despliega con el ratón; cambiar lo escrito la pliega", () => {
    render(<App slashEntries={[...many("command", 7, "cmd"), ...many("skill", 2, "sk")]} />);
    type("/");
    expect(SLASH_SECTION_LIMIT).toBe(5);
    expect(names()).toEqual(["/cmd1", "/cmd2", "/cmd3", "/cmd4", "/cmd5", "/sk1", "/sk2"]);
    const [more] = moreRows();
    expect(moreRows()).toHaveLength(1);
    expect(more!.textContent).toBe("2 más");
    expect(more!.getAttribute("role")).toBe("option");
    fireEvent.mouseDown(more!);
    expect(names()).toHaveLength(9);
    expect(box().value).toBe("/");
    expect(moreRows()[0]!.textContent).toBe(labelsEs.slashLess);
    fireEvent.mouseDown(moreRows()[0]!);
    expect(names()).toHaveLength(7);
    // Desplegada otra vez, escribir algo la vuelve a plegar.
    fireEvent.mouseDown(moreRows()[0]!);
    expect(names()).toHaveLength(9);
    type("/cmd");
    expect(names()).toHaveLength(5);
    expect(moreRows()[0]!.textContent).toBe("2 más");
  });

  it("el teclado llega a «N más» y Enter o Tab la despliegan (la selección queda en la primera entrada revelada); se olvida al cerrar", () => {
    render(<App slashEntries={[...many("command", 7, "cmd"), ...many("skill", 1, "sk")]} />);
    type("/");
    for (let i = 0; i < 5; i++) key("ArrowDown");
    expect(active()).toBe(moreRows()[0]);
    expect(box().getAttribute("aria-activedescendant")).toBe(moreRows()[0]!.id);
    key("Enter");
    expect(box().value).toBe("/");
    expect(names()).toHaveLength(8);
    expect(active().querySelector(".atc-slash-name")!.textContent).toBe("/cmd6");
    // Tab sobre «Mostrar menos» también la acciona.
    key("ArrowDown");
    key("ArrowDown");
    expect(active().getAttribute("data-action")).toBe("less");
    key("Tab");
    expect(names()).toHaveLength(6);
    expect(active()).toBe(moreRows()[0]);
    key("Enter");
    expect(names()).toHaveLength(8);
    key("Escape");
    type("");
    type("/");
    expect(names()).toHaveLength(6);
  });

  it("el texto filtra entre todas las entradas, también las que quedan tras el tope", () => {
    render(<App slashEntries={many("command", 8, "cmd")} />);
    type("/");
    expect(names()).toHaveLength(5);
    type("/cmd8");
    expect(names()).toEqual(["/cmd8"]);
    expect(moreRows()).toHaveLength(0);
    type("/cmd");
    expect(names()).toHaveLength(5);
    expect(moreRows()[0]!.textContent).toBe("3 más");
  });

  it("↑/↓ recorren todas las filas seleccionables en orden visual, con vuelta, sin pararse en las cabeceras", () => {
    const mixed: SlashEntry[] = [...many("skill", 1, "sk"), ...many("command", 2, "cmd"), ...many("agent", 1, "ag", "library")];
    render(<App slashEntries={mixed} />);
    type("/");
    const seen: (string | null)[] = [];
    for (let i = 0; i < 4; i++) {
      seen.push(active().querySelector(".atc-slash-name")!.textContent);
      key("ArrowDown");
    }
    expect(seen).toEqual(["/cmd1", "/cmd2", "/sk1", "/ag1"]);
    expect(active().querySelector(".atc-slash-name")!.textContent).toBe("/cmd1");
    key("ArrowUp");
    expect(active().querySelector(".atc-slash-name")!.textContent).toBe("/ag1");
    key("Enter");
    expect(box().value).toBe("/ag1 ");
  });

  it("con el nombre completo de una entrada tras el tope, Enter la envía tal cual", async () => {
    const client = new RecordingClient();
    render(<App client={client} slashEntries={many("command", 8, "cmd")} />);
    type("/cmd8");
    key("Enter");
    await vi.waitFor(() => expect(client.sent).toEqual(["/cmd8"]));
  });

  it("la región viva cuenta las entradas que coinciden, no las visibles", () => {
    render(<App slashEntries={many("command", 8, "cmd")} />);
    type("/");
    expect(screen.getByRole("status").textContent).toBe("8 resultados");
    expect(names()).toHaveLength(5);
  });

  it("un composer propio puede cambiar el tope con las opciones de useSlashMenu", () => {
    function MyComposer({ api }: { api: ChatComposerApi }) {
      const [text, setText] = useState("");
      const slash = useSlashMenu(api.slashEntries, text, setText, api.labels, { sectionLimit: 2 });
      return (
        <div style={{ position: "relative" }}>
          {slash.menu}
          <textarea {...slash.inputProps} aria-label="mío" value={text} onChange={(e) => setText(e.target.value)} onKeyDown={(e) => void slash.onKeyDown(e)} />
        </div>
      );
    }
    render(<App slashEntries={many("command", 4, "cmd")} composer={(api) => <MyComposer api={api} />} />);
    type("/");
    expect(names()).toEqual(["/cmd1", "/cmd2"]);
    expect(moreRows()[0]!.textContent).toBe("2 más");
  });
});

describe("chat.css: variables del anfitrión", () => {
  const css = readFileSync(resolve(import.meta.dirname, "../src/chat.css"), "utf8");

  it("el menú / no declara las --atc-slash-* (las taparía); las usa con su valor por defecto privado", () => {
    expect(css).not.toMatch(/--atc-slash-[a-z]+:/);
    expect(css).toMatch(/background: var\(--atc-slash-bg, var\(--_atc-slash-bg\)\)/);
    expect(css).toMatch(/\.atc-slash-kind \{[^}]*var\(--atc-slash-other,/);
    expect(css).toMatch(/--_atc-slash-agent: #[0-9a-f]+;[^}]*\}/);
    expect(css.match(/--_atc-slash-agent: /g)).toHaveLength(3);
  });

  it("la línea entre dos turnos del asistente va fuera de la caja: no le quita las esquinas", () => {
    const rule = /\.atc-message\.atc-assistant \+ \.atc-message\.atc-assistant \{[^}]*\}/.exec(css)![0];
    expect(rule).not.toMatch(/border-radius|border-top/);
    expect(css).toMatch(/\.atc-message\.atc-assistant \+ \.atc-message\.atc-assistant::before \{[^}]*border-top: 1px solid var\(--atc-turn-divider/);
  });
});
