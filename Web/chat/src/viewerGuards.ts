// Regla de los visores con zoom dentro del chat: la rueda desplaza el hilo; el zoom con rueda es solo con Ctrl/Cmd (el pellizco del
// trackpad llega como rueda con Ctrl); arrastrar mueve el dibujo solo si hay algo que mover (zoom aplicado); el gesto táctil vertical
// desplaza el hilo (CSS `touch-action: pan-y`, en chat.css). Streamdown atrapa la rueda del bloque Mermaid con un listener no pasivo y
// `preventDefault`, y empieza a arrastrar siempre: estos listeners en fase de captura, sobre el contenedor del markdown, cortan esos
// eventos ANTES de que lleguen al bloque; el scroll por defecto del navegador no se toca (los nuestros son pasivos).
import { useEffect, type RefObject } from "react";

/** Zona de zoom y arrastre del bloque Mermaid de Streamdown (el SVG dibujado). */
export const PAN_ZOOM_SELECTOR = '[data-streamdown="mermaid"]';

const frameOf = (t: EventTarget | null, root: HTMLElement): HTMLElement | null => {
  if (!(t instanceof Element) || !root.contains(t)) return null;
  return t.closest<HTMLElement>(PAN_ZOOM_SELECTOR);
};

/** Hay algo que mover: el dibujo, ya escalado, rebasa el marco en algún eje. Sin zoom (cabe entero) no se arrastra. */
export function canPan(frame: HTMLElement): boolean {
  const view = frame.firstElementChild;
  const svg = frame.querySelector("svg");
  if (!view || !svg) return false;
  const a = view.getBoundingClientRect();
  const b = svg.getBoundingClientRect();
  return b.width > a.width + 1 || b.height > a.height + 1;
}

export function useViewerGuards(ref: RefObject<HTMLElement | null>): void {
  useEffect(() => {
    const root = ref.current;
    if (!root) return undefined;
    const onWheel = (e: WheelEvent) => {
      if (e.ctrlKey || e.metaKey) return;
      if (frameOf(e.target, root)) e.stopPropagation();
    };
    const onPointerDown = (e: PointerEvent) => {
      const frame = frameOf(e.target, root);
      if (frame && !canPan(frame)) e.stopPropagation();
    };
    // El cursor «mano» solo cuando arrastrar sirve para algo.
    const onPointerMove = (e: PointerEvent) => {
      const frame = frameOf(e.target, root);
      if (frame) frame.dataset.atcPan = canPan(frame) ? "true" : "false";
    };
    root.addEventListener("wheel", onWheel, { capture: true, passive: true });
    root.addEventListener("pointerdown", onPointerDown, { capture: true });
    root.addEventListener("pointermove", onPointerMove, { capture: true, passive: true });
    return () => {
      root.removeEventListener("wheel", onWheel, { capture: true });
      root.removeEventListener("pointerdown", onPointerDown, { capture: true });
      root.removeEventListener("pointermove", onPointerMove, { capture: true });
    };
  }, [ref]);
}
