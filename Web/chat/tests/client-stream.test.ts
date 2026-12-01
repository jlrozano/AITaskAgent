// ChatClient con un fetch simulado (sin red): reanudación tras varios cortes, reintentos por defecto, liberación del turno
// al recibir `done` aunque el servidor no cierre la conexión, y `abort()` que suelta el turno en el acto.
import { describe, expect, it } from "vitest";
import { ChatClient } from "../src/client.ts";
import type { ServerEvent } from "../src/protocol.ts";

type Draft = ServerEvent extends infer E ? (E extends unknown ? Omit<E, "turnId" | "seq"> : never) : never;

const sse = (seq: number, e: Draft) => `event: ${e.type}\nid: t1:${seq}\ndata: ${JSON.stringify({ ...e, turnId: "t1", seq })}\n\n`;

/** Cuerpo SSE con esos trozos; `open` lo deja sin cerrar (como un servidor que no corta tras `done`). */
function body(chunks: string[], open = false, onCancel?: () => void): ReadableStream<Uint8Array> {
  const enc = new TextEncoder();
  return new ReadableStream<Uint8Array>({
    start(c) {
      for (const ch of chunks) c.enqueue(enc.encode(ch));
      if (!open) c.close();
    },
    cancel() {
      onCancel?.();
    },
  });
}

const ok = (b: ReadableStream<Uint8Array>) => new Response(b, { status: 200, headers: { "Content-Type": "text/event-stream" } });

describe("ChatClient: reanudación", () => {
  it("cada reanudación que trae eventos nuevos pone a cero la cuenta: tres cortes espaciados con maxReconnects 2 no pierden el turno", async () => {
    let gets = 0;
    const fetch = (async (_url: string, init?: RequestInit) => {
      if (init?.method === "POST") return ok(body([sse(0, { type: "turn.start" }), sse(1, { type: "text.delta", text: "a" })]));
      gets++;
      // Tres tramos que avanzan y se cortan; el cuarto trae `done`.
      if (gets <= 3) return ok(body([sse(1 + gets, { type: "text.delta", text: String(gets) })]));
      return ok(body([sse(5, { type: "done", reason: "completed" })]));
    }) as typeof globalThis.fetch;
    const client = new ChatClient({ baseUrl: "http://x", fetch, maxReconnects: 2, reconnectDelayMs: 1 });
    const events: ServerEvent[] = [];
    await client.send({ type: "message", text: "hola" }, (e) => events.push(e));
    expect(events.map((e) => e.type)).toEqual(["turn.start", "text.delta", "text.delta", "text.delta", "text.delta", "done"]);
    expect(events.at(-1)).toMatchObject({ type: "done", reason: "completed" });
    expect(gets).toBe(4);
  });

  it("por defecto reintenta 5 veces seguidas sin avance (antes 2, unos 0,9 s en total) y luego cierra con el error", async () => {
    let gets = 0;
    const fetch = (async (_url: string, init?: RequestInit) => {
      if (init?.method === "POST") return ok(body([sse(0, { type: "turn.start" })]));
      gets++;
      return new Response("caído", { status: 503 });
    }) as typeof globalThis.fetch;
    const client = new ChatClient({ baseUrl: "http://x", fetch, reconnectDelayMs: 1 });
    const events: ServerEvent[] = [];
    await client.send({ type: "message", text: "hola" }, (e) => events.push(e));
    expect(gets).toBe(5);
    expect(events.at(-2)).toMatchObject({ type: "error", code: "http.503", retryable: true });
    expect(events.at(-1)).toMatchObject({ type: "done", reason: "error" });
  });
});

describe("ChatClient: liberación del turno", () => {
  it("queda libre al entregar `done` aunque el servidor no cierre la conexión: `send` termina y el cuerpo se cancela", async () => {
    let cancelled = false;
    const fetch = (async () => ok(body([sse(0, { type: "turn.start" }), sse(1, { type: "done", reason: "completed" })], true, () => (cancelled = true)))) as typeof globalThis.fetch;
    const client = new ChatClient({ baseUrl: "http://x", fetch });
    let busyAtDone: boolean | undefined;
    const sent = client.send({ type: "message", text: "hola" }, (e) => {
      if (e.type === "done") busyAtDone = client.busy;
    });
    const result = await Promise.race([sent.then(() => "terminó"), new Promise((r) => setTimeout(() => r("colgado"), 500))]);
    expect(result).toBe("terminó");
    expect(busyAtDone).toBe(false);
    expect(client.busy).toBe(false);
    expect(cancelled).toBe(true);
  });

  it("`abort()` suelta el turno en el acto: se puede enviar otro sin esperar a que el anterior desenrolle", async () => {
    let n = 0;
    const fetch = (async () => {
      n++;
      return n === 1 ? ok(body([sse(0, { type: "turn.start" })], true)) : ok(body([sse(0, { type: "turn.start" }), sse(1, { type: "done", reason: "completed" })]));
    }) as typeof globalThis.fetch;
    const client = new ChatClient({ baseUrl: "http://x", fetch });
    const first: ServerEvent[] = [];
    const a = client.send({ type: "message", text: "uno" }, (e) => first.push(e));
    await new Promise((r) => setTimeout(r, 10));
    expect(client.busy).toBe(true);
    client.abort();
    expect(client.busy).toBe(false);
    const second: ServerEvent[] = [];
    await client.send({ type: "message", text: "dos" }, (e) => second.push(e));
    await a;
    expect(second.map((e) => e.type)).toEqual(["turn.start", "done"]);
    expect(first.at(-1)).toMatchObject({ type: "done", reason: "cancelled" });
  });
});
