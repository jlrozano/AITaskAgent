// @vitest-environment jsdom
// Texts that used to be fixed outside `labels`: the progress of a form's button («(n of m)») and the messages ChatClient
// writes itself. English by default; `labelsEs` has them in Spanish, and the host changes any of them with `labels`.
import { afterEach, describe, expect, it, vi } from "vitest";
import { cleanup, render, screen } from "@testing-library/react";
import { ChatClient, MessageList, defaultLabels, labelsEs, type ChatMessage, type Labels, type RendererContext, type ServerEvent } from "../src/index.ts";
import { fmt } from "../src/labels.ts";

afterEach(cleanup);

const ctx = (labels: Labels = defaultLabels): RendererContext => ({ labels, busy: false, applyProposal: vi.fn(), discardProposal: vi.fn(), answerQuestion: vi.fn() });

/** Formulario de dos elementos con id, ninguno respondido: el botón muestra «0 de 2». */
const form: ChatMessage = {
  id: "a1",
  role: "assistant",
  status: "done",
  parts: [{
    type: "question",
    id: "q1",
    question: {
      type: "question", turnId: "t1", seq: 1, callId: "c-form-i18n", question: "Datos", kind: "choice",
      questions: [
        { id: "x", question: "¿Uno?", options: [{ label: "Sí", value: "y" }] },
        { id: "y", question: "¿Dos?", options: [{ label: "No", value: "n" }] },
      ],
    },
  }],
};

describe("formSubmitProgress", () => {
  it("by default, «Send answers (0 of 2)»", () => {
    render(<MessageList messages={[form]} ctx={ctx()} />);
    expect(screen.getByRole("button", { name: "Send answers (0 of 2)" })).toBeTruthy();
  });

  it("con labelsEs, «Enviar respuestas (0 de 2)»", () => {
    render(<MessageList messages={[form]} ctx={ctx(labelsEs)} />);
    expect(screen.getByRole("button", { name: "Enviar respuestas (0 de 2)" })).toBeTruthy();
  });

  it("el anfitrión lo cambia con `labels` (y puede reordenar los huecos)", () => {
    render(<MessageList messages={[form]} ctx={ctx({ ...defaultLabels, formSubmit: "Respuestas", formSubmitProgress: "{n}/{m} · {label}" })} />);
    expect(screen.getByRole("button", { name: "0/2 · Respuestas" })).toBeTruthy();
  });
});

describe("fmt", () => {
  it("sustituye los huecos con nombre y deja los que no tienen valor", () => {
    expect(fmt("{label} ({n} de {m})", { label: "Enviar", n: 1, m: 3 })).toBe("Enviar (1 de 3)");
    expect(fmt("{a} y {b}", { a: "x" })).toBe("x y {b}");
  });
});

describe("ChatClient: textos propios", () => {
  const down = (async () => {
    throw new TypeError("fetch failed");
  }) as typeof globalThis.fetch;
  const status = (code: number, text: string) => (async () => new Response(text, { status: code })) as typeof globalThis.fetch;
  const errorOf = async (client: ChatClient) => {
    const events: ServerEvent[] = [];
    await client.send({ type: "message", text: "hola" }, (e) => events.push(e));
    return events.find((e) => e.type === "error") as Extract<ServerEvent, { type: "error" }>;
  };

  it("in English by default: connection lost and HTTP status with and without a body", async () => {
    expect((await errorOf(new ChatClient({ baseUrl: "http://x", fetch: down }))).message).toBe("The connection to the assistant was lost.");
    expect((await errorOf(new ChatClient({ baseUrl: "http://x", fetch: status(413, "too big") }))).message).toBe("The server answered 413: too big");
    expect((await errorOf(new ChatClient({ baseUrl: "http://x", fetch: status(413, "") }))).message).toBe("The server answered 413");
  });

  it("con labelsEs, en español: conexión perdida y estado HTTP con y sin cuerpo", async () => {
    const labels = labelsEs;
    expect((await errorOf(new ChatClient({ baseUrl: "http://x", fetch: down, labels }))).message).toBe("Se perdió la conexión con el asistente.");
    expect((await errorOf(new ChatClient({ baseUrl: "http://x", fetch: status(413, "demasiado grande"), labels }))).message).toBe("El servidor respondió 413: demasiado grande");
    expect((await errorOf(new ChatClient({ baseUrl: "http://x", fetch: status(413, ""), labels }))).message).toBe("El servidor respondió 413");
  });

  it("`labels` del constructor los cambia; el código del error no cambia", async () => {
    const labels: Partial<Labels> = { clientConnectionLost: "Lost the connection.", clientHttpError: "Server said {status}", clientHttpErrorBody: "Server said {status}: {body}" };
    // (custom texts, different from both shipped sets)
    const lost = await errorOf(new ChatClient({ baseUrl: "http://x", fetch: down, labels }));
    expect(lost).toMatchObject({ code: "connection.lost", message: "Lost the connection." });
    expect(await errorOf(new ChatClient({ baseUrl: "http://x", fetch: status(413, "too big"), labels }))).toMatchObject({ code: "http.413", message: "Server said 413: too big" });
    expect((await errorOf(new ChatClient({ baseUrl: "http://x", fetch: status(413, ""), labels }))).message).toBe("Server said 413");
  });

  it("`setLabels` los cambia después (cambio de idioma) y `undefined` vuelve a los de por defecto", async () => {
    const client = new ChatClient({ baseUrl: "http://x", fetch: down });
    client.setLabels({ clientConnectionLost: "Lost the connection." });
    expect((await errorOf(client)).message).toBe("Lost the connection.");
    client.setLabels(undefined);
    expect((await errorOf(client)).message).toBe(defaultLabels.clientConnectionLost);
  });

  it("con otro turno en vuelo, `send` lanza con `clientBusy`", async () => {
    let release!: () => void;
    const hanging = ((_url: string, init?: RequestInit) =>
      new Promise<Response>((_resolve, reject) => {
        release = () => reject(new DOMException("Cancelado", "AbortError"));
        init?.signal?.addEventListener("abort", () => release());
      })) as typeof globalThis.fetch;
    const client = new ChatClient({ baseUrl: "http://x", fetch: hanging });
    const first = client.send({ type: "message", text: "uno" }, () => {});
    await expect(client.send({ type: "message", text: "dos" }, () => {})).rejects.toThrow("A turn is already in progress.");
    client.setLabels(labelsEs);
    await expect(client.send({ type: "message", text: "dos" }, () => {})).rejects.toThrow("Ya hay un turno en curso.");
    client.abort();
    await first;
  });
});
