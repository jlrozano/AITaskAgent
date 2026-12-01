// Confirmación antes de borrar un contenedor con steps dentro.
import { ConfirmDialog } from '../../shared/ui';
import type { PendingDelete } from './useCanvasHandlers';

export interface ConfirmDeleteDialogProps {
  pending: PendingDelete | null;
  onConfirm: () => void;
  onCancel: () => void;
}

export function ConfirmDeleteDialog({ pending, onConfirm, onCancel }: ConfirmDeleteDialogProps) {
  return (
    <ConfirmDialog open={pending !== null} title="Borrar step" confirmLabel="Borrar" danger onConfirm={onConfirm} onClose={onCancel}>
      {pending && (
        <p>
          «{pending.id}» contiene {pending.descendants} {pending.descendants === 1 ? 'step' : 'steps'}, que también se borrarán.
        </p>
      )}
    </ConfirmDialog>
  );
}
