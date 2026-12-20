// Motor de plantillas de la API simulada (especificación §7): requisitos derivados, validación de parámetros, sustitución
// `${{ params.x }}`, remapeo de ids y candidatos a parámetro. Imita lo esencial del Core; el bueno es el del backend.
import { parameterNameError } from '../domain/templates';
import type { JsonSchema, JsonValue, ParameterCandidateDto, StepNodeDto, TemplateRequirementsDto } from './types';

export const clone = <T>(value: T): T => structuredClone(value);

const REFERENCE = /\$\{\{\s*params\.([A-Za-z_][A-Za-z0-9_]*)\s*\}\}/g;
const ESCAPE = '\u0000ESC\u0000';

/** Recorre los steps (también los anidados) en preorden. */
export function walk(steps: StepNodeDto[], visit: (step: StepNodeDto, isRoot: boolean) => void, isRoot = true): void {
  for (const step of steps) {
    visit(step, isRoot);
    for (const value of Object.values(step.containers ?? {})) {
      for (const list of Array.isArray(value) ? [value] : Object.values(value)) walk(list, visit, false);
    }
  }
}

/** Copia del árbol aplicando `fn` a cada step (el step ya es una copia: se puede mutar). */
export function mapTree(steps: StepNodeDto[], fn: (step: StepNodeDto, isRoot: boolean) => void, isRoot = true): StepNodeDto[] {
  const copy = clone(steps);
  walk(copy, fn, isRoot);
  return copy;
}

export const countSteps = (steps: StepNodeDto[]): number => {
  let n = 0;
  walk(steps, () => n++);
  return n;
};

export function requirementsOf(steps: StepNodeDto[], parameters: JsonSchema | undefined, carriedPrompts: string[]): TemplateRequirementsDto {
  const profiles = new Set<string>();
  const schemas = new Set<string>();
  const prompts = new Set<string>();
  const tools = new Set<string>();
  const literal = (v: JsonValue | string | undefined): v is string => typeof v === 'string' && v !== '' && !v.includes('${{');
  walk(steps, (step) => {
    const profile = step.properties.profileName;
    if (literal(profile)) profiles.add(profile);
    for (const s of [step.inputSchema, step.outputSchema]) if (literal(s)) schemas.add(s);
    for (const key of ['systemPrompt', 'userPrompt']) {
      const p = step.properties[key];
      if (literal(p) && carriedPrompts.includes(p)) prompts.add(p);
    }
    const t = step.properties.tools;
    if (Array.isArray(t)) for (const name of t) if (typeof name === 'string') tools.add(name);
  });
  const profileParameters = Object.entries(parameters?.properties ?? {})
    .filter(([, schema]) => schema['x-editor'] === 'profile' || schema['x-editor'] === 'role')
    .map(([name]) => name);
  return { profiles: [...profiles], profileParameters, schemas: [...schemas], prompts: [...prompts], tools: [...tools] };
}

/** Hash del contenido (sin el nombre): renombrar no cambia nada; editar descripción, steps, parámetros, layout o recursos, sí. */
export function contentHash(content: unknown): string {
  const text = JSON.stringify(content);
  let h = 2166136261;
  for (let i = 0; i < text.length; i++) h = Math.imul(h ^ text.charCodeAt(i), 16777619) >>> 0;
  return h.toString(16).padStart(8, '0').repeat(8);
}

export interface ParameterProblem {
  parameter: string;
  message: string;
}

const typeOk = (type: string | string[] | undefined, value: JsonValue): boolean => {
  const types = type === undefined ? [] : Array.isArray(type) ? type : [type];
  if (types.length === 0) return true;
  return types.some((t) => {
    switch (t) {
      case 'string':
        return typeof value === 'string';
      case 'integer':
        return typeof value === 'number' && Number.isInteger(value);
      case 'number':
        return typeof value === 'number';
      case 'boolean':
        return typeof value === 'boolean';
      case 'array':
        return Array.isArray(value);
      case 'object':
        return typeof value === 'object' && value !== null && !Array.isArray(value);
      case 'null':
        return value === null;
      default:
        return true;
    }
  });
};

