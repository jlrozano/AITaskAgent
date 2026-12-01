// Tipos de arista del lienzo. Constante de módulo: xyflow avisa si el objeto cambia entre renders.
import type { EdgeTypes } from '@xyflow/react';
import { SequenceEdge } from './SequenceEdge';

export const edgeTypes = { sequence: SequenceEdge } satisfies EdgeTypes;
