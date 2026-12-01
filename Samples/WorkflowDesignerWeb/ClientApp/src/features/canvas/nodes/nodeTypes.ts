// Tipos de nodo del lienzo. Constante de módulo: xyflow avisa si el objeto cambia entre renders.
import type { NodeTypes } from '@xyflow/react';
import { ContainerNode } from './ContainerNode';
import { LaneNode } from './LaneNode';
import { StepNode } from './StepNode';

export const nodeTypes = { step: StepNode, container: ContainerNode, lane: LaneNode } satisfies NodeTypes;
