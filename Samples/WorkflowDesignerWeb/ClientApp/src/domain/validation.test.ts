import { describe, expect, it } from 'vitest';
import type { WorkflowDocumentDto } from '../api/types';
import { sampleDocument, step } from '../test/documents';
import { findCycle, executionOrder, hasDependsOn, validateDocument } from './validation';

const codes = (doc: WorkflowDocumentDto) => validateDocument(doc).map((e) => [e.code, e.stepId]);

describe('validateDocument', () => {
  it('un documento correcto no tiene errores', () => {
    expect(validateDocument(sampleDocument())).toEqual([]);
  });

  it('detecta ids repetidos (también anidados), vacíos y con barra', () => {
    const doc: WorkflowDocumentDto = {
      name: 'x',
      steps: [step('a'), step('g', 'GroupStep', { containers: { steps: [step('a'), step('a/b'), step('')] } })],
    };
    expect(codes(doc)).toEqual([
      ['duplicate-id', 'a'],
      ['invalid-id', 'a/b'],
      ['empty-id', undefined],
    ]);
  });

  it('dependsOn: solo primer nivel, destino existente y de primer nivel, sin autodependencia', () => {
    const doc: WorkflowDocumentDto = {
      name: 'x',
      steps: [
        step('a', 'LlmStep', { dependsOn: ['a', 'ghost', 'n'] }),
        step('g', 'GroupStep', { containers: { steps: [step('n', 'LlmStep', { dependsOn: ['a'] })] } }),
      ],
    };
    const errors = validateDocument(doc);
    expect(errors.map((e) => e.code)).toEqual(['nested-depends-on', 'self-dependency', 'unknown-dependency', 'unknown-dependency']);
    expect(errors[3]!.message).toMatch(/no está en el primer nivel/);
  });

  it('con los tags del catálogo detecta un tipo de step desconocido, también anidado; sin ellos no lo comprueba', () => {
    const doc: WorkflowDocumentDto = {
      name: 'x',
      steps: [step('a', 'LlmStep'), step('g', 'GroupStep', { containers: { steps: [step('n', 'NoExiste')] } }), { id: 'implicito', properties: {} }],
    };
    const known = new Set(['LlmStep', 'GroupStep']);
    expect(validateDocument(doc, { knownTags: known }).map((e) => [e.code, e.stepId])).toEqual([['unknown-type', 'n']]);
    expect(validateDocument(doc, { knownTags: known })[0]!.message).toBe('«n» tiene un tipo desconocido «NoExiste».');
    expect(validateDocument(doc)).toEqual([]);
    // Un catálogo vacío (aún sin cargar) no marca todo como desconocido.
    expect(validateDocument(doc, { knownTags: new Set() })).toEqual([]);
  });

  it('detecta ciclos y los nombra', () => {
    const doc: WorkflowDocumentDto = {
      name: 'x',
      steps: [step('a', 'LlmStep', { dependsOn: ['c'] }), step('b', 'LlmStep', { dependsOn: ['a'] }), step('c', 'LlmStep', { dependsOn: ['b'] })],
    };
    expect(findCycle(doc)).toEqual(['a', 'c', 'b', 'a']);
    expect(codes(doc)).toEqual([['cycle', 'a']]);
  });
});

describe('executionOrder (regla de YamlPipelineFactory.ValidateAndOrder)', () => {
  it('A, B(dependsOn A), C: el motor ejecuta A, C, B, no el orden escrito', () => {
    // Kahn con cola FIFO: la cola arranca con [A, C] (sin dependencias, en orden declarado); al salir A se libera B y
    // entra DETRÁS de C. Un orden topológico «estable» daría A, B, C, que no es lo que ejecuta el motor.
    const doc: WorkflowDocumentDto = { name: 'x', steps: [step('A'), step('B', 'LlmStep', { dependsOn: ['A'] }), step('C')] };
    expect(executionOrder(doc)).toEqual(['A', 'C', 'B']);
  });

  it('cada dependiente entra en la cola al liberarse su última dependencia', () => {
    const doc: WorkflowDocumentDto = {
      name: 'x',
      steps: [step('c', 'LlmStep', { dependsOn: ['b'] }), step('a'), step('b', 'LlmStep', { dependsOn: ['a'] }), step('d')],
    };
    // Cola inicial [a, d]; a libera b → [d, b]; b libera c.
    expect(executionOrder(doc)).toEqual(['a', 'd', 'b', 'c']);
  });

  it('sin dependsOn es el orden escrito; las dependencias inexistentes se ignoran', () => {
    expect(executionOrder({ name: 'x', steps: [step('b'), step('a'), step('c', 'LlmStep', { dependsOn: ['ghost'] })] })).toEqual(['b', 'a', 'c']);
  });

  it('con un ciclo no se cuelga: añade los restantes en orden', () => {
    const doc: WorkflowDocumentDto = { name: 'x', steps: [step('a', 'LlmStep', { dependsOn: ['b'] }), step('b', 'LlmStep', { dependsOn: ['a'] }), step('z')] };
    expect(executionOrder(doc)).toEqual(['z', 'a', 'b']);
  });
});

describe('hasDependsOn', () => {
  it('detecta dependsOn en cualquier nivel', () => {
    expect(hasDependsOn({ name: 'x', steps: [step('a')] })).toBe(false);
    expect(hasDependsOn({ name: 'x', steps: [step('g', 'GroupStep', { containers: { steps: [step('n', 'LlmStep', { dependsOn: [] })] } })] })).toBe(true);
  });
});
