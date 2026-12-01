// Cabecera del step: id editable (se aplica al salir del campo o con Intro) y tag de solo lectura con su descripción.
import { useState } from 'react';
import type { PluginOriginDto } from '../../api/types';
import { Button, Field } from '../../shared/ui';

export interface StepHeaderProps {
  id: string;
  /** Tag a mostrar (el implícito, «GroupStep», si el step no lo tiene). */
  tag: string;
  implicit: boolean;
  description?: string;
  /** El plugin que aporta el tipo del step, si lo hay. */
  plugin?: PluginOriginDto;
  /** Motivo por el que un id no vale, o null. */
  validateId: (candidate: string) => string | null;
  onRename: (newId: string) => void;
  onRemove: () => void;
}

export function StepHeader({ id, tag, implicit, description, plugin, validateId, onRename, onRemove }: StepHeaderProps) {
  const [draft, setDraft] = useState(id);
  const [seen, setSeen] = useState(id);
  if (seen !== id) {
    // El step seleccionado cambió (o se renombró): el borrador parte del id vigente.
    setSeen(id);
    setDraft(id);
  }
  const error = validateId(draft);
  const commit = () => {
    if (draft !== id && error === null) onRename(draft);
  };

  return (
    <header className="inspector-header">
      <h3 className="inspector-header__title">{id}</h3>
      <Field label="Id" error={error} hint="Único en todo el documento; sin «/».">
        {(control) => (
          <input
            {...control}
            type="text"
            value={draft}
            onChange={(e) => setDraft(e.target.value)}
            onBlur={commit}
            onKeyDown={(e) => {
              if (e.key === 'Enter') commit();
              if (e.key === 'Escape') setDraft(id);
            }}
          />
        )}
      </Field>
      <p className="inspector-header__tag">
        <code>{implicit ? `${tag} (implícito)` : tag}</code>
        {description && <span className="muted"> {description}</span>}
      </p>
      {plugin && (
        <p className="inspector-header__note muted">
          <span className="inspector-plugin" title={plugin.id}>
            Plugin
          </span>{' '}
          {plugin.id} {plugin.version} · <a href="#/installed">¿De dónde vienen estos pasos?</a>
        </p>
      )}
      <Button variant="danger" size="sm" onClick={onRemove}>
        Eliminar step
      </Button>
    </header>
  );
}
