// @vitest-environment jsdom
// Regla de los visores con zoom del chat: rueda = desplazar el hilo; Ctrl/Cmd+rueda = zoom; arrastrar solo con zoom aplicado.
import { afterEach, describe, expect, it, vi } from "vitest";
import { cleanup, render } from "@testing-library/react";
import { useRef } from "react";
import { canPan, useViewerGuards } from "../src/viewerGuards.ts";

afterEach(cleanup);

/** Misma estructura que el bloque Mermaid de Streamdown: marco > vista (cursor: grab) > SVG. */
function Frame({ onWheel, onPointerDown }: { onWheel: (e: Event) => void; onPointerDown: (e: Event) => void }) {
  const ref = useRef<HTMLDivElement>(null);
  useViewerGuards(ref);
  return (
    <div ref={ref} className="atc-md" data-testid="root">
      <div data-streamdown="mermaid" data-testid="frame">
        <div
          data-testid="view"
          ref={(el) => {
            if (!el) return;
            el.onwheel = onWheel;
            el.onpointerdown = onPointerDown;
          }}
        >
          <svg data-testid="svg" />
        </div>
      </div>
      <p data-testid="outside">texto</p>
    </div>
  );
}

const rect = (w: number, h: number) => ({ width: w, height: h, top: 0, left: 0, right: w, bottom: h, x: 0, y: 0, toJSON: () => ({}) }) as DOMRect;

function size(view: HTMLElement, svg: Element, v: [number, number], s: [number, number]) {
  view.getBoundingClientRect = () => rect(...v);
  svg.getBoundingClientRect = () => rect(...s);
}

describe("useViewerGuards", () => {
  it("rueda sin Ctrl sobre el dibujo: no llega al bloque (el navegador desplaza el hilo) y no se cancela", () => {
    const seen = vi.fn();
    const { getByTestId } = render(<Frame onWheel={seen} onPointerDown={() => {}} />);
    const ev = new WheelEvent("wheel", { bubbles: true, cancelable: true, deltaY: 120 });
    getByTestId("svg").dispatchEvent(ev);
    expect(seen).not.toHaveBeenCalled();
    expect(ev.defaultPrevented).toBe(false);
  });

  it("Ctrl o Cmd + rueda llegan al bloque (zoom)", () => {
    const seen = vi.fn();
    const { getByTestId } = render(<Frame onWheel={seen} onPointerDown={() => {}} />);
    getByTestId("svg").dispatchEvent(new WheelEvent("wheel", { bubbles: true, cancelable: true, deltaY: -120, ctrlKey: true }));
    getByTestId("svg").dispatchEvent(new WheelEvent("wheel", { bubbles: true, cancelable: true, deltaY: -120, metaKey: true }));
    expect(seen).toHaveBeenCalledTimes(2);
  });

  it("la rueda fuera del dibujo no se toca", () => {
    const { getByTestId } = render(<Frame onWheel={() => {}} onPointerDown={() => {}} />);
    const outside = vi.fn();
    getByTestId("outside").addEventListener("wheel", outside);
    getByTestId("outside").dispatchEvent(new WheelEvent("wheel", { bubbles: true, deltaY: 50 }));
    expect(outside).toHaveBeenCalledTimes(1);
  });

  it("arrastrar: sin zoom (el dibujo cabe) no empieza; con zoom (rebasa el marco) sí", () => {
    const down = vi.fn();
    const { getByTestId } = render(<Frame onWheel={() => {}} onPointerDown={down} />);
    const view = getByTestId("view");
    const svg = getByTestId("svg");
    size(view, svg, [400, 200], [380, 190]);
    expect(canPan(getByTestId("frame"))).toBe(false);
    svg.dispatchEvent(new Event("pointerdown", { bubbles: true, cancelable: true }));
    expect(down).not.toHaveBeenCalled();
    size(view, svg, [400, 200], [800, 400]);
    expect(canPan(getByTestId("frame"))).toBe(true);
    svg.dispatchEvent(new Event("pointerdown", { bubbles: true, cancelable: true }));
    expect(down).toHaveBeenCalledTimes(1);
  });

  it("el cursor «mano» se marca solo cuando hay algo que mover", () => {
    const { getByTestId } = render(<Frame onWheel={() => {}} onPointerDown={() => {}} />);
    const view = getByTestId("view");
    const svg = getByTestId("svg");
    size(view, svg, [400, 200], [380, 190]);
    svg.dispatchEvent(new Event("pointermove", { bubbles: true }));
    expect(getByTestId("frame").dataset.atcPan).toBe("false");
    size(view, svg, [400, 200], [900, 190]);
    svg.dispatchEvent(new Event("pointermove", { bubbles: true }));
    expect(getByTestId("frame").dataset.atcPan).toBe("true");
  });
});
