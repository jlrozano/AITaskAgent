// @vitest-environment jsdom
// Franja de actividad en curso (ActivityStrip y la prop `activity` de ChatView): aparece, sale animada, no ocupa espacio vacía,
// limita el alto a N líneas con desplazamiento y anuncia un resumen accesible.
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { act, cleanup, render, screen } from "@testing-library/react";
import { readFileSync } from "node:fs";
import { resolve } from "node:path";
import { ActivityStrip, ChatClient, ChatView, labelsEs, useChat, type ActivityItem, type MessageRequest, type AnswerRequest, type ServerEvent } from "../src/index.ts";

class IdleClient extends ChatClient {
  constructor() {
    super({ baseUrl: "" });
  }
  override async send(_request: MessageRequest | AnswerRequest, _onEvent: (e: ServerEvent) => void): Promise<void> {}
}

function App(props: Partial<Parameters<typeof ChatView>[0]>) {
  const chat = useChat({ client: new IdleClient() });
  return <ChatView chat={chat} labels={labelsEs} {...props} />;
}

const T0 = Date.UTC(2026, 11, 18, 10, 0, 0);
const writer: ActivityItem = { id: "p-1", title: "writer", tag: "p-1", status: "running", detail: "Redacta la nota", startedAt: T0 - 65_000 };
const reviewer: ActivityItem = { id: "p-2", title: "reviewer", tag: "p-2", status: "queued", detail: "Revisa la nota" };
const asker: ActivityItem = { id: "p-3", title: "writer", tag: "p-3", status: "attention", detail: "¿Tono formal o cercano?", startedAt: T0 - 5_000 };

const rows = () => [...document.querySelectorAll(".atc-activity-item")];
const live = () => rows().filter((r) => !r.hasAttribute("data-leaving"));

beforeEach(() => {
  vi.useFakeTimers();
  vi.setSystemTime(T0);
});
afterEach(() => {
  cleanup();
  vi.useRealTimers();
  vi.unstubAllGlobals();
});

describe("ChatView: prop activity", () => {
  it("sin la prop no pinta nada de la franja (la vista de siempre)", () => {
    render(<App />);
    expect(document.querySelector(".atc-activity")).toBeNull();
    expect(screen.queryByTestId("atc-activity-status")).toBeNull();
  });

  it("con la lista vacía no pinta la franja", () => {
    render(<App activity={[]} />);
    expect(document.querySelector(".atc-activity")).toBeNull();
    expect(screen.getByTestId("atc-activity-status").textContent).toBe("");
  });

  it("va entre la lista de mensajes y toolbar/cuadro de texto", () => {
    render(<App activity={[writer]} toolbar={<div data-testid="bar" />} messages={[{ id: "m", role: "assistant", status: "done", parts: [{ type: "text", id: "t", text: "hola" }] }]} />);
    const strip = document.querySelector(".atc-activity")!;
    const list = document.querySelector(".atc-messages")!;
    const bar = screen.getByTestId("bar");
    const composer = document.querySelector(".atc-composer")!;
    expect(list.compareDocumentPosition(strip) & Node.DOCUMENT_POSITION_FOLLOWING).toBeTruthy();
    expect(strip.compareDocumentPosition(bar) & Node.DOCUMENT_POSITION_FOLLOWING).toBeTruthy();
    expect(strip.compareDocumentPosition(composer) & Node.DOCUMENT_POSITION_FOLLOWING).toBeTruthy();
  });

  it("activityMaxLines llega a la franja", () => {
    render(<App activity={[writer]} activityMaxLines={5} />);
    expect((document.querySelector(".atc-activity-list") as HTMLElement).style.maxHeight).toBe("calc(5 * var(--atc-activity-row, 2em))");
  });
});

