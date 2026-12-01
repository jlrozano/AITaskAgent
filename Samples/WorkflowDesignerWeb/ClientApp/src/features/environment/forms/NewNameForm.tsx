import { useState } from 'react';
import { isValidResourceName } from '../../../domain';
import { Button, Field } from '../../../shared/ui';

export interface NewNameFormProps {
  /** «schema», «prompt»: aparece en la etiqueta y en los mensajes. */
  kind: string;
  isTaken: (name: string) => boolean;
  onCreate: (name: string) => void;
}

/** Alta por nombre. El nombre acaba siendo un fichero del workspace: solo `[A-Za-z0-9._-]`, sin `..`. */
export function NewNameForm({ kind, isTaken, onCreate }: NewNameFormProps) {
  const [name, setName] = useState('');
  const [error, setError] = useState<string | null>(null);

  const submit = () => {
    const trimmed = name.trim();
    if (!isValidResourceName(trimmed)) setError('Usa letras, números, «.», «_» o «-» (sin «..», punto final ni nombres reservados como CON o NUL).');
    else if (isTaken(trimmed)) setError(`Ya existe un ${kind} llamado «${trimmed}».`);
    else {
      onCreate(trimmed);
      setName('');
      setError(null);
    }
  };

  return (
    <form
      className="env-newname"
      onSubmit={(e) => {
        e.preventDefault();
        submit();
      }}
    >
      <Field label={`Nombre del nuevo ${kind}`} error={error}>
        {(c) => <input {...c} value={name} onChange={(e) => setName(e.target.value)} />}
      </Field>
      <Button type="submit" size="sm">
        Añadir {kind}
      </Button>
    </form>
  );
}
