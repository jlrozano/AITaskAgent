// @vitest-environment jsdom
// Adjuntos dentro del cuadro de mensaje por defecto (prop `attachments`): clip, chips, soltar y pegar; la subida es del anfitrión.
import { afterEach, describe, expect, it, vi } from "vitest";
import { cleanup, fireEvent, render, screen } from "@testing-library/react";
import { ChatClient, ChatView, defaultLabels, useChat, type ChatAttachments } from "../src/index.ts";

afterEach(cleanup);

function App(props: Partial<Parameters<typeof ChatView>[0]>) {
  const chat = useChat({ client: new ChatClient({ baseUrl: "" }) });
  return <ChatView chat={chat} {...props} />;
}

const mk = (over: Partial<ChatAttachments> = {}): ChatAttachments => ({ items: [], onAdd: vi.fn(), onRemove: vi.fn(), ...over });

describe("ChatView: adjuntos en el cuadro", () => {
  it("sin la prop no hay clip", () => {
    render(<App />);
    expect(screen.queryByLabelText(defaultLabels.attach)).toBeNull();
  });

  it("el clip abre el selector y los ficheros elegidos van a onAdd", () => {
    const a = mk({ accept: "image/*" });
    const { container } = render(<App attachments={a} />);
    const input = container.querySelector<HTMLInputElement>('input[type="file"]')!;
    expect(input.accept).toBe("image/*");
    const click = vi.spyOn(input, "click");
    fireEvent.click(screen.getByLabelText(defaultLabels.attach));
    expect(click).toHaveBeenCalled();
    const f = new File(["x"], "a.txt", { type: "text/plain" });
    fireEvent.change(input, { target: { files: [f] } });
    expect(a.onAdd).toHaveBeenCalledWith([f]);
  });

  it("chips con quitar, error con role=alert y clip desactivado en busy", () => {
    const a = mk({ items: [{ id: "1", name: "informe.pdf", kind: "application/pdf", size: 10 }], error: "demasiado grande", busy: true });
    render(<App attachments={a} />);
    expect(screen.getByText("informe.pdf")).toBeTruthy();
    fireEvent.click(screen.getByLabelText(`${defaultLabels.removeAttachment} informe.pdf`));
    expect(a.onRemove).toHaveBeenCalledWith("1");
    expect(screen.getByRole("alert").textContent).toBe("demasiado grande");
    expect((screen.getByLabelText(defaultLabels.attach) as HTMLButtonElement).disabled).toBe(true);
  });

  it("soltar ficheros sobre el cuadro llama a onAdd", () => {
    const a = mk();
    const { container } = render(<App attachments={a} />);
    const form = container.querySelector(".atc-composer")!;
    const f = new File(["x"], "b.png", { type: "image/png" });
    fireEvent.dragOver(form, { dataTransfer: { types: ["Files"], files: [f] } });
    expect(form.className).toContain("is-dragging");
    fireEvent.drop(form, { dataTransfer: { types: ["Files"], files: [f] } });
    expect(a.onAdd).toHaveBeenCalledWith([f]);
    expect(form.className).not.toContain("is-dragging");
  });

  it("pegar una imagen la adjunta; pegar texto no", () => {
    const a = mk();
    render(<App attachments={a} />);
    const ta = screen.getByLabelText(defaultLabels.placeholder);
    const img = new File(["x"], "p.png", { type: "image/png" });
    fireEvent.paste(ta, { clipboardData: { files: [img] } });
    expect(a.onAdd).toHaveBeenCalledWith([img]);
    fireEvent.paste(ta, { clipboardData: { files: [] } });
    expect(a.onAdd).toHaveBeenCalledTimes(1);
  });

  it("con composer propio se ignora", () => {
    render(<App attachments={mk()} composer={<div>propio</div>} />);
    expect(screen.queryByLabelText(defaultLabels.attach)).toBeNull();
  });
});
