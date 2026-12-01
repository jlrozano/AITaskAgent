/** Nivel de feedback del chat: cuánto del interior de cada paso se pinta. El estado conserva siempre todos los datos. */
export type FeedbackLevel = "minimal" | "normal" | "detailed";

/** Filtros de presentación que fija un nivel; un filtro explícito del anfitrión gana siempre al nivel. */
export interface FeedbackPreset {
  showThinking: boolean;
  showToolCalls: boolean;
  toolInspector: boolean;
}

/**
 * `minimal`: solo la fila de cada paso y su resultado. `normal`: añade las llamadas a herramientas (nombre, resumen, tiempo).
 * `detailed`: añade el razonamiento, la entrada y la salida de cada herramienta (inspector).
 */
export const feedbackPresets: Record<FeedbackLevel, FeedbackPreset> = {
  minimal: { showThinking: false, showToolCalls: false, toolInspector: false },
  normal: { showThinking: false, showToolCalls: true, toolInspector: false },
  detailed: { showThinking: true, showToolCalls: true, toolInspector: true },
};
