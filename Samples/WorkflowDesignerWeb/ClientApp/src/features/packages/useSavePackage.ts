// Guardar el paquete abierto con el aviso que corresponde: lo usan el botón del menú y Ctrl+S.
import { useCallback } from 'react';
import { useToast } from '../../shared/ui';
import { errorMessage, usePackages } from '../../state';

/** Devuelve la acción de guardar. Un conflicto (409) no avisa aquí: abre su diálogo (`PackagePrompts`). */
export function useSavePackage(): () => Promise<void> {
  const { current, save } = usePackages();
  const { show } = useToast();
  return useCallback(async () => {
    if (!current) {
      show('Abre un paquete antes de guardar.', 'warning');
      return;
    }
    try {
      if ((await save()) === 'saved') show(`«${current.name}» guardado.`, 'success');
    } catch (e) {
      show(errorMessage(e), 'error');
    }
  }, [current, save, show]);
}
