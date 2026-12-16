// Geometría del visor Mermaid que react-super-mermaid no resuelve: el alto del marco en línea (para que el diagrama se vea ENTERO
// al cargar, sin recortar) y el factor de zoom de la rueda con Ctrl/Cmd. El zoom y el desplazamiento son de svg-pan-zoom (vía la librería).

export interface Size {
  width: number;
  height: number;
}

/** Margen que deja el ajuste alrededor del dibujo, en píxeles. */
export const FIT_PADDING = 16;

/**
 * Alto del marco en línea: el del dibujo ajustado al ancho (sin ampliar por encima del 100 %), entre `minHeight` y `maxHeight`.
 * Si el dibujo ajustado al ancho es más alto que `maxHeight`, el marco se queda en el máximo y el ajuste lo reduce más:
 * se ve entero, nunca recortado.
 */
export function inlineFrameHeight(content: Size, frameWidth: number, opts: { padding?: number; minHeight?: number; maxHeight?: number } = {}): number {
  const padding = opts.padding ?? FIT_PADDING;
  const minHeight = opts.minHeight ?? 120;
  const maxHeight = Math.max(minHeight, opts.maxHeight ?? 560);
  if (!(content.width > 0) || !(content.height > 0) || !(frameWidth > 0)) return minHeight;
  const scale = Math.min(1, Math.max(1, frameWidth - 2 * padding) / content.width);
  return Math.round(Math.min(maxHeight, Math.max(minHeight, content.height * scale + 2 * padding)));
}

/** Escala del ajuste: el dibujo entero dentro del marco (menos el margen) y nunca por encima del 100 %. */
export function fitScale(content: Size, frame: Size, padding = FIT_PADDING): number {
  if (!(content.width > 0) || !(content.height > 0) || !(frame.width > 0) || !(frame.height > 0)) return 1;
  return Math.min(1, Math.max(1, frame.width - 2 * padding) / content.width, Math.max(1, frame.height - 2 * padding) / content.height);
}

/** Factor de zoom de un evento de rueda: suave y proporcional (trackpad o ratón), acotado por evento. */
export function wheelFactor(deltaY: number, deltaMode = 0): number {
  const px = deltaMode === 1 ? deltaY * 16 : deltaMode === 2 ? deltaY * 400 : deltaY;
  return Math.exp(-Math.max(-300, Math.min(300, px)) * 0.002);
}

/** Porcentaje entero respecto al tamaño real del dibujo (no respecto al ajuste). */
export function realPercent(realZoom: number): number {
  return Number.isFinite(realZoom) && realZoom > 0 ? Math.round(realZoom * 100) : 100;
}
