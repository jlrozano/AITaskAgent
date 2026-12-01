// @vitest-environment jsdom
// Ranuras de ChatView (header, messages, emptyState, composer, className): genéricas y opcionales; sin ellas, la vista de siempre.
import { afterEach, describe, expect, it } from "vitest";
import { cleanup, fireEvent, render, screen } from "@testing-library/react";
import { ChatClient, ChatView, defaultLabels, useChat, type ChatMessage, type MessageRequest, type AnswerRequest, type ServerEvent } from "../src/index.ts";

afterEach(cleanup);

class FakeClient extends ChatClient {
  sent: string[] = [];
  constructor() {
    super({ baseUrl: "" });
  }
  override async send(request: MessageRequest | AnswerRequest, onEvent: (e: ServerEvent) => void): Promise<void> {
    if (request.type === "message") this.sent.push(request.text);
    onEvent({ type: "turn.start", turnId: "t", seq: 0 } as ServerEvent);
    onEvent({ type: "text.delta", text: "Hecho", turnId: "t", seq: 1 } as ServerEvent);
    onEvent({ type: "done", reason: "completed", turnId: "t", seq: 2 } as ServerEvent);
  }
}

function App(props: Partial<Parameters<typeof ChatView>[0]> & { client?: FakeClient }) {
  const { client: c, ...rest } = props;
  const chat = useChat({ client: c ?? new FakeClient() });
  return <ChatView chat={chat} {...rest} />;
}

const saved: ChatMessage[] = [
  { id: "h-1", role: "user", status: "done", parts: [{ type: "text", id: "t0", text: "pregunta guardada" }] },
  { id: "h-2", role: "assistant", status: "done", parts: [{ type: "text", id: "t0", text: "respuesta guardada" }] },
];

describe("ChatView: ranuras opcionales", () => {
  it("sin ranuras: el cuadro de texto del kit y el contenedor atc-chat", () => {
    const { container } = render(<App />);
    expect(container.querySelector(".atc-chat")?.className).toBe("atc-chat");
    expect(screen.getByLabelText(defaultLabels.placeholder)).toBeTruthy();
  });

  it("header va antes de la lista y className se añade al contenedor", () => {
    const { container } = render(<App header={<h2>Cabecera</h2>} className="mi-host" messages={saved} />);
    const root = container.querySelector(".atc-chat")!;
    expect(root.className).toBe("atc-chat mi-host");
    expect(root.firstElementChild?.textContent).toBe("Cabecera");
    expect(root.querySelector(".atc-messages")).toBeTruthy();
  });

  it("messages sustituye a los del estado del hook", () => {
    render(<App messages={saved} />);
    expect(screen.getByText("pregunta guardada")).toBeTruthy();
    expect(screen.getByText("respuesta guardada")).toBeTruthy();
  });

  it("emptyState solo sustituye a la lista cuando no hay mensajes", () => {
    const { rerender } = render(<App emptyState={<p>Bienvenida</p>} />);
    expect(screen.getByText("Bienvenida")).toBeTruthy();
    expect(document.querySelector(".atc-messages")).toBeNull();
    rerender(<App emptyState={<p>Bienvenida</p>} messages={saved} />);
    expect(screen.queryByText("Bienvenida")).toBeNull();
    expect(document.querySelector(".atc-messages")).toBeTruthy();
  });

  it("composer (nodo) sustituye al cuadro del kit", () => {
    render(<App composer={<div data-testid="mi-composer" />} />);
    expect(screen.getByTestId("mi-composer")).toBeTruthy();
    expect(screen.queryByLabelText(defaultLabels.placeholder)).toBeNull();
  });

  it("composer (función) recibe send/cancel/busy y envía por el hook", async () => {
    const client = new FakeClient();
    render(<App client={client} composer={({ send, busy }) => <button type="button" disabled={busy} onClick={() => send("hola")}>mi envío</button>} />);
    fireEvent.click(screen.getByText("mi envío"));
    await screen.findByText("Hecho");
    expect(client.sent).toEqual(["hola"]);
  });
});
