// Documentos de prueba compartidos por los tests de domain/ y state/.
import type { ContainerSpecDto, StepNodeDto, WorkflowDocumentDto } from '../api/types';
import { mockCatalog } from '../api/mockData';
import type { ContainerSpecLookup } from '../domain';

export const step = (id: string, type = 'LlmStep', extra: Partial<StepNodeDto> = {}): StepNodeDto => ({
  id,
  type,
  properties: {},
  ...extra,
});

/** a → b (dependsOn) ; loop{ l1, l2 } depende de b ; sw{ cases.x: [x1], cases.y: [y1], default: [d1] }. */
export function sampleDocument(): WorkflowDocumentDto {
  return {
    name: 'sample',
    steps: [
      step('a'),
      step('b', 'ScriptStep', { dependsOn: ['a'] }),
      step('loop', 'LoopStep', { dependsOn: ['b'], containers: { steps: [step('l1'), step('l2', 'BreakStep')] } }),
      step('sw', 'SwitchStep', {
        properties: { on: 'input.type' },
        containers: { cases: { x: [step('x1')], y: [step('y1')] }, default: [step('d1')] },
      }),
    ],
  };
}

export const specs: ContainerSpecLookup = (tag) => mockCatalog.steps.find((s) => s.tag === tag)?.containers;

export const containersOf = (tag: string): ContainerSpecDto[] => [...(specs(tag) ?? [])];
