import { describe, expect, it } from 'vitest';
import { sampleDocument } from '../test/documents';
import {
  allSteps,
  collectIds,
  findStep,
  isDescendant,
  isTopLevel,
  locateStep,
  parentOf,
  slotsOf,
  stepsInSlot,
  walkSteps,
} from './documentTree';
import { isValidResourceName, isValidStepId, uniqueStepId } from './ids';

describe('documentTree', () => {
  const doc = sampleDocument();

  it('recorre en preorden, con el padre antes que sus hijos', () => {
    expect(collectIds(doc)).toEqual(['a', 'b', 'loop', 'l1', 'l2', 'sw', 'x1', 'y1', 'd1']);
  });

  it('da la ubicación de un step anidado en un mapa', () => {
    expect(locateStep(doc, 'y1')?.location).toEqual({ slot: { stepId: 'sw', container: 'cases', key: 'y' }, index: 0, depth: 1 });
    expect(locateStep(doc, 'l2')?.location).toEqual({ slot: { stepId: 'loop', container: 'steps' }, index: 1, depth: 1 });
  });

  it('encuentra steps y padres', () => {
    expect(findStep(doc, 'd1')?.id).toBe('d1');
    expect(findStep(doc, 'nope')).toBeUndefined();
    expect(parentOf(doc, 'l1')?.id).toBe('loop');
    expect(parentOf(doc, 'a')).toBeNull();
    expect(parentOf(doc, 'nope')).toBeUndefined();
    expect(isTopLevel(doc, 'b')).toBe(true);
    expect(isTopLevel(doc, 'l1')).toBe(false);
  });

  it('sabe si un step está dentro de otro', () => {
    expect(isDescendant(doc, 'sw', 'x1')).toBe(true);
    expect(isDescendant(doc, 'sw', 'sw')).toBe(false);
    expect(isDescendant(doc, 'loop', 'x1')).toBe(false);
  });

  it('enumera los huecos en orden de contenedor y de clave', () => {
    const sw = findStep(doc, 'sw')!;
    expect(slotsOf(sw).map((s) => [s.ref.container, s.ref.key])).toEqual([
      ['cases', 'x'],
      ['cases', 'y'],
      ['default', undefined],
    ]);
    expect(stepsInSlot(doc, { stepId: 'sw', container: 'cases', key: 'x' })?.map((s) => s.id)).toEqual(['x1']);
    expect(stepsInSlot(doc, { stepId: 'sw', container: 'cases' })).toBeUndefined();
    expect(stepsInSlot(doc, null)).toBe(doc.steps);
  });

  it("'skip' no entra en los hijos", () => {
    const seen: string[] = [];
    walkSteps(doc, (s) => {
      seen.push(s.id);
      return s.id === 'loop' ? 'skip' : undefined;
    });
    expect(seen).not.toContain('l1');
    expect(allSteps(doc)).toHaveLength(9);
  });
});

describe('ids', () => {
  it('genera <tag>_<n> sin repetir', () => {
    const doc = sampleDocument();
    expect(uniqueStepId(doc, 'LlmStep')).toBe('LlmStep_1');
    expect(uniqueStepId(['LlmStep_1', 'LlmStep_2'], 'LlmStep')).toBe('LlmStep_3');
    expect(uniqueStepId([], undefined)).toBe('GroupStep_1');
    expect(uniqueStepId([], 'a/b c')).toBe('a_b_c_1');
  });

  it('valida ids y nombres de recurso', () => {
    expect(isValidStepId('ok_1')).toBe(true);
    expect(isValidStepId('a/b')).toBe(false);
    expect(isValidStepId('')).toBe(false);
    expect(isValidResourceName('flow-1.v2')).toBe(true);
    expect(isValidResourceName('../x')).toBe(false);
    expect(isValidResourceName('a b')).toBe(false);
    // RN-01: punto final, nombres de dispositivo de Windows (con o sin extensión), `.` solo y más de 100 caracteres.
    for (const bad of ['a.', '.', 'CON', 'nul.md', 'Com1', 'lpt9.txt', 'a'.repeat(101)]) expect(isValidResourceName(bad)).toBe(false);
    for (const good of ['console', 'a'.repeat(100), '.hidden', 'comx', 'com10']) expect(isValidResourceName(good)).toBe(true);
  });
});
