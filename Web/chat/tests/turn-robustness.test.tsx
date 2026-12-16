// @vitest-environment jsdom
// Robustez del turno en useChat/ChatView/MessageList (auditoría 2026-11-15): reintento tras responder a una pregunta, doble
// envío, `reset` con un turno en curso, fallos del anfitrión o del cliente, repintado por token, autodesplazamiento, IME y
// textos por `labels`.
import { afterEach, describe, expect, it, vi } from "vitest";
import { act, cleanup, fireEvent, render, screen } from "@testing-library/react";
import { ProposalPart } from "../src/renderers/index.ts";
import {
  ChatClient, ChatView, MessageList, defaultLabels, defaultRenderers, useChat,
  type AnswerRequest, type ChatMessage, type HostAdapter, type MessageRequest, type RendererContext, type RendererProps, type ServerEvent, type TextPart, type UseChat,
} from "../src/index.ts";

afterEach(cleanup);

type Draft = ServerEvent extends infer E ? (E extends unknown ? Omit<E, "turnId" | "seq"> : never) : never;

/** Cliente simulado: cada envío queda en `sent`; el guion `live` deja el turno abierto y entrega eventos con `emit`. */
class FakeClient extends ChatClient {
  sent: (MessageRequest | AnswerRequest)[] = [];
  aborts = 0;
  private readonly turns: Array<Draft[] | "live" | "throw">;
  private live: { onEvent: (e: ServerEvent) => void; seq: number; turnId: string; close: () => void }[] = [];
  constructor(turns: Array<Draft[] | "live" | "throw">) {
    super({ baseUrl: "" });
    this.turns = turns;
  }
  override async send(request: MessageRequest | AnswerRequest, onEvent: (e: ServerEvent) => void): Promise<void> {
    this.sent.push(request);
    const turnId = `t${this.sent.length}`;
    const turn = this.turns.shift() ?? [{ type: "done", reason: "completed" }];
    if (turn === "throw") throw new Error("El cliente se rompió.");
    if (turn === "live") {
      await new Promise<void>((close) => this.live.push({ onEvent, seq: 0, turnId, close }));
      return;
    }
    turn.forEach((e, i) => onEvent({ ...e, turnId, seq: i } as ServerEvent));
  }
  /** Entrega `e` al turno abierto número `k` (en orden de apertura). */
  emit(k: number, e: Draft): void {
    const t = this.live[k]!;
    t.onEvent({ ...e, turnId: t.turnId, seq: t.seq++ } as ServerEvent);
    if (e.type === "done") t.close();
  }
  override abort(): void {
    this.aborts++;
  }
}

let chat!: UseChat;
function Harness({ client, host, ...rest }: { client: ChatClient; host?: HostAdapter } & Partial<Parameters<typeof ChatView>[0]>) {
  chat = useChat({ client, host, sessionId: "s1" });
  return <ChatView chat={chat} {...rest} />;
}

const host = (over: Partial<HostAdapter> = {}): HostAdapter => ({ setEditingLocked: () => {}, applyProposal: () => ({ outcome: "applied" }), ...over });
const textOf = (m: ChatMessage | undefined) => m?.parts.filter((p): p is TextPart => p.type === "text").map((p) => p.text).join("") ?? "";

