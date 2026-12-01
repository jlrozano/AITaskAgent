// Agrupación y filtrado del catálogo para la paleta. Puro.
import type { StepCategory, StepTypeDto } from '../../api/types';

export const CATEGORY_ORDER: readonly StepCategory[] = ['flow', 'llm', 'script', 'csharp', 'system', 'other'];

export const CATEGORY_LABEL: Record<StepCategory, string> = {
  flow: 'Flujo',
  llm: 'LLM',
  script: 'Script',
  csharp: 'C#',
  system: 'Sistema',
  other: 'Otros',
};

export interface PaletteGroup {
  category: StepCategory;
  label: string;
  steps: StepTypeDto[];
}

const normalize = (text: string) =>
  text
    .normalize('NFD')
    .replace(/[̀-ͯ]/g, '')
    .toLowerCase();

/** ¿`text` contiene todos los términos de `query` (sin acentos ni mayúsculas)? Es el buscador común de steps y plantillas. */
export function matchesQuery(text: string, query: string): boolean {
  const haystack = normalize(text);
  return normalize(query).split(/\s+/).filter(Boolean).every((t) => haystack.includes(t));
}

/** Grupos por categoría (en orden fijo, sin los vacíos) con los steps cuyo tag o descripción contienen `query`. */
export function groupSteps(steps: readonly StepTypeDto[], query = ''): PaletteGroup[] {
  const matches = (step: StepTypeDto) => matchesQuery(`${step.tag} ${step.description}`, query);
  return CATEGORY_ORDER.map((category) => ({
    category,
    label: CATEGORY_LABEL[category],
    steps: steps.filter((s) => (CATEGORY_ORDER.includes(s.category) ? s.category : 'other') === category && matches(s)),
  })).filter((g) => g.steps.length > 0);
}
