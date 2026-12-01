// Diálogo para pedir un nombre de paquete (nuevo, guardar como, renombrar, importar): valida en vivo `[A-Za-z0-9._-]+`.
import type { ReactNode } from 'react';
import { NameDialog as BaseNameDialog } from '../../shared/ui';
import { validatePackageName } from './packageNames';

export interface NameDialogProps {
  title: string;
  initial: string;
  /** Nombres ya usados (no se admite repetirlos). */
  existing: readonly string[];
  confirmLabel: string;
  onConfirm: (name: string) => void;
  onClose: () => void;
  /** Texto bajo el campo (por defecto, los caracteres admitidos). */
  hint?: ReactNode;
  /** Más campos bajo el nombre (dentro del formulario). */
  extra?: ReactNode;
  /** Algo de `extra` no es válido: no se puede confirmar. */
  blocked?: boolean;
}

export function NameDialog({ existing, ...rest }: NameDialogProps) {
  return <BaseNameDialog {...rest} label="Nombre del paquete" validate={(name) => validatePackageName(name, existing)} />;
}
