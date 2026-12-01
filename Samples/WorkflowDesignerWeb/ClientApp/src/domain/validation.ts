// Validación local e inmediata del documento (la completa la hace el backend con `POST /workflows/validate`).
import type { ValidationErrorDto, WorkflowDocumentDto } from '../api/types';
import { allSteps } from './documentTree';
import { isValidStepId } from './ids';

export type LocalValidationCode =
  | 'empty-id'
  | 'invalid-id'
  | 'duplicate-id'
  | 'nested-depends-on'
  | 'unknown-dependency'
  | 'self-dependency'
  | 'unknown-type'
  | 'cycle';

export interface LocalValidationError extends ValidationErrorDto {
  code: LocalValidationCode;
}

export interface ValidateOptions {
  /** Tags del catálogo: con ellos se detecta un tipo de step desconocido. Vacío o ausente = no se comprueba. */
  knownTags?: ReadonlySet<string>;
}

export function validateDocument(document: WorkflowDocumentDto, { knownTags }: ValidateOptions = {}): LocalValidationError[] {
  const errors: LocalValidationError[] = [];
  const located = allSteps(document);
  const seen = new Set<string>();
  const reported = new Set<string>();

  for (const { step, location } of located) {
    if (step.id === '') {
      errors.push({ code: 'empty-id', message: 'Hay un step sin id.' });
    } else if (!isValidStepId(step.id)) {
      errors.push({ code: 'invalid-id', stepId: step.id, message: `El id «${step.id}» no puede contener «/» ni espacios en los extremos.` });
    }
    if (step.id !== '' && seen.has(step.id) && !reported.has(step.id)) {
      reported.add(step.id);
      errors.push({ code: 'duplicate-id', stepId: step.id, message: `El id «${step.id}» está repetido.` });
    }
    seen.add(step.id);
    if (knownTags && knownTags.size > 0 && step.type !== undefined && !knownTags.has(step.type)) {
      errors.push({ code: 'unknown-type', stepId: step.id, message: `«${step.id}» tiene un tipo desconocido «${step.type}».` });
    }
    if (location.slot !== null && step.dependsOn && step.dependsOn.length > 0) {
      errors.push({
        code: 'nested-depends-on',
        stepId: step.id,
        message: `«${step.id}» está dentro de «${location.slot.stepId}»: «dependsOn» solo se admite en el primer nivel.`,
      });
    }
  }

  const topLevel = new Set(document.steps.map((s) => s.id));
  for (const step of document.steps) {
    for (const dependency of step.dependsOn ?? []) {
      if (dependency === step.id) {
        errors.push({ code: 'self-dependency', stepId: step.id, message: `«${step.id}» depende de sí mismo.` });
      } else if (!topLevel.has(dependency)) {
        const nested = seen.has(dependency);
        errors.push({
          code: 'unknown-dependency',
          stepId: step.id,
          message: nested
            ? `«${step.id}» depende de «${dependency}», que no está en el primer nivel.`
            : `«${step.id}» depende de «${dependency}», que no existe.`,
        });
      }
    }
  }

  const cycle = findCycle(document);
  if (cycle) {
    errors.push({ code: 'cycle', stepId: cycle[0], message: `Hay un ciclo de dependencias: ${cycle.join(' → ')}.` });
  }
  return errors;
}

/** Primer ciclo de `dependsOn` en el primer nivel (lista cerrada: el primero se repite al final), o null. */
export function findCycle(document: WorkflowDocumentDto): string[] | null {
  const deps = new Map(document.steps.map((s) => [s.id, (s.dependsOn ?? []).filter((d) => d !== s.id)]));
  const state = new Map<string, 'visiting' | 'done'>();
  const path: string[] = [];

  const visit = (id: string): string[] | null => {
    const mark = state.get(id);
    if (mark === 'done') return null;
    if (mark === 'visiting') return [...path.slice(path.indexOf(id)), id];
    state.set(id, 'visiting');
    path.push(id);
    for (const next of deps.get(id) ?? []) {
      if (!deps.has(next)) continue;
      const found = visit(next);
      if (found) return found;
    }
    path.pop();
    state.set(id, 'done');
    return null;
  };

  for (const id of deps.keys()) {
    const found = visit(id);
    if (found) return found;
  }
  return null;
}

/** ¿Algún step (de cualquier nivel) trae `dependsOn`? Es YAML heredado: el diseñador ordena por la lista. */
export function hasDependsOn(document: WorkflowDocumentDto): boolean {
  return allSteps(document).some(({ step }) => step.dependsOn !== undefined);
}

/**
 * Orden de ejecución del primer nivel con la misma regla que `YamlPipelineFactory.ValidateAndOrder` (Kahn con cola
 * FIFO): la cola arranca con los steps sin dependencias en orden de declaración y cada dependiente entra al final de
 * la cola cuando se libera su última dependencia (los dependientes de un step, en orden de declaración). Con `A`,
 * `B(dependsOn: A)`, `C` da `A, C, B`. Las dependencias que no existen en el primer nivel se ignoran (el motor las
 * rechaza; aquí ya las marca `validateDocument`). Con un ciclo, los que no se liberan van al final en orden declarado.
 */
export function executionOrder(document: WorkflowDocumentDto): string[] {
  const ids = document.steps.map((s) => s.id);
  const known = new Set(ids);
  const inDegree = new Map(ids.map((id) => [id, 0]));
  const dependents = new Map(ids.map((id): [string, string[]] => [id, []]));
  for (const step of document.steps) {
    for (const dep of step.dependsOn ?? []) {
      if (!known.has(dep)) continue;
      inDegree.set(step.id, inDegree.get(step.id)! + 1);
      dependents.get(dep)!.push(step.id);
    }
  }
  const queue = ids.filter((id) => inDegree.get(id) === 0);
  const order: string[] = [];
  while (queue.length > 0) {
    const id = queue.shift()!;
    order.push(id);
    for (const dependent of dependents.get(id)!) {
      const left = inDegree.get(dependent)! - 1;
      inDegree.set(dependent, left);
      if (left === 0) queue.push(dependent);
    }
  }
  return [...order, ...ids.filter((id) => !order.includes(id))];
}
