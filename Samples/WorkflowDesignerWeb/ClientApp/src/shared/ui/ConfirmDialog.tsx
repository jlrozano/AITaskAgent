import type { ReactNode } from 'react';
import { Button } from './Button';
import { Dialog } from './Dialog';

export interface ConfirmDialogProps {
  title: string;
  /** El contenido va tal cual: quien lo pasa pone sus párrafos. */
  children: ReactNode;
  confirmLabel: string;
  danger?: boolean;
  /** Abierto por defecto; un diálogo siempre montado lo controla con esto. */
  open?: boolean;
  onConfirm: () => void;
  onClose: () => void;
}

/** Confirmación genérica (descartar cambios, borrar). */
export function ConfirmDialog({ title, children, confirmLabel, danger = false, open = true, onConfirm, onClose }: ConfirmDialogProps) {
  return (
    <Dialog
      open={open}
      title={title}
      onClose={onClose}
      footer={
        <>
          <Button onClick={onClose}>Cancelar</Button>
          <Button variant={danger ? 'danger' : 'primary'} onClick={onConfirm}>
            {confirmLabel}
          </Button>
        </>
      }
    >
      {children}
    </Dialog>
  );
}
