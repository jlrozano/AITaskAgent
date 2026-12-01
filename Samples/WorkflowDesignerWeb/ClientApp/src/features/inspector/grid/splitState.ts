// Porcentaje del divisor nombre|valor de las rejillas del inspector, recordado en localStorage (tolerante: sin almacenamiento, el defecto).
const KEY = 'workflowDesigner.inspectorSplit.v1';
export const DEFAULT_SPLIT = 38;

export function loadSplit(): number {
  try {
    const value = Number(window.localStorage.getItem(KEY));
    return Number.isFinite(value) && value >= 15 && value <= 85 ? value : DEFAULT_SPLIT;
  } catch {
    return DEFAULT_SPLIT;
  }
}

export function saveSplit(percent: number): void {
  try {
    window.localStorage.setItem(KEY, String(Math.round(percent * 10) / 10));
  } catch {
    // Modo privado o almacenamiento bloqueado: el divisor funciona igual, solo no se recuerda.
  }
}