describe("ActivityStrip", () => {
  it("pinta una línea por elemento con nombre, etiqueta, estado, detalle y cronómetro", () => {
    render(<ActivityStrip labels={labelsEs} items={[writer, reviewer, asker]} />);
    expect(rows().map((r) => r.getAttribute("data-status"))).toEqual(["running", "queued", "attention"]);
    const first = rows()[0]!;
    expect(first.querySelector(".atc-activity-title")?.textContent).toBe("writer");
    expect(first.querySelector(".atc-activity-tag")?.textContent).toBe("p-1");
    expect(first.querySelector(".atc-activity-detail")?.textContent).toBe("Redacta la nota");
    expect(first.querySelector(".atc-activity-time")?.textContent).toBe("1:05");
    // `running` no lleva estado visible (lo dicen el punto y el cronómetro), pero sí para el lector de pantalla.
    expect(first.querySelector(".atc-activity-state")).toBeNull();
    expect(first.querySelector(".atc-sr")?.textContent).toBe(labelsEs.activityRunning);
    expect(rows()[1]!.querySelector(".atc-activity-state")?.textContent).toBe(labelsEs.activityQueued);
    expect(rows()[1]!.querySelector(".atc-activity-time")).toBeNull();
    expect(rows()[2]!.querySelector(".atc-activity-state")?.textContent).toBe(labelsEs.activityAttention);
    expect(first.getAttribute("title")).toBe("writer · p-1 · trabajando · Redacta la nota");
  });

  it("el cronómetro avanza; elapsedMs lo deja fijo", () => {
    render(<ActivityStrip labels={labelsEs} items={[writer, { ...reviewer, startedAt: T0 - 1000, elapsedMs: 42_000 }]} />);
    act(() => vi.advanceTimersByTime(2000));
    expect(rows()[0]!.querySelector(".atc-activity-time")?.textContent).toBe("1:07");
    expect(rows()[1]!.querySelector(".atc-activity-time")?.textContent).toBe("0:42");
  });

  it("un elemento nuevo aparece; el que deja de venir sale animado y desaparece tras la salida", () => {
    const { rerender } = render(<ActivityStrip labels={labelsEs} items={[writer]} />);
    rerender(<ActivityStrip labels={labelsEs} items={[writer, reviewer]} />);
    expect(live().map((r) => r.querySelector(".atc-activity-title")?.textContent)).toEqual(["writer", "reviewer"]);
    rerender(<ActivityStrip labels={labelsEs} items={[reviewer]} />);
    // Sigue en su sitio, marcado como saliente y oculto a la accesibilidad.
    expect(rows()).toHaveLength(2);
    expect(rows()[0]!.getAttribute("data-leaving")).toBe("true");
    expect(rows()[0]!.getAttribute("aria-hidden")).toBe("true");
    act(() => vi.advanceTimersByTime(299));
    expect(rows()).toHaveLength(2);
    act(() => vi.advanceTimersByTime(1));
    expect(rows()).toHaveLength(1);
    expect(rows()[0]!.querySelector(".atc-activity-title")?.textContent).toBe("reviewer");
  });

  it("un elemento que vuelve durante su salida deja de ser saliente", () => {
    const { rerender } = render(<ActivityStrip labels={labelsEs} items={[writer]} />);
    rerender(<ActivityStrip labels={labelsEs} items={[]} />);
    expect(rows()[0]!.hasAttribute("data-leaving")).toBe(true);
    rerender(<ActivityStrip labels={labelsEs} items={[{ ...writer, status: "attention" }]} />);
    act(() => vi.advanceTimersByTime(400));
    expect(rows()).toHaveLength(1);
    expect(rows()[0]!.hasAttribute("data-leaving")).toBe(false);
    expect(rows()[0]!.getAttribute("data-status")).toBe("attention");
  });

  it("cuando sale el último, la franja entera sale y deja de ocupar espacio", () => {
    const { rerender } = render(<ActivityStrip labels={labelsEs} items={[writer]} />);
    rerender(<ActivityStrip labels={labelsEs} items={[]} />);
    expect(document.querySelector(".atc-activity")?.getAttribute("data-leaving")).toBe("true");
    act(() => vi.advanceTimersByTime(300));
    expect(document.querySelector(".atc-activity")).toBeNull();
  });

  it("con prefers-reduced-motion la salida es inmediata", () => {
    vi.stubGlobal("matchMedia", (q: string) => ({ matches: q.includes("reduce"), media: q, addEventListener() {}, removeEventListener() {} }));
    const { rerender } = render(<ActivityStrip labels={labelsEs} items={[writer, reviewer]} />);
    rerender(<ActivityStrip labels={labelsEs} items={[reviewer]} />);
    expect(rows()).toHaveLength(1);
  });

  it("alto máximo de maxLines líneas (3 por defecto) y desplazamiento vertical en chat.css", () => {
    const many = Array.from({ length: 6 }, (_, i) => ({ ...reviewer, id: `q-${i}`, tag: `q-${i}` }));
    render(<ActivityStrip labels={labelsEs} items={many} />);
    expect(rows()).toHaveLength(6);
    expect((document.querySelector(".atc-activity-list") as HTMLElement).style.maxHeight).toBe("calc(3 * var(--atc-activity-row, 2em))");
    const css = readFileSync(resolve(import.meta.dirname, "../src/chat.css"), "utf8");
    expect(css).toMatch(/\.atc-activity-list \{[^}]*overflow-y: auto/);
    expect(css).toMatch(/\.atc-activity-item \{[^}]*height: var\(--atc-activity-row, 2em\)/);
    // El valor por defecto va en el var(): declarado en la clase taparía el del anfitrión.
    expect(css).not.toMatch(/--atc-activity-row:/);
  });

  it("resumen accesible en role=status, solo con los recuentos; las etiquetas se pueden sustituir", () => {
    const { rerender } = render(<ActivityStrip labels={labelsEs} items={[writer, reviewer, asker]} />);
    const status = screen.getByRole("status");
    expect(status.getAttribute("aria-live")).toBe("polite");
    expect(status.textContent).toBe("3 en curso · 1 espera tu respuesta");
    rerender(<ActivityStrip items={[writer]} labels={{ ...labelsEs, activityCountOne: "1 tarea" }} />);
    expect(screen.getByRole("status").textContent).toBe("1 tarea");
    // Un plural con más formas que una y varias: la función gana a las dos etiquetas.
    const plural = (n: number) => `${n} ${n === 2 ? "dos-tareas" : "tareas"}`;
    rerender(<ActivityStrip items={[writer, reviewer]} labels={{ ...labelsEs, activityCount: plural, activityCountMany: "no" }} />);
    expect(screen.getByRole("status").textContent).toBe("2 dos-tareas");
    expect(screen.getByRole("list", { name: labelsEs.activity })).toBeTruthy();
  });
});
