// Variables de entorno que quien reciba un paquete o una configuración «sin claves» debe definir (§5.6).
import type { ReactNode } from 'react';
import { Button } from './Button';
import { Dialog } from './Dialog';

export interface VariablesDialogProps {
  names: readonly string[];
  title?: string;
  /** Texto sobre la lista (por defecto, el de un paquete exportado). */
  children?: ReactNode;
  onClose: () => void;
}

export function VariablesDialog({ names, title = 'Variables que debe definir el destinatario', children, onClose }: VariablesDialogProps) {
  return (
    <Dialog
      open
      title={title}
      onClose={onClose}
      footer={
        <Button variant="primary" onClick={onClose}>
          Entendido
        </Button>
      }
    >
      {children ?? <p>El paquete se exportó sin claves. Quien lo use tiene que definir estas variables de entorno:</p>}
      <ul aria-label="Variables a definir">
        {names.map((name) => (
          <li key={name}>
            <code>{name}</code>
          </li>
        ))}
      </ul>
    </Dialog>
  );
}
