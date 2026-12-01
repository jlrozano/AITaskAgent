// Atajos globales de la aplicación: guardar el paquete, deshacer y rehacer. Los del lienzo (Supr, flechas) son del lienzo.
import { useSavePackage } from '../features/packages';
import { useHotkeys } from '../shared/hooks/useHotkeys';
import { useWorkflow } from '../state';

export function useAppShortcuts(): void {
  const { actions } = useWorkflow();
  const save = useSavePackage();

  useHotkeys({
    'mod+s': () => void save(),
    'mod+z': () => actions.undo(),
    'mod+shift+z': () => actions.redo(),
    'mod+y': () => actions.redo(),
  });
}
