// @vitest-environment jsdom
// Visor de diagramas Excalidraw: bloque válido -> SVG; incompleto o inválido -> código; descarga con nombre; opción para desactivarlo.
import { afterEach, describe, expect, it, vi } from "vitest";
import { act, cleanup, fireEvent, render, screen } from "@testing-library/react";
import { MessageList, defaultLabels, type ChatMessage, type MarkdownOptions, type RendererContext } from "../src/index.ts";
import { diagramFileName, parseScene, titleFromMeta } from "../src/excalidrawScene.ts";

afterEach(cleanup);

const scene = {
  type: "excalidraw",
  version: 2,
  elements: [
    { id: "a", type: "rectangle", x: 0, y: 0, width: 180, height: 80, strokeColor: "#1e1e1e", backgroundColor: "#a5d8ff", roundness: { type: 3 }, boundElements: [{ id: "ta", type: "text" }] },
    { id: "ta", type: "text", x: 10, y: 30, width: 160, height: 25, text: "Alta de cliente", originalText: "Alta de cliente", fontSize: 20, fontFamily: 1, textAlign: "center", verticalAlign: "middle", containerId: "a" },
    { id: "b", type: "diamond", x: 300, y: 0, width: 120, height: 80, backgroundColor: "#ffec99" },
    { id: "ar", type: "arrow", x: 188, y: 40, width: 104, height: 0, points: [[0, 0], [104, 0]], endArrowhead: "arrow" },
    { id: "gone", type: "ellipse", x: 0, y: 200, width: 10, height: 10, isDeleted: true },
  ],
  appState: { viewBackgroundColor: "#ffffff" },
};
const json = JSON.stringify(scene);

const ctx = (markdown: MarkdownOptions = {}): RendererContext => ({ labels: defaultLabels, busy: false, applyProposal: vi.fn(), discardProposal: vi.fn(), answerQuestion: vi.fn(), markdown });
const msg = (text: string, status: ChatMessage["status"] = "done"): ChatMessage => ({ id: "m", role: "assistant", status, parts: [{ type: "text", id: "t", text }] });
const fence = (lang: string, body: string) => `Mira:\n\n\`\`\`${lang}\n${body}\n\`\`\`\n`;

describe("lectura de escenas", () => {
  it("parseScene: válida; descarta los eliminados; rechaza JSON roto, otro JSON y escenas vacías", () => {
    const p = parseScene(json)!;
    expect(p.scene.elements.map((e) => e.id)).toEqual(["a", "ta", "b", "ar"]);
    expect(p.json).toContain('\n  "type": "excalidraw"');
    expect(parseScene(json.slice(0, 80))).toBeNull();
    expect(parseScene('{"a":1}')).toBeNull();
    expect(parseScene('{"type":"excalidraw","elements":[]}')).toBeNull();
    expect(parseScene('{"type":"excalidraw","elements":[{"type":"ellipse","x":0,"y":0,"isDeleted":true}]}')).toBeNull();
  });
  it("titleFromMeta y diagramFileName", () => {
    expect(titleFromMeta("title=flujo.excalidraw")).toBe("flujo.excalidraw");
    expect(titleFromMeta('title="mi flujo.excalidraw" x=1')).toBe("mi flujo.excalidraw");
    expect(titleFromMeta("")).toBeUndefined();
    expect(diagramFileName("flujo")).toBe("flujo.excalidraw");
    expect(diagramFileName("../../etc/passwd")).toBe("etc-passwd.excalidraw");
    expect(diagramFileName("a.json")).toBe("a.excalidraw");
    expect(diagramFileName(undefined)).toBe("diagram.excalidraw");
  });
});

