// Contrato de arrastrar y soltar entre features que no se importan entre sí (paleta → lienzo).
// La paleta pone el tag en el DataTransfer con este tipo; el lienzo lo lee al soltar y llama a addStep.

export const STEP_TAG_MIME = 'application/x-workflow-step-tag';

export function setDraggedStepTag(dataTransfer: DataTransfer, tag: string): void {
  dataTransfer.setData(STEP_TAG_MIME, tag);
  dataTransfer.setData('text/plain', tag);
  dataTransfer.effectAllowed = 'copy';
}

/** Tag arrastrado desde la paleta, o null si lo que se suelta es otra cosa. */
export function getDraggedStepTag(dataTransfer: DataTransfer): string | null {
  const tag = dataTransfer.getData(STEP_TAG_MIME);
  return tag || null;
}

export function isStepDrag(dataTransfer: DataTransfer): boolean {
  return Array.from(dataTransfer.types).includes(STEP_TAG_MIME);
}

// Plantillas de la biblioteca (P3b): se arrastran igual que un tipo de step, con otro tipo de dato; el lienzo, al soltar, no
// inserta nada por sí mismo: pide el diálogo de parámetros con el hueco bajo el cursor.
export const TEMPLATE_NAME_MIME = 'application/x-workflow-template-name';

export function setDraggedTemplate(dataTransfer: DataTransfer, name: string): void {
  dataTransfer.setData(TEMPLATE_NAME_MIME, name);
  dataTransfer.setData('text/plain', name);
  dataTransfer.effectAllowed = 'copy';
}

/** Nombre de la plantilla arrastrada desde la paleta, o null si lo que se suelta es otra cosa. */
export function getDraggedTemplate(dataTransfer: DataTransfer): string | null {
  const name = dataTransfer.getData(TEMPLATE_NAME_MIME);
  return name || null;
}

export function isTemplateDrag(dataTransfer: DataTransfer): boolean {
  return Array.from(dataTransfer.types).includes(TEMPLATE_NAME_MIME);
}
