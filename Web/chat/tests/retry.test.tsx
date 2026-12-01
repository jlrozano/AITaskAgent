// @vitest-environment jsdom
// «Reintentar» del error de turno: useChat.retry/canRetry y su cableado en ChatView (cliente simulado, sin red).
import { afterEach, describe, expect, it, vi } from "vitest";
import { cleanup, fireEvent, render, screen, waitFor } from "@testing-library/react";
import { ChatClient, ChatView, defaultLabels, useChat, type AnswerRequest, type MessageRequest, type ServerEvent } from "../src/index.ts";

afterEach(cleanup);

type Draft = ServerEvent extends infer E ? (E extends unknown ? Omit<E, "turnId" | "seq"> : never) : never;
type Turn = { events: Draft[] } | { hang: true };

/** Cliente simulado: cada envío consume el siguiente guion y queda anotado en `sent`. */
class FakeClient extends ChatClient {
  sent: (MessageRequest | AnswerRequest)[] = [];
  private release: (() => void) | null = null;
  private readonly turns: Turn[];
  constructor(turns: Turn[]) {
    super({ baseUrl: "" });
    this.turns = turns;
  }
  override async send(request: MessageRequest | AnswerRequest, onEvent: (e: ServerEvent) => void): Promise<void> {
    this.sent.push(request);
    const turn = this.turns.shift() ?? { events: [{ type: "done", reason: "completed" }] };
    if ("hang" in turn) {
      await new Promise<void>((r) => (this.release = r));
      onEvent({ type: "done", turnId: "th", seq: 0, reason: "completed" });
      return;
    }
    turn.events.forEach((e, i) => onEvent({ ...e, turnId: `t${this.sent.length}`, seq: i } as ServerEvent));
  }
  finish(): void {
    this.release?.();
  }
}

const fail = (retryable: boolean): Turn => ({ events: [{ type: "turn.start" }, { type: "error", code: "assistant.providerUnavailable", message: "El proveedor no responde.", retryable }, { type: "done", reason: "error" }] });
const ok = (text: string): Turn => ({ events: [{ type: "turn.start" }, { type: "text.delta", text }, { type: "done", reason: "completed" }] });

function App({ client, ...rest }: { client: FakeClient } & Partial<Parameters<typeof ChatView>[0]>) {
  const chat = useChat({ client, sessionId: "s1" });
  return <ChatView chat={chat} {...rest} />;
}

const write = (text: string) => {
  fireEvent.change(screen.getByLabelText(defaultLabels.placeholder), { target: { value: text } });
  fireEvent.click(screen.getByText("Enviar"));
};
const retryButton = () => screen.queryByRole("button", { name: defaultLabels.retry });

describe("Reintentar el turno fallido", () => {
  it("error retryable en el último turno: muestra el botón y reenvía el mismo texto una vez como turno nuevo, sin duplicar al usuario", async () => {
    const client = new FakeClient([fail(true), ok("Ya sí")]);
    render(<App client={client} />);
    write("¿qué facturas hay?");
    const button = await screen.findByRole("button", { name: "Reintentar" });
    expect(screen.getByText(defaultLabels.retryable)).toBeTruthy();
    fireEvent.click(button);
    await screen.findByText("Ya sí");
    expect(client.sent).toHaveLength(2);
    expect(client.sent[1]).toEqual(client.sent[0]);
    expect(client.sent[1]).toMatchObject({ type: "message", text: "¿qué facturas hay?", sessionId: "s1" });
    // El mensaje del usuario sale una sola vez; el error fallido queda como historia y ya no ofrece el botón.
    expect(screen.getAllByText("¿qué facturas hay?")).toHaveLength(1);
    expect(retryButton()).toBeNull();
  });

  it("error no retryable: no hay botón", async () => {
    render(<App client={new FakeClient([fail(false)])} />);
    write("hola");
    await screen.findByText("El proveedor no responde.");
    expect(retryButton()).toBeNull();
  });

  it("error en un turno que no es el último: no hay botón", async () => {
    const client = new FakeClient([fail(true), ok("Otra")]);
    render(<App client={client} />);
    write("uno");
    await screen.findByRole("button", { name: "Reintentar" });
    write("dos"); // un turno nuevo (no un reintento): el error anterior deja de ser el último
    await screen.findByText("Otra");
    expect(screen.getByText("El proveedor no responde.")).toBeTruthy();
    expect(retryButton()).toBeNull();
  });

  it("un reintento que vuelve a fallar ofrece el botón en el turno nuevo, y reenvía otra vez el texto original", async () => {
    const client = new FakeClient([fail(true), fail(true), ok("Por fin")]);
    render(<App client={client} />);
    write("pregunta");
    fireEvent.click(await screen.findByRole("button", { name: "Reintentar" }));
    await waitFor(() => expect(client.sent).toHaveLength(2));
    await waitFor(() => expect(screen.getAllByText("El proveedor no responde.")).toHaveLength(2));
    fireEvent.click(await screen.findByRole("button", { name: "Reintentar" }));
    await screen.findByText("Por fin");
    expect(client.sent.map((r) => (r as MessageRequest).text)).toEqual(["pregunta", "pregunta", "pregunta"]);
  });

  it("con un turno en curso no hay botón; el foco pasa a «Detener» y un doble clic no reenvía dos veces", async () => {
    const client = new FakeClient([fail(true), { hang: true }]);
    render(<App client={client} />);
    write("lento");
    const button = await screen.findByRole("button", { name: "Reintentar" });
    fireEvent.click(button);
    fireEvent.click(button);
    const stop = await screen.findByRole("button", { name: defaultLabels.stop });
    expect(retryButton()).toBeNull();
    await waitFor(() => expect(document.activeElement).toBe(stop));
    expect(client.sent).toHaveLength(2);
    client.finish();
    await waitFor(() => expect(screen.getByText("Enviar")).toBeTruthy());
  });

  it("las implementaciones del anfitrión (retryTurn/canRetry) ganan a las del hook", async () => {
    const client = new FakeClient([fail(false)]);
    const retryTurn = vi.fn();
    render(<App client={client} retryTurn={retryTurn} canRetry={() => true} />);
    write("hola");
    // El error no es retryable, así que no hay botón aunque el anfitrión diga que sí: el botón exige `part.retryable`.
    await screen.findByText("El proveedor no responde.");
    expect(retryButton()).toBeNull();
    cleanup();
    const client2 = new FakeClient([fail(true)]);
    render(<App client={client2} retryTurn={retryTurn} canRetry={() => true} />);
    write("hola");
    fireEvent.click(await screen.findByRole("button", { name: "Reintentar" }));
    expect(retryTurn).toHaveBeenCalledTimes(1);
    expect(client2.sent).toHaveLength(1);
  });
});
