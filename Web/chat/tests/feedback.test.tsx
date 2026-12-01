// @vitest-environment jsdom
// Nivel de feedback: minimal (solo pasos), normal (+ tools), detailed (+ razonamiento, entrada del paso); un filtro explícito gana.
import { afterEach, describe, expect, it, vi } from "vitest";
import { cleanup, render, screen } from "@testing-library/react";
import { MessageList, chatReducer, defaultLabels, initialState, type ChatMessage, type ChatState, type FeedbackLevel, type RendererContext, type ServerEvent } from "../src/index.ts";

afterEach(cleanup);

const ctx = (over: Partial<RendererContext> = {}): RendererContext => ({ labels: defaultLabels, busy: false, applyProposal: vi.fn(), discardProposal: vi.fn(), answerQuestion: vi.fn(), ...over });

function run(events: Array<Record<string, unknown>>): ChatState {
  let s = chatReducer(initialState, { type: "assistant.begin", id: "a" });
  events.forEach((e, seq) => {
    s = chatReducer(s, { type: "event", event: { turnId: "t1", seq, ...e } as ServerEvent });
  });
  return s;
}

const state = run([
  { type: "step.started", stepId: "s1", name: "Borrador", kind: "llm", attempt: 1 },
  { type: "thinking.delta", text: "pienso" },
  { type: "tool.started", callId: "c1", name: "leer", stepId: "s1" },
  { type: "tool.completed", callId: "c1", name: "leer", ok: true, stepId: "s1" },
  { type: "step.completed", stepId: "s1", ok: true },
]);
const msg: ChatMessage = state.messages[0]!;

const show = (level: FeedbackLevel | undefined, props: Partial<React.ComponentProps<typeof MessageList>> = {}) =>
  render(<MessageList messages={[msg]} ctx={ctx()} {...(level ? { feedbackLevel: level } : {})} {...props} />);

describe("panel de pasos al terminar", () => {
  const open = (level: FeedbackLevel | undefined) => {
    show(level);
    return screen.getByTestId("steps-panel").getAttribute("data-open");
  };
  it("normal y detailed lo dejan abierto; minimal y sin nivel lo pliegan como siempre", () => {
    expect(open("normal")).toBe("true");
    cleanup();
    expect(open("detailed")).toBe("true");
    cleanup();
    expect(open("minimal")).toBe("false");
    cleanup();
    expect(open(undefined)).toBe("false");
  });
});

describe("feedbackLevel", () => {
  it("minimal: ni razonamiento, ni tools, ni entrada", () => {
    show("minimal");
    expect(screen.queryByTestId("flow-thinking")).toBeNull();
    expect(screen.queryByText("leer")).toBeNull();
  });
  it("normal: tools sí; razonamiento no", () => {
    show("normal");
    expect(screen.queryByTestId("flow-thinking")).toBeNull();
    expect(screen.getAllByText(/leer/).length).toBeGreaterThan(0);
  });
  it("detailed: razonamiento", () => {
    show("detailed");
    expect(screen.getByTestId("flow-thinking")).toBeTruthy();
  });
  it("un filtro explícito gana al nivel", () => {
    show("detailed", { showThinking: false });
    expect(screen.queryByTestId("flow-thinking")).toBeNull();
  });
  it("sin nivel: comportamiento de siempre (razonamiento y tools sí)", () => {
    show(undefined);
    expect(screen.getByTestId("flow-thinking")).toBeTruthy();
  });
});