/** Valores con los `default` rellenos y los problemas (desconocido, obligatorio sin valor, tipo, mínimo, enum). */
export function resolveParams(
  schema: JsonSchema | undefined,
  given: Record<string, JsonValue>,
): { values: Record<string, JsonValue>; problems: ParameterProblem[] } {
  const properties = schema?.properties ?? {};
  const problems: ParameterProblem[] = [];
  const values: Record<string, JsonValue> = {};
  for (const name of Object.keys(given)) if (!(name in properties)) problems.push({ parameter: name, message: `El parámetro «${name}» no existe en la plantilla.` });
  for (const [name, def] of Object.entries(properties)) {
    const value = name in given ? given[name]! : def.default;
    if (value === undefined) {
      if (schema?.required?.includes(name)) problems.push({ parameter: name, message: `Falta el parámetro obligatorio «${name}».` });
      continue;
    }
    if (!typeOk(def.type, value)) problems.push({ parameter: name, message: `El valor de «${name}» no es de tipo ${[def.type].flat().join(' o ')}.` });
    else if (typeof value === 'number' && def.minimum !== undefined && value < def.minimum) problems.push({ parameter: name, message: `«${name}» debe ser al menos ${def.minimum}.` });
    else if (def.enum && !def.enum.some((e) => JSON.stringify(e) === JSON.stringify(value))) problems.push({ parameter: name, message: `«${name}» no es uno de los valores admitidos.` });
    else values[name] = value;
  }
  return { values, problems };
}

/** Parámetros que nombran las referencias de un valor (claves de objeto incluidas). */
export function referencedParams(value: JsonValue | undefined): string[] {
  const names: string[] = [];
  const scan = (v: JsonValue | undefined) => {
    if (typeof v === 'string') for (const m of v.replaceAll('$${{', ESCAPE).matchAll(REFERENCE)) names.push(m[1]!);
    else if (Array.isArray(v)) v.forEach(scan);
    else if (v && typeof v === 'object')
      for (const [k, x] of Object.entries(v)) {
        scan(k);
        scan(x);
      }
  };
  scan(value);
  return names;
}

const asText = (v: JsonValue): string => (typeof v === 'string' ? v : JSON.stringify(v));

/** Sustituye en un texto: si es exactamente una referencia, el valor conserva su tipo; dentro de un texto va como texto. */
export function substituteText(text: string, params: Record<string, JsonValue>, onMissing: (name: string) => void): JsonValue | undefined {
  const protectedText = text.replaceAll('$${{', ESCAPE);
  const whole = /^\s*\$\{\{\s*params\.([A-Za-z_][A-Za-z0-9_]*)\s*\}\}\s*$/.exec(protectedText);
  if (whole) return params[whole[1]!];
  const replaced = protectedText.replace(REFERENCE, (_m, name: string) => {
    const v = params[name];
    if (v === undefined) {
      onMissing(name);
      return '';
    }
    return asText(v);
  });
  return replaced.replaceAll(ESCAPE, '${{');
}

export function substituteValue(value: JsonValue, params: Record<string, JsonValue>, onMissing: (name: string) => void): JsonValue | undefined {
  if (typeof value === 'string') return substituteText(value, params, onMissing);
  if (Array.isArray(value)) return value.map((v) => substituteValue(v, params, onMissing) ?? null);
  if (value && typeof value === 'object') {
    const out: Record<string, JsonValue> = {};
    for (const [k, v] of Object.entries(value)) {
      const next = substituteValue(v, params, onMissing);
      if (next !== undefined) out[k] = next;
    }
    return out;
  }
  return value;
}

/** Sustituye en todo el árbol: propiedades, schemas por nombre y claves de los mapas de contenedores. */
export function substituteSteps(steps: StepNodeDto[], params: Record<string, JsonValue>, onMissing: (name: string) => void): StepNodeDto[] {
  const text = (s: string) => String(substituteText(s, params, onMissing) ?? '');
  const apply = (step: StepNodeDto): StepNodeDto => {
    const next: StepNodeDto = { ...step, properties: {} };
    for (const [key, value] of Object.entries(step.properties)) {
      const v = substituteValue(value, params, onMissing);
      if (v !== undefined) next.properties[key] = v;
    }
    if (step.inputSchema) next.inputSchema = text(step.inputSchema);
    if (step.outputSchema) next.outputSchema = text(step.outputSchema);
    // Los nombres de hooks y validadores se copian tal cual (no son plantillas).
    if (step.hooks) next.hooks = { ...step.hooks };
    if (step.validators) next.validators = [...step.validators];
    if (step.resultValidators) next.resultValidators = [...step.resultValidators];
    if (step.containers) {
      next.containers = {};
      for (const [name, value] of Object.entries(step.containers)) {
        next.containers[name] = Array.isArray(value)
          ? value.map(apply)
          : Object.fromEntries(Object.entries(value).map(([key, list]) => [text(key), list.map(apply)]));
      }
    }
    return next;
  };
  return steps.map(apply);
}