describe("useChat: reintento, doble envío, reset y fallos", () => {
  it("«Reintentar» tras responder a una pregunta reenvía la respuesta (como mensaje), no el mensaje que originó la pregunta", async () => {
    const client = new FakeClient([
      [{ type: "turn.start" }, { type: "question", callId: "c1", question: "¿Sigo?", kind: "approval" }, { type: "done", reason: "question" }],
      [{ type: "turn.start" }, { type: "error", code: "x", message: "Falló.", retryable: true }, { type: "done", reason: "error" }],
    ]);
    render(<Harness client={client} />);
    await act(() => chat.send("Revisa el módulo"));
    await act(() => chat.answer("question-c1", { approved: true }, "Aprobado"));
    const failed = chat.state.messages.at(-1)!;
    expect(chat.canRetry(failed.id)).toBe(true);
    await act(() => chat.retry(failed.id));
    expect(client.sent[1]).toMatchObject({ type: "answer", callId: "c1", approved: true });
    expect(client.sent[2]).toMatchObject({ type: "message", text: "Aprobado", sessionId: "s1" });
  });

  it("dos `send` seguidos mientras se lee al anfitrión abren un solo turno y un solo mensaje del usuario", async () => {
    let release!: () => void;
    const gate = new Promise<void>((r) => (release = r));
    const client = new FakeClient([[{ type: "turn.start" }, { type: "done", reason: "completed" }]]);
    render(<Harness client={client} host={host({ readContext: async () => { await gate; return {}; } })} />);
    await act(async () => {
      const a = chat.send("hola");
      const b = chat.send("hola");
      release();
      await Promise.all([a, b]);
    });
    expect(client.sent).toHaveLength(1);
    expect(chat.state.messages.filter((m) => m.role === "user")).toHaveLength(1);
  });

  it("`reset` con un turno en curso corta el cliente y los eventos tardíos de ese turno no caen en el turno nuevo", async () => {
    const client = new FakeClient(["live", "live"]);
    render(<Harness client={client} />);
    await act(async () => {
      void chat.send("uno");
    });
    await act(async () => client.emit(0, { type: "turn.start" }));
    act(() => chat.reset());
    expect(client.aborts).toBe(1);
    await act(async () => {
      void chat.send("dos");
    });
    expect(client.sent).toHaveLength(2);
    // Llegan tarde el texto y el cierre del turno viejo: no deben tocar el mensaje del turno nuevo ni su `busy`.
    await act(async () => {
      client.emit(0, { type: "text.delta", text: "viejo" });
      client.emit(0, { type: "done", reason: "completed" });
    });
    const last = chat.state.messages.at(-1)!;
    expect(textOf(last)).toBe("");
    expect(last.status).toBe("streaming");
    expect(chat.state.busy).toBe(true);
    await act(async () => client.emit(1, { type: "done", reason: "completed" }));
    expect(chat.state.busy).toBe(false);
  });

  it("si el anfitrión lanza al leer el documento, `send` no rechaza: el turno se cierra con un error reintentable", async () => {
    const client = new FakeClient([]);
    const warn = vi.spyOn(console, "warn").mockImplementation(() => {});
    render(<Harness client={client} host={host({ readDocument: () => { throw new Error("Sin documento."); } })} />);
    await act(() => expect(chat.send("hola")).resolves.toBeUndefined());
    const last = chat.state.messages.at(-1)!;
    expect(last).toMatchObject({ role: "assistant", status: "error" });
    expect(last.parts).toContainEqual(expect.objectContaining({ type: "error", code: "client.failed", message: "Sin documento.", retryable: true }));
    expect(chat.state.busy).toBe(false);
    expect(client.sent).toHaveLength(0);
    warn.mockRestore();
  });

  it("si el cliente lanza, el turno no se queda «en curso»: error reintentable y `busy` falso", async () => {
    const client = new FakeClient(["throw"]);
    const warn = vi.spyOn(console, "warn").mockImplementation(() => {});
    render(<Harness client={client} />);
    await act(() => expect(chat.send("hola")).resolves.toBeUndefined());
    expect(chat.state.busy).toBe(false);
    expect(chat.state.messages.at(-1)!.parts).toContainEqual(expect.objectContaining({ type: "error", message: "El cliente se rompió.", retryable: true }));
    warn.mockRestore();
  });
});

