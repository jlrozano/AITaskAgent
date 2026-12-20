// @vitest-environment jsdom
// Bloques de código del markdown: formato al cerrarse (JSON, XML de una línea), alto máximo, copiar lo que se ve y ampliar.
import { afterEach, describe, expect, it, vi } from "vitest";
import { act, cleanup, fireEvent, render, screen, waitFor } from "@testing-library/react";
import { MessageList, defaultLabels, type ChatMessage, type MarkdownOptions, type RendererContext } from "../src/index.ts";
import { formatCode, indentXml, prettyJson } from "../src/codeFormat.ts";

afterEach(cleanup);

describe("prettyJson", () => {
  it("objeto o array en una línea: sangría de 2 espacios", () => {
    expect(prettyJson('{"a":1,"b":[true,null,"x"]}')).toBe('{\n  "a": 1,\n  "b": [\n    true,\n    null,\n    "x"\n  ]\n}');
    expect(prettyJson('[{"a":"b c"}]')).toBe('[\n  {\n    "a": "b c"\n  }\n]');
  });
  it("sin pérdida o nada: números que se redondearían, escapes, inválido, escalares y lo ya formateado se dejan", () => {
    expect(prettyJson('{"id":12345678901234567890}')).toBeNull();
    expect(prettyJson('{"p":1.50}')).toBeNull();
    expect(prettyJson('{"s":"' + String.fromCharCode(92) + 'u00e9"}')).toBeNull();
    expect(prettyJson('{"a":1,')).toBeNull();
    expect(prettyJson('"texto"')).toBeNull();
    expect(prettyJson('{\n  "a": 1\n}')).toBeNull();
  });
});

describe("indentXml", () => {
  it("XML bien formado en una línea: un elemento por línea, el texto junto a su etiqueta", () => {
    expect(indentXml('<?xml version="1.0"?><a x="1>2"><b>t</b><c/><!-- n --></a>')).toBe('<?xml version="1.0"?>\n<a x="1>2">\n  <b>t</b>\n  <c/>\n  <!-- n -->\n</a>');
  });
  it("contenido mixto, mal formado o ya en varias líneas: tal cual", () => {
    expect(indentXml("<p>hola <b>mundo</b></p>")).toBeNull();
    expect(indentXml("<a><b></a>")).toBeNull();
    expect(indentXml("<a>\n<b/></a>")).toBeNull();
  });
  it("formatCode: JSON y XML según opciones; HTML y CSS no se tocan", () => {
    expect(formatCode('{"a":1}', "json")).toBe('{\n  "a": 1\n}');
    expect(formatCode('{"a":1}', "json", { prettyJson: false })).toBe('{"a":1}');
    expect(formatCode("<a><b/></a>", "xml", { prettyXml: false })).toBe("<a><b/></a>");
    expect(formatCode("<div><p>x</p></div>", "html")).toBe("<div><p>x</p></div>");
    expect(formatCode("a{b:c}", "css")).toBe("a{b:c}");
  });
});

  const ctx = (markdown: MarkdownOptions): RendererContext => ({ labels: defaultLabels, busy: false, applyProposal: vi.fn(), discardProposal: vi.fn(), answerQuestion: vi.fn(), markdown });
  
const msg = (text: string, status: ChatMessage["status"] = "done"): ChatMessage => ({ id: "m", role: "assistant", status, parts: [{ type: "text", id: "t", text }] });
const long = Array.from({ length: 20 }, (_, i) => `.c${i} { gap: ${i}px; }`).join("\n");

describe("bloques de código en el chat", () => {
  it("JSON cerrado: se muestra con sangría y copiar copia lo que se ve", async () => {
    const writeText = vi.fn(async () => undefined);
    Object.defineProperty(navigator, "clipboard", { value: { writeText }, configurable: true });
    render(<MessageList messages={[msg('Datos:\n\n```json\n{"a":1,"b":2}\n```\n')]} ctx={ctx({})} />);
    const block = await screen.findByTestId("code-block");
    expect(block.dataset.formatted).toBe("true");
    expect(block.textContent).toContain('"a": 1');
    await act(async () => fireEvent.click(screen.getByTestId("code-copy")));
    expect(writeText).toHaveBeenCalledWith('{\n  "a": 1,\n  "b": 2\n}');
    expect(screen.getByTestId("code-copy").textContent).toBe(defaultLabels.copied);
  });

  it("prettyJson: false lo deja como llegó", async () => {
    render(<MessageList messages={[msg('```json\n{"a":1}\n```\n')]} ctx={ctx({ prettyJson: false })} />);
    const block = await screen.findByTestId("code-block");
    expect(block.dataset.formatted).toBeUndefined();
  });

  it("streaming: el bloque sin cerrar no se formatea ni tiene botones; al cerrarse, sí", async () => {
    const partial = 'x\n\n```json\n{"a":1}';
    const { rerender } = render(<MessageList messages={[msg(partial, "streaming")]} ctx={ctx({})} />);
    const block = await screen.findByTestId("code-block");
    expect(block.dataset.formatted).toBeUndefined();
    expect(screen.queryByTestId("code-copy")).toBeNull();
    rerender(<MessageList messages={[msg(partial + "\n```\n")]} ctx={ctx({})} />);
    await waitFor(() => expect(screen.getByTestId("code-block").dataset.formatted).toBe("true"));
  });

  it("alto máximo: codeMaxHeight pasa a --atc-code-max-height y Streamdown no fija los 400px en línea", async () => {
    const { container } = render(<MessageList messages={[msg("```css\n" + long + "\n```\n")]} ctx={ctx({ codeMaxHeight: 200 })} />);
    await screen.findByTestId("code-block");
    expect((container.querySelector(".atc-md") as HTMLElement).style.getPropertyValue("--atc-code-max-height")).toBe("200px");
    expect((container.querySelector("[data-streamdown='code-block-body']") as HTMLElement).style.maxHeight).toBe("");
  });

  it("tablas: Streamdown no fija sus 300px en línea (el kit no trae el overflow-y-auto de Tailwind y la tabla pisaba el texto siguiente)", async () => {
    const rows = Array.from({ length: 30 }, (_, i) => `| ${i} | fila ${i} |`).join("\n");
    const { container } = render(<MessageList messages={[msg("| n | texto |\n|---|---|\n" + rows + "\n\nDespués de la tabla.")]} ctx={ctx({})} />);
    await waitFor(() => expect(container.querySelector("[data-streamdown='table']")).not.toBeNull());
    const box = container.querySelector("[data-streamdown='table']")!.parentElement as HTMLElement;
    expect(box.style.maxHeight).toBe("");
  });

  it("bloques largos: «Ampliar» abre la modal del kit con el código; Esc cierra", async () => {
    render(<MessageList messages={[msg("```css\n" + long + "\n```\n")]} ctx={ctx({})} />);
    fireEvent.click(await screen.findByTestId("code-expand"));
    const dialog = screen.getByTestId("code-fullscreen");
    expect(dialog.textContent).toContain(".c19");
    fireEvent.keyDown(document, { key: "Escape" });
    expect(screen.queryByTestId("code-fullscreen")).toBeNull();
  });

  it("bloques cortos sin «Ampliar»; el código en línea no pasa por el bloque del kit", async () => {
    render(<MessageList messages={[msg("Usa `x`.\n\n```bash\nls\n```\n")]} ctx={ctx({})} />);
    await screen.findByTestId("code-block");
    expect(screen.queryByTestId("code-expand")).toBeNull();
    expect(screen.getAllByTestId("code-block")).toHaveLength(1);
  });
});