/** Id viejo → nuevo: `prefijo_id`, y si ya existe, el menor `_n ≥ 2` libre (también contra los ya remapeados). */
export function remapIds(steps: StepNodeDto[], prefix: string | undefined, taken: Set<string>): Map<string, string> {
  const map = new Map<string, string>();
  walk(steps, (step) => {
    const base = prefix ? `${prefix}_${step.id}` : step.id;
    let candidate = base;
    for (let n = 2; taken.has(candidate); n++) candidate = `${base}_${n}`;
    taken.add(candidate);
    map.set(step.id, candidate);
  });
  return map;
}

export function renameIds(steps: StepNodeDto[], ids: Map<string, string>): StepNodeDto[] {
  return mapTree(steps, (step) => {
    step.id = ids.get(step.id) ?? step.id;
  });
}

const CONTEXT_KEY = /context\.(?:set|get)\(\s*["']([^"']+)["']/g;

/** Candidatos a parámetro de una selección (§7.6): perfiles marcados; prompts, `maxIterations` y claves de contexto sin marcar. */
export function candidatesOf(steps: StepNodeDto[], promptNames: string[]): ParameterCandidateDto[] {
  const out: ParameterCandidateDto[] = [];
  const names = new Set<string>();
  const unique = (base: string) => {
    let name = base;
    for (let n = 2; names.has(name); n++) name = `${base}_${n}`;
    names.add(name);
    return name;
  };
  const sanitize = (text: string) => text.replace(/[^A-Za-z0-9_]/g, '_').replace(/^(\d)/, '_$1');
  walk(steps, (step) => {
    const profile = step.properties.profileName;
    if (typeof profile === 'string' && profile && !profile.includes('${{')) {
      out.push({ key: `profileName:${step.id}`, kind: 'profile', stepId: step.id, property: 'profileName', value: profile, suggestedName: unique('perfil'), selected: true });
    }
    for (const property of ['systemPrompt', 'userPrompt']) {
      const p = step.properties[property];
      if (typeof p === 'string' && promptNames.includes(p)) {
        out.push({ key: `prompt:${step.id}:${property}`, kind: 'prompt', stepId: step.id, property, value: p, suggestedName: unique(property), selected: false });
      }
    }
    const max = step.properties.maxIterations;
    if (typeof max === 'number') {
      out.push({ key: `maxIterations:${step.id}`, kind: 'maxIterations', stepId: step.id, property: 'maxIterations', value: max, suggestedName: unique('maxIterations'), selected: false });
    }
    const script = step.properties.script;
    if (typeof script === 'string') {
      for (const match of script.matchAll(CONTEXT_KEY)) {
        const key = match[1]!;
        if (!out.some((c) => c.key === `contextKey:${key}`)) {
          out.push({ key: `contextKey:${key}`, kind: 'contextKey', value: key, suggestedName: unique(sanitize(key)), selected: false });
        }
      }
    }
  });
  return out;
}

/** Reglas de nombres de parámetros de «Guardar como plantilla»; devuelve los errores (vacío = vale). */
export function parameterChoiceErrors(choices: { name: string }[]): string[] {
  const errors: string[] = [];
  const seen = new Set<string>();
  for (const { name } of choices) {
    const error = parameterNameError(name);
    if (error) errors.push(`Parámetro «${name}»: ${error}`);
    else if (seen.has(name)) errors.push(`El parámetro «${name}» está repetido.`);
    seen.add(name);
  }
  return errors;
}

/** Escapa los `${{` literales de un texto a `$${{` (insertar sin valores reproduce la selección original). */
export const escapeLiteral = (text: string): string => text.replaceAll('${{', '$${{');
