// Diálogo para pedir un nombre (paquete, configuración…): valida en vivo con la función que le pasa quien lo usa.
import { useState, type FormEvent, type ReactNode } from 'react';
import { Button } from './Button';
import { Dialog } from './Dialog';
import { Field } from './Field';

export interface NameDialogProps {
  title: string;
  initial: string;
  /** Mensaje de error del nombre o null si vale. */
  validate: (name: string) => string | null;
  confirmLabel: string;
  onConfirm: (name: string) => void;
  onClose: () => void;
  /** Texto bajo el campo (por defecto, los caracteres admitidos). */
  hint?: ReactNode;
  /** Etiqueta del campo. */
  label?: string;
  /** Más campos bajo el nombre (dentro del formulario). */
  extra?: ReactNode;
  /** Algo de `extra` no es válido: no se puede confirmar. */
  blocked?: boolean;
  busy?: boolean;
}

export function NameDialog({
  title,
  initial,
  validate,
  confirmLabel,
  onConfirm,
  onClose,
  hint = 'Letras, números, «.», «_» y «-».',
  label = 'Nombre',
  extra,
  blocked = false,
  busy = false,
}: NameDialogProps) {
  const [name, setName] = useState(initial);
  const error = validate(name);
  const disabled = error !== null || blocked;
  const submit = (event: FormEvent) => {
    event.preventDefault();
    if (!disabled) onConfirm(name);
  };

  return (
    <Dialog
      open
      title={title}
      onClose={onClose}
      footer={
        <>
          <Button onClick={onClose}>Cancelar</Button>
          <Button variant="primary" onClick={() => !disabled && onConfirm(name)} disabled={disabled} busy={busy}>
            {confirmLabel}
          </Button>
        </>
      }
    >
      <form onSubmit={submit}>
        <Field label={label} hint={hint} error={name !== '' ? error : null}>
          {(control) => <input {...control} autoFocus value={name} onChange={(e) => setName(e.target.value)} />}
        </Field>
        {extra}
      </form>
    </Dialog>
  );
}
