// «Añadir» desde la paleta (clic o Intro): al primer hueco del contenedor seleccionado o, si no lo hay, justo detrás
// del step seleccionado en su misma lista (primer nivel o contenedor) o al final del primer nivel.
import { useCallback, useMemo } from 'react';
import { insertionPointFor, type InsertionPoint } from '../../domain';
import { useCatalog, useWorkflow } from '../../state';

export interface PaletteAdd {
  target: InsertionPoint;
  add: (tag: string) => void;
}

export function describeTarget({ slot, after }: InsertionPoint): string {
  if (!slot) return after ? `el primer nivel, tras ${after}` : 'el final del primer nivel';
  const place = slot.key === undefined ? `${slot.stepId} › ${slot.container}` : `${slot.stepId} › ${slot.container}: ${slot.key}`;
  return after ? `${place}, tras ${after}` : place;
}

export function usePaletteAdd(): PaletteAdd {
  const { document, selection, actions } = useWorkflow();
  const { containerSpecs } = useCatalog();
  const target = useMemo(() => insertionPointFor(document, selection, containerSpecs), [document, selection, containerSpecs]);
  const add = useCallback((tag: string) => actions.addStep(tag, target.slot, target.index), [actions, target]);
  return { target, add };
}
