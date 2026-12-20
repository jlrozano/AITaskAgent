// «Guardar como plantilla»: estado de las filas de candidatos y sus errores. Puro.
import type { ParameterCandidateDto } from '../../api/types';
import { parameterNameError } from '../../domain';

export interface CandidateRow {
  selected: boolean;
  /** Nombre del parámetro. */
  name: string;
  description: string;
}

export type CandidateRows = Record<string, CandidateRow>;

/** Una fila por candidato: marcado solo lo que el servidor marca (los perfiles) y con el nombre propuesto. */
export function initialRows(candidates: readonly ParameterCandidateDto[]): CandidateRows {
  return Object.fromEntries(candidates.map((c) => [c.key, { selected: c.selected, name: c.suggestedName, description: '' }]));
}

/** Error del nombre de cada candidato marcado (reglas del Core y nombres repetidos); los desmarcados no se comprueban. */
export function rowErrors(rows: CandidateRows): Record<string, string> {
  const errors: Record<string, string> = {};
  const seen = new Map<string, string>();
  for (const [key, row] of Object.entries(rows)) {
    if (!row.selected) continue;
    const problem = parameterNameError(row.name);
    if (problem) errors[key] = problem;
    else if (seen.has(row.name)) errors[key] = `«${row.name}» ya es el nombre de otro parámetro.`;
    else seen.set(row.name, key);
  }
  return errors;
}

/** Parámetros que se envían: los candidatos marcados, con su nombre y descripción. */
export function chosenParameters(candidates: readonly ParameterCandidateDto[], rows: CandidateRows): { key: string; name: string; description?: string }[] {
  return candidates
    .filter((c) => rows[c.key]?.selected)
    .map((c) => ({ key: c.key, name: rows[c.key]!.name, ...(rows[c.key]!.description.trim() ? { description: rows[c.key]!.description.trim() } : {}) }));
}

export const KIND_LABEL: Record<ParameterCandidateDto['kind'], string> = {
  profile: 'Perfil',
  prompt: 'Prompt',
  maxIterations: 'Vueltas máximas',
  contextKey: 'Clave de contexto',
};
