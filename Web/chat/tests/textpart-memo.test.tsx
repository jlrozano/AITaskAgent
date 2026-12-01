// @vitest-environment jsdom
// Streamdown es `memo` y compara `linkSafety` por referencia: TextPart debe pasarle siempre el mismo objeto, o cada render
// del padre vuelve a analizar y pintar todo el markdown.
import { afterEach, expect, it, vi } from "vitest";
import { cleanup, render } from "@testing-library/react";

const seen = vi.hoisted(() => [] as unknown[]);
vi.mock("streamdown", async (importOriginal) => {
  const mod = await importOriginal<typeof import("streamdown")>();
  return {
    ...mod,
    Streamdown: (p: { linkSafety?: unknown }) => {
      seen.push(p.linkSafety);
      return null;
    },
  };
});

import { TextPart } from "../src/renderers/TextPart.tsx";
import { defaultLabels, type ChatMessage, type RendererContext } from "../src/index.ts";

afterEach(cleanup);

it("TextPart pasa a Streamdown el mismo `linkSafety` en cada render", () => {
  const part = { type: "text" as const, id: "t", text: "hola" };
  const message: ChatMessage = { id: "a1", role: "assistant", status: "done", parts: [part] };
  const ctx: RendererContext = { labels: defaultLabels, busy: false, applyProposal: () => {}, discardProposal: () => {}, answerQuestion: () => {} };
  const { rerender } = render(<TextPart part={part} message={message} ctx={ctx} />);
  rerender(<TextPart part={part} message={message} ctx={{ ...ctx }} />);
  expect(seen.length).toBeGreaterThanOrEqual(2);
  expect(seen[0]).toEqual({ enabled: false });
  expect(seen.at(-1)).toBe(seen[0]);
});
