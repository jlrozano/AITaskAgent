import type { WorkflowDocumentDto } from '../../../api/types';
import { step } from '../../../test/documents';

/** a, b ; grp{ g1, g2 } ; sw{ cases.x: [x1], default: [] }. Lineal: sin dependsOn. */
export function canvasDocument(): WorkflowDocumentDto {
  return {
    name: 'canvas',
    steps: [
      step('a'),
      step('b', 'ScriptStep'),
      step('grp', 'GroupStep', { containers: { steps: [step('g1'), step('g2', 'ScriptStep')] } }),
      step('sw', 'SwitchStep', { properties: { on: 'input.type' }, containers: { cases: { x: [step('x1')] }, default: [] } }),
    ],
  };
}
