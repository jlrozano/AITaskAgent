// Botones de la vista Configuración que hablan con la biblioteca: «Guardar como configuración…» y «Aplicar configuración…».
// La composición de la app los pasa a `EnvironmentPanel` como `extraActions` (las features no se importan entre sí).
import { useState } from 'react';
import { Button } from '../../shared/ui';
import { usePackages } from '../../state';
import { ApplyConfigDialog } from './ApplyConfigDialog';
import { SaveAsConfigDialog } from './SaveAsConfigDialog';

export function ConfigLibraryActions() {
  const { current } = usePackages();
  const [dialog, setDialog] = useState<'save' | 'apply' | null>(null);
  const close = () => setDialog(null);
  return (
    <>
      <Button size="sm" onClick={() => setDialog('save')} disabled={!current} title="Copia la configuración de este paquete a la biblioteca">
        Guardar como configuración…
      </Button>
      <Button
        size="sm"
        onClick={() => setDialog('apply')}
        disabled={!current || current.readOnly}
        title={current?.readOnly ? 'El paquete está abierto en solo lectura.' : 'Copia una configuración de la biblioteca a este paquete'}
      >
        Aplicar configuración…
      </Button>
      {dialog === 'save' && <SaveAsConfigDialog onClose={close} />}
      {dialog === 'apply' && <ApplyConfigDialog onClose={close} />}
    </>
  );
}
