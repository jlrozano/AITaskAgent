// Clave de un contenedor de tipo mapa (p. ej. un case de SwitchStep): nombre editable y baja.
import { useState } from 'react';
import { Button, Field } from '../../shared/ui';

export interface MapKeyRowProps {
  keyName: string;
  validate: (candidate: string) => string | null;
  onRename: (to: string) => void;
  onRemove: () => void;
}

export function MapKeyRow({ keyName, validate, onRename, onRemove }: MapKeyRowProps) {
  const [draft, setDraft] = useState(keyName);
  const [seen, setSeen] = useState(keyName);
  if (seen !== keyName) {
    setSeen(keyName);
    setDraft(keyName);
  }
  const error = validate(draft);
  const commit = () => {
    if (draft !== keyName && error === null) onRename(draft);
  };
  return (
    <div className="inspector-key">
      <Field label="Clave" error={error} className="inspector-key__field">
        {(control) => (
          <input
            {...control}
            type="text"
            value={draft}
            onChange={(e) => setDraft(e.target.value)}
            onBlur={commit}
            onKeyDown={(e) => {
              if (e.key === 'Enter') commit();
              if (e.key === 'Escape') setDraft(keyName);
            }}
          />
        )}
      </Field>
      <Button size="sm" variant="danger" aria-label={`Quitar clave ${keyName}`} onClick={onRemove}>
        Quitar clave
      </Button>
    </div>
  );
}
