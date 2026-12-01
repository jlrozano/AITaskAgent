import type { ReactNode } from 'react';

export interface EntityListItem {
  id: string;
  label: string;
  invalid?: boolean;
  /** Entrada que no es una entidad más (p. ej. los valores por defecto): se separa y se pinta distinta. */
  special?: boolean;
}

export interface EntityListProps {
  /** Nombre accesible de la lista. */
  label: string;
  items: EntityListItem[];
  selectedId: string | null;
  onSelect: (id: string) => void;
  emptyText: string;
  /** Botón de alta u otros controles bajo la lista. */
  footer?: ReactNode;
}

/** Lista maestra de un editor maestro/detalle. */
export function EntityList({ label, items, selectedId, onSelect, emptyText, footer }: EntityListProps) {
  return (
    <div className="env-list">
      {items.length === 0 ? (
        <p className="muted">{emptyText}</p>
      ) : (
        <ul aria-label={label}>
          {items.map((item) => (
            <li key={item.id} className={item.special ? 'env-list__special' : undefined}>
              <button type="button" className={`env-list__item${item.special ? ' env-list__item--special' : ''}`} aria-pressed={item.id === selectedId} onClick={() => onSelect(item.id)}>
                {item.label || '(sin nombre)'}
                {item.invalid && <span className="env-list__flag"> (con errores)</span>}
              </button>
            </li>
          ))}
        </ul>
      )}
      {footer}
    </div>
  );
}