describe("diagramas Excalidraw en el chat", () => {
  it("```excalidraw cerrado: SVG con las formas y el texto; sin bloque de código", async () => {
    render(<MessageList messages={[msg(fence("excalidraw", json))]} ctx={ctx()} />);
    const svg = await screen.findByTestId("excalidraw-svg");
    expect(svg.querySelectorAll("rect").length).toBe(1);
    expect(svg.querySelectorAll("path").length).toBeGreaterThanOrEqual(3); // rombo + flecha + punta
    expect(svg.textContent).toContain("Alta de cliente");
    expect(screen.queryByTestId("code-block")).toBeNull();
    expect(screen.getByTestId("excalidraw-block").dataset.file).toBe("diagram.excalidraw");
  });

  it("```json con una escena también se pinta; un JSON cualquiera sigue siendo código", async () => {
    render(<MessageList messages={[msg(fence("json", json))]} ctx={ctx()} />);
    expect(await screen.findByTestId("excalidraw-svg")).toBeTruthy();
    cleanup();
    render(<MessageList messages={[msg(fence("json", '{"a":1}'))]} ctx={ctx()} />);
    expect(await screen.findByTestId("code-block")).toBeTruthy();
    expect(screen.queryByTestId("excalidraw-block")).toBeNull();
  });

  it("incompleto (streaming) o inválido: bloque de código normal y sin errores en consola", async () => {
    const err = vi.spyOn(console, "error").mockImplementation(() => undefined);
    const warn = vi.spyOn(console, "warn").mockImplementation(() => undefined);
    render(<MessageList messages={[msg(`Mira:\n\n\`\`\`excalidraw\n${json.slice(0, 120)}`, "streaming")]} ctx={ctx()} />);
    expect(await screen.findByTestId("code-block")).toBeTruthy();
    expect(screen.queryByTestId("excalidraw-block")).toBeNull();
    cleanup();
    render(<MessageList messages={[msg(fence("excalidraw", json.slice(0, 120)))]} ctx={ctx()} />);
    expect(await screen.findByTestId("code-block")).toBeTruthy();
    expect(screen.queryByTestId("excalidraw-block")).toBeNull();
    expect(err).not.toHaveBeenCalled();
    expect(warn).not.toHaveBeenCalled();
    err.mockRestore();
    warn.mockRestore();
  });

  it("`excalidraw: false` lo deja como código", async () => {
    render(<MessageList messages={[msg(fence("excalidraw", json))]} ctx={ctx({ excalidraw: false })} />);
    expect(await screen.findByTestId("code-block")).toBeTruthy();
    expect(screen.queryByTestId("excalidraw-block")).toBeNull();
  });

  it("descargar usa el nombre de `title=` y el contenido es la escena; copiar copia el JSON", async () => {
    const writeText = vi.fn(async () => undefined);
    Object.defineProperty(navigator, "clipboard", { value: { writeText }, configurable: true });
    let blob: Blob | undefined;
    URL.createObjectURL = vi.fn((b: Blob | MediaSource) => { blob = b as Blob; return "blob:x"; });
    URL.revokeObjectURL = vi.fn();
    const names: string[] = [];
    const click = vi.spyOn(HTMLAnchorElement.prototype, "click").mockImplementation(function (this: HTMLAnchorElement) { names.push(this.download); });
    render(<MessageList messages={[msg(fence("excalidraw title=flujo-de-alta.excalidraw", json))]} ctx={ctx()} />);
    await screen.findByTestId("excalidraw-svg");
    expect(screen.getByTestId("excalidraw-block").dataset.file).toBe("flujo-de-alta.excalidraw");
    fireEvent.click(screen.getByTestId("excalidraw-download"));
    expect(names).toEqual(["flujo-de-alta.excalidraw"]);
    expect(JSON.parse(await blob!.text()).type).toBe("excalidraw");
    await act(async () => fireEvent.click(screen.getByTestId("excalidraw-copy")));
    expect(JSON.parse((writeText.mock.calls[0] as unknown as [string])[0]).elements).toHaveLength(5);
    click.mockRestore();
  });

  it("ver JSON y ampliar a pantalla completa con zoom", async () => {
    render(<MessageList messages={[msg(fence("excalidraw", json))]} ctx={ctx()} />);
    await screen.findByTestId("excalidraw-svg");
    fireEvent.click(screen.getByTestId("excalidraw-json-toggle"));
    expect(screen.getByTestId("excalidraw-json").textContent).toContain('"type": "excalidraw"');
    fireEvent.click(screen.getByTestId("excalidraw-expand"));
    expect(screen.getByTestId("excalidraw-fullscreen")).toBeTruthy();
    expect(screen.getByTestId("excalidraw-zoom-level").textContent).toBe("100%");
    fireEvent.click(screen.getByTestId("excalidraw-zoom-in"));
    expect(screen.getByTestId("excalidraw-zoom-level").textContent).toBe("125%");
    fireEvent.click(screen.getByTestId("excalidraw-actual"));
    expect(screen.getByTestId("excalidraw-zoom-level").textContent).toBe("100%");
    fireEvent.click(screen.getByTestId("excalidraw-fullscreen-close"));
    expect(screen.queryByTestId("excalidraw-fullscreen")).toBeNull();
  });
});