describe("ChatView/MessageList: repintado, desplazamiento, IME y textos", () => {
  it("mientras llega texto solo se vuelve a pintar el mensaje en curso", async () => {
    const renders = new Map<string, number>();
    function CountingText(p: RendererProps<TextPart>) {
      renders.set(p.message.id, (renders.get(p.message.id) ?? 0) + 1);
      return <p>{p.part.text}</p>;
    }
    const client = new FakeClient([[{ type: "turn.start" }, { type: "text.delta", text: "primera" }, { type: "done", reason: "completed" }], "live"]);
    render(<Harness client={client} renderers={{ ...defaultRenderers, text: CountingText }} />);
    await act(() => chat.send("uno"));
    await act(async () => {
      void chat.send("dos");
    });
    await act(async () => client.emit(0, { type: "turn.start" }));
    const first = chat.state.messages[1]!.id;
    const before = renders.get(first)!;
    for (const t of ["a", "b", "c"]) await act(async () => client.emit(0, { type: "text.delta", text: t }));
    expect(textOf(chat.state.messages.at(-1))).toBe("abc");
    expect(renders.get(first)).toBe(before);
    await act(async () => client.emit(0, { type: "done", reason: "completed" }));
  });

  it("no arrastra al final si el usuario subió a leer; sí al enviar y al volver al final", () => {
    const calls: Element[] = [];
    const proto = Element.prototype as unknown as { scrollIntoView?: (o?: unknown) => void };
    const original = proto.scrollIntoView;
    proto.scrollIntoView = function (this: Element) {
      calls.push(this);
    };
    try {
      const ctx: RendererContext = { labels: defaultLabels, busy: true, applyProposal: () => {}, discardProposal: () => {}, answerQuestion: () => {} };
      const u1: ChatMessage = { id: "u1", role: "user", status: "done", parts: [{ type: "text", id: "t", text: "hola" }] };
      const a = (text: string): ChatMessage => ({ id: "a1", role: "assistant", status: "streaming", parts: [{ type: "text", id: "t", text }] });
      const { container, rerender } = render(<MessageList messages={[u1, a("x")]} ctx={ctx} />);
      expect(calls).toHaveLength(1);
      const list = container.querySelector(".atc-messages") as HTMLElement;
      const scrollTo = (top: number) => {
        Object.defineProperty(list, "scrollHeight", { value: 1000, configurable: true });
        Object.defineProperty(list, "clientHeight", { value: 200, configurable: true });
        Object.defineProperty(list, "scrollTop", { value: top, configurable: true, writable: true });
        // El desplazamiento cuenta como del usuario si va precedido de un gesto (rueda, toque, tecla o puntero).
        fireEvent.wheel(list);
        fireEvent.scroll(list);
      };
      scrollTo(100); // lejos del final
      rerender(<MessageList messages={[u1, a("xy")]} ctx={ctx} />);
      expect(calls).toHaveLength(1);
      const u2: ChatMessage = { id: "u2", role: "user", status: "done", parts: [{ type: "text", id: "t", text: "otra" }] };
      rerender(<MessageList messages={[u1, a("xy"), u2]} ctx={ctx} />);
      expect(calls).toHaveLength(2);
      scrollTo(100);
      const a2: ChatMessage = { id: "a2", role: "assistant", status: "streaming", parts: [{ type: "text", id: "t", text: "r" }] };
      rerender(<MessageList messages={[u1, a("xy"), u2, a2]} ctx={ctx} />);
      expect(calls).toHaveLength(2);
      scrollTo(790); // vuelve al final
      rerender(<MessageList messages={[u1, a("xy"), u2, { ...a2, parts: [{ type: "text", id: "t", text: "rs" }] }]} ctx={ctx} />);
      expect(calls).toHaveLength(3);
    } finally {
      if (original) proto.scrollIntoView = original;
      else delete proto.scrollIntoView;
    }
  });

  it("Enter durante una composición (IME) no envía; Enter normal sí", async () => {
    const client = new FakeClient([]);
    render(<Harness client={client} />);
    const box = screen.getByLabelText(defaultLabels.placeholder) as HTMLTextAreaElement;
    fireEvent.change(box, { target: { value: "かな" } });
    // Enviar vacía el cuadro en el acto: si sigue con el texto, no se envió.
    fireEvent.keyDown(box, { key: "Enter", isComposing: true });
    expect(box.value).toBe("かな");
    fireEvent.keyDown(box, { key: "Enter", keyCode: 229 });
    expect(box.value).toBe("かな");
    await act(async () => {
      fireEvent.keyDown(box, { key: "Enter" });
    });
    expect(box.value).toBe("");
    expect(client.sent).toMatchObject([{ type: "message", text: "かな" }]);
  });

  it("el aviso de validación de una propuesta sale de `labels` (sustituible)", () => {
    const ctx: RendererContext = { labels: { ...defaultLabels, validationNotClean: "Validation not clean." }, busy: false, applyProposal: () => {}, discardProposal: () => {}, answerQuestion: () => {} };
    const message: ChatMessage = { id: "a1", role: "assistant", status: "done", parts: [] };
    render(
      <ProposalPart
        part={{ type: "proposal", id: "p", status: "pending", proposal: { type: "proposal", turnId: "t", seq: 0, operations: [], validation: { valid: false } } }}
        message={message}
        ctx={ctx}
      />,
    );
    expect(screen.getByText("Validation not clean.")).toBeTruthy();
  });
});
