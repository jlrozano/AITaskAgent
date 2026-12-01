// Diálogos de plantillas que se abren desde otras features sin importarlas (§10): la paleta y la vista Biblioteca piden
// «insertar», el lienzo pide «guardar como plantilla», y la app monta los diálogos (`features/templates`) en un solo sitio.
// También lleva el contador que avisa de que la biblioteca de plantillas cambió (listas y orígenes se vuelven a leer).
import { createContext, useCallback, useContext, useMemo, useState, type ReactNode } from 'react';
import type { XYPosition } from '../api/types';
import type { SlotRef } from '../domain';

/** Dónde se soltó la plantilla con el cursor: hueco, posición en su lista y, en el primer nivel, el punto del lienzo (`at`). */
export interface InsertTarget {
  slot: SlotRef | null;
  index?: number;
  at?: XYPosition;
}

export interface InsertRequest {
  template: string;
  /** Ausente (clic): rige la regla de inserción de la paleta con la selección de ese momento. */
  target?: InsertTarget;
}

export interface TemplateUiValue {
  insertRequest: InsertRequest | null;
  requestInsert: (template: string, target?: InsertTarget) => void;
  closeInsert: () => void;
  /** Ids de la selección que se quiere guardar como plantilla (un step, o hermanos consecutivos). */
  saveRequest: { stepIds: string[] } | null;
  requestSave: (stepIds: string[]) => void;
  closeSave: () => void;
  /** Sube cuando la biblioteca de plantillas cambia (crear, insertar, editar, renombrar, borrar, importar). */
  templatesRevision: number;
  notifyTemplatesChanged: () => void;
}

const TemplateUiContext = createContext<TemplateUiValue | null>(null);

export function TemplateUiProvider({ children }: { children: ReactNode }) {
  const [insertRequest, setInsert] = useState<InsertRequest | null>(null);
  const [saveRequest, setSave] = useState<{ stepIds: string[] } | null>(null);
  const [templatesRevision, setRevision] = useState(0);
  const requestInsert = useCallback((template: string, target?: InsertTarget) => setInsert({ template, ...(target ? { target } : {}) }), []);
  const closeInsert = useCallback(() => setInsert(null), []);
  const requestSave = useCallback((stepIds: string[]) => setSave({ stepIds }), []);
  const closeSave = useCallback(() => setSave(null), []);
  const notifyTemplatesChanged = useCallback(() => setRevision((n) => n + 1), []);
  const value = useMemo(
    () => ({ insertRequest, requestInsert, closeInsert, saveRequest, requestSave, closeSave, templatesRevision, notifyTemplatesChanged }),
    [insertRequest, requestInsert, closeInsert, saveRequest, requestSave, closeSave, templatesRevision, notifyTemplatesChanged],
  );
  return <TemplateUiContext.Provider value={value}>{children}</TemplateUiContext.Provider>;
}

export function useTemplateUi(): TemplateUiValue {
  const value = useContext(TemplateUiContext);
  if (!value) throw new Error('useTemplateUi() necesita un <TemplateUiProvider> por encima.');
  return value;
}
