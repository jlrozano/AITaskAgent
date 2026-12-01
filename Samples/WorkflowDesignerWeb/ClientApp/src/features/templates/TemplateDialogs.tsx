// Monta en un solo sitio los diálogos de plantillas que otras features piden por `useTemplateUi()` (la paleta, la vista
// Biblioteca y el lienzo no se importan entre sí): insertar con parámetros y guardar la selección como plantilla.
import { useTemplateUi } from '../../state';
import { InsertTemplateDialog } from './InsertTemplateDialog';
import { SaveAsTemplateDialog } from './SaveAsTemplateDialog';
import type { ParametersFormComponent } from './types';

export interface TemplateDialogsProps {
  /** Formulario de parámetros (el del inspector): lo pasa la app. */
  ParametersForm: ParametersFormComponent;
}

export function TemplateDialogs({ ParametersForm }: TemplateDialogsProps) {
  const { insertRequest, saveRequest } = useTemplateUi();
  return (
    <>
      {insertRequest && <InsertTemplateDialog key={insertRequest.template} request={insertRequest} ParametersForm={ParametersForm} />}
      {saveRequest && <SaveAsTemplateDialog stepIds={saveRequest.stepIds} />}
    </>
  );
}
