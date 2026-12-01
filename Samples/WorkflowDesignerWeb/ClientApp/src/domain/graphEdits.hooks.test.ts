import { describe, expect, it } from 'vitest';
import type { WorkflowDocumentDto } from '../api/types';
import { emitYaml } from '../api/mockYaml';
import { findStep } from './documentTree';
import { updateStep } from './graphEdits';

const doc = (): WorkflowDocumentDto => ({
  name: 'h',
  steps: [{ id: 'a', type: 'ScriptStep', properties: { script: 'return 1;' } }],
});

describe('updateStep con hooks, validators y resultValidators', () => {
  it('asigna cada clave y la quita con null, con una lista vacía o con un mapa vacío', () => {
    const set = updateStep(doc(), 'a', { hooks: { onFinalize: 'X' }, validators: ['V'], resultValidators: ['schema:S', 'R'] });
    const step = findStep(set, 'a')!;
    expect(step.hooks).toEqual({ onFinalize: 'X' });
    expect(step.validators).toEqual(['V']);
    expect(step.resultValidators).toEqual(['schema:S', 'R']);

    const kept = updateStep(set, 'a', { properties: { script: 'return 2;' } });
    expect(findStep(kept, 'a')!.hooks).toEqual({ onFinalize: 'X' });

    const none = updateStep(set, 'a', { hooks: {}, validators: [], resultValidators: null });
    const cleared = findStep(none, 'a')!;
    expect('hooks' in cleared).toBe(false);
    expect('validators' in cleared).toBe(false);
    expect('resultValidators' in cleared).toBe(false);
  });

  it('el YAML simulado las escribe tras los schemas y antes de las propiedades', () => {
    const yaml = emitYaml(updateStep(doc(), 'a', { hooks: { postProcess: 'P', onFinalize: 'F' }, validators: ['V1', 'V2'], resultValidators: ['schema:S'] }));
    const lines = yaml.split('\n');
    const from = lines.indexOf('    hooks:');
    expect(lines.slice(from, from + 6)).toEqual([
      '    hooks:',
      '      postProcess: P',
      '      onFinalize: F',
      '    validators: [V1, V2]',
      '    resultValidators: ["schema:S"]',
      '    script: "return 1;"',
    ]);
  });
});
