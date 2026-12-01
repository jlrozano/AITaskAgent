// Asas de una caja en los cuatro lados. Con ConnectionMode.Loose cada una sirve para empezar y para terminar una conexión; las
// flechas dibujadas no dependen de ellas (son flotantes: ver edges/floating.ts).
import { Handle, Position } from '@xyflow/react';

const SIDES = [Position.Top, Position.Right, Position.Bottom, Position.Left] as const;

export function NodeHandles({ isConnectable }: { isConnectable: boolean }) {
  return (
    <>
      {SIDES.map((side) => (
        <Handle key={side} id={side} type="source" position={side} isConnectable={isConnectable} />
      ))}
    </>
  );
}
