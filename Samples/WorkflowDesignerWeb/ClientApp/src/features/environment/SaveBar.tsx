import { Button } from '../../shared/ui';
import type { SaveStatus } from './useEnvironmentEditor';

const STATUS_TEXT: Record<SaveStatus, string> = {
  saved: 'Guardado',
  dirty: 'Cambios sin guardar',
  saving: 'Guardando…',
  error: 'Error al guardar',
};

export interface SaveBarProps {
  status: SaveStatus;
  error: string | null;
  onSave: () => void;
  onDiscard: () => void;
}

export function SaveBar({ status, error, onSave, onDiscard }: SaveBarProps) {
  const pending = status === 'dirty' || status === 'error';
  return (
    <div className="env-savebar">
      <span className={`env-savebar__status env-savebar__status--${status}`} role="status" aria-label="Estado del entorno">
        {STATUS_TEXT[status]}
      </span>
      <Button variant="primary" size="sm" onClick={onSave} busy={status === 'saving'} disabled={!pending}>
        Guardar
      </Button>
      <Button size="sm" onClick={onDiscard} disabled={!pending}>
        Descartar cambios
      </Button>
      {error && (
        <pre className="env-savebar__error" role="alert">
          {error}
        </pre>
      )}
    </div>
  );
}
