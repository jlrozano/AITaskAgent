import { describe, expect, it } from 'vitest';
import type { WorkflowDocumentDto } from '../api/types';
import { sampleDocument, specs, step } from '../test/documents';
import { collectIds, findStep, stepsInSlot } from './documentTree';
import { moveStep } from './graphEdits';
import { describeMoveSlot, moveByOffset, moveDestinations, moveOutTarget, planDuplicate } from './stepMenu';

const doc = sampleDocument();
const labels = (document: WorkflowDocumentDto, id: string) => moveDestinations(document, id, specs).map((d) => d.label);

describe('moveByOffset', () => {
  it('sube y baja dentro de su lista (raíz y contenedor); null en los extremos', () => {
    expect(moveByOffset(doc, 'b', -1)).toEqual({ slot: null, index: 0 });
    expect(moveByOffset(doc, 'b', 1)).toEqual({ slot: null, index: 2 });
    expect(moveByOffset(doc, 'a', -1)).toBeNull();
    expect(moveByOffset(doc, 'sw', 1)).toBeNull();
    expect(moveByOffset(doc, 'l2', -1)).toEqual({ slot: { stepId: 'loop', container: 'steps' }, index: 0 });
    expect(moveByOffset(doc, 'l2', 1)).toBeNull();
    expect(moveByOffset(doc, 'nope', 1)).toBeNull();
  });

  it('el índice entregado a moveStep da el orden esperado', () => {
    const down = moveByOffset(doc, 'a', 1)!;
    expect(moveStep(doc, 'a', down.slot, down.index).steps.map((s) => s.id)).toEqual(['b', 'a', 'loop', 'sw']);
    const up = moveByOffset(doc, 'sw', -1)!;
    expect(moveStep(doc, 'sw', up.slot, up.index).steps.map((s) => s.id)).toEqual(['a', 'b', 'sw', 'loop']);
  });
});

describe('moveDestinations', () => {
  it('ofrece la raíz y los huecos ajenos con su ruta; no el hueco actual', () => {
    expect(labels(doc, 'l1')).toEqual(['Raíz', 'sw › cases: x', 'sw › cases: y', 'sw › default']);
    expect(labels(doc, 'a')).toEqual(['loop › steps', 'sw › cases: x', 'sw › cases: y', 'sw › default']);
  });

  it('excluye el propio step y su subárbol', () => {
    expect(labels(doc, 'loop')).toEqual(['sw › cases: x', 'sw › cases: y', 'sw › default']);
    const nested: WorkflowDocumentDto = {
      name: 'n',
      steps: [step('outer', 'LoopStep', { containers: { steps: [step('inner', 'LoopStep', { containers: { steps: [] } })] } }), step('z')],
    };
    expect(labels(nested, 'outer')).toEqual([]);
    expect(labels(nested, 'inner')).toEqual(['Raíz']);
    expect(labels(nested, 'z')).toEqual(['outer › steps', 'inner › steps']);
  });

  it('incluye los huecos de lista que el catálogo declara y el documento aún no tiene, y moveStep los crea', () => {
    const noDefault: WorkflowDocumentDto = { name: 'n', steps: [step('a'), step('sw', 'SwitchStep', { containers: { cases: { x: [] } } })] };
    const dest = moveDestinations(noDefault, 'a', specs);
    expect(dest.map((d) => d.label)).toEqual(['sw › cases: x', 'sw › default']);
    const moved = moveStep(noDefault, 'a', dest[1]!.slot, undefined, specs);
    expect(stepsInSlot(moved, dest[1]!.slot)?.map((s) => s.id)).toEqual(['a']);
  });

  it('cada destino lo acepta moveStep', () => {
    for (const id of collectIds(doc)) {
      for (const d of moveDestinations(doc, id, specs)) expect(() => moveStep(doc, id, d.slot, undefined, specs)).not.toThrow();
    }
  });

  it('describeMoveSlot', () => {
    expect(describeMoveSlot(null)).toBe('Raíz');
    expect(describeMoveSlot({ stepId: 'p', container: 'branches' })).toBe('p › branches');
  });
});

describe('moveOutTarget', () => {
  it('lleva al nivel superior justo detrás del contenedor; null en el primer nivel', () => {
    expect(moveOutTarget(doc, 'l1')).toEqual({ slot: null, index: 3 });
    expect(moveOutTarget(doc, 'a')).toBeNull();
    const deep: WorkflowDocumentDto = {
      name: 'd',
      steps: [step('outer', 'LoopStep', { containers: { steps: [step('inner', 'LoopStep', { containers: { steps: [step('leaf')] } }), step('after')] } })],
    };
    expect(moveOutTarget(deep, 'leaf')).toEqual({ slot: { stepId: 'outer', container: 'steps' }, index: 1 });
    const out = moveOutTarget(deep, 'leaf')!;
    expect(stepsInSlot(moveStep(deep, 'leaf', out.slot, out.index), out.slot)?.map((s) => s.id)).toEqual(['inner', 'leaf', 'after']);
  });
});

describe('planDuplicate', () => {
  it('copia un step simple justo detrás, con id nuevo y sin dependsOn', () => {
    const plan = planDuplicate(doc, 'b')!;
    expect(plan).toMatchObject({ slot: null, index: 2, step: { id: 'b_1', type: 'ScriptStep' } });
    expect(plan.step.dependsOn).toBeUndefined();
    expect(findStep(doc, 'b')?.dependsOn).toEqual(['a']);
  });

  it('copia el subárbol con ids únicos en todo el documento (también al repetir)', () => {
    const plan = planDuplicate(doc, 'sw')!;
    const ids = [plan.step.id, ...Object.values(plan.step.containers!.cases as Record<string, { id: string }[]>).flat().map((s) => s.id), ...(plan.step.containers!.default as { id: string }[]).map((s) => s.id)];
    expect(ids).toEqual(['sw_1', 'x1_1', 'y1_1', 'd1_1']);
    expect(ids.some((id) => collectIds(doc).includes(id))).toBe(false);
    expect(Object.keys(plan.step.containers!.cases)).toEqual(['x', 'y']);
    // El original no cambia y la copia no comparte referencias con él.
    expect(findStep(doc, 'sw')?.containers?.default).toHaveLength(1);
    expect(plan.step.containers).not.toBe(findStep(doc, 'sw')!.containers);
    const withCopy = { ...doc, steps: [...doc.steps, plan.step] };
    expect(new Set(collectIds(withCopy)).size).toBe(collectIds(withCopy).length);
    expect(planDuplicate(withCopy, 'sw')!.step.id).toBe('sw_2');
  });

  it('un step anidado se copia en su misma lista', () => {
    expect(planDuplicate(doc, 'l1')).toMatchObject({ slot: { stepId: 'loop', container: 'steps' }, index: 1, step: { id: 'l1_1' } });
    expect(planDuplicate(doc, 'nope')).toBeNull();
  });
});
