// Sección «Plantillas» al final de la paleta (§10): las plantillas de la biblioteca, filtradas por el buscador común. Un clic (o
// Intro) abre el formulario de parámetros con el destino de la regla de inserción; arrastrar al lienzo lo abre con el hueco
// donde se suelta. Insertar copia los steps: el paquete no queda vinculado a la plantilla.
import { useId, useMemo } from 'react';
import type { LibraryItemDto } from '../../api/types';
import { setDraggedTemplate } from '../../shared/dnd';
import { useLibraryTemplates, usePackages, useTemplateUi } from '../../state';
import { matchesQuery } from './paletteModel';

function Item({ item, disabled, onInsert }: { item: LibraryItemDto; disabled: boolean; onInsert: (name: string) => void }) {
  const descriptionId = useId();
  const parameters = item.parameters?.length ?? 0;
  return (
    <li className="palette-item palette-cat--template">
      <button
        type="button"
        className="palette-item__button"
        draggable={!disabled}
        disabled={disabled}
        aria-describedby={descriptionId}
        onDragStart={(event) => setDraggedTemplate(event.dataTransfer, item.name)}
        onClick={() => onInsert(item.name)}
      >
        {item.name}
      </button>
      <p id={descriptionId} className="palette-item__description">
        {[item.description, `${item.steps ?? '?'} steps`, parameters > 0 ? `${parameters} parámetros` : null].filter(Boolean).join(' · ')}
      </p>
    </li>
  );
}

export function TemplateSection({ query }: { query: string }) {
  const { items, loading, error } = useLibraryTemplates();
  const { current } = usePackages();
  const { requestInsert } = useTemplateUi();
  const titleId = useId();
  const visible = useMemo(() => items.filter((i) => i.problems?.length === 0 || i.problems === undefined).filter((i) => matchesQuery(`${i.name} ${i.description ?? ''}`, query)), [items, query]);
  const disabled = !current || current.readOnly === true;

  return (
    <section className="palette-group palette-templates" aria-labelledby={titleId}>
      <h3 className="palette-group__title" id={titleId}>
        Plantillas
      </h3>
      {error && <p role="alert">{error}</p>}
      {!error && !loading && items.length === 0 && <p className="muted">La biblioteca no tiene plantillas. Guarda una desde el lienzo con «Guardar como plantilla…».</p>}
      {!error && items.length > 0 && visible.length === 0 && <p className="muted">Ninguna plantilla coincide con «{query}».</p>}
      {disabled && visible.length > 0 && <p className="muted">Abre un paquete (editable) para insertar plantillas.</p>}
      <ul className="palette-group__list" aria-label="Plantillas de la biblioteca">
        {visible.map((item) => (
          <Item key={item.name} item={item} disabled={disabled} onInsert={(name) => requestInsert(name)} />
        ))}
      </ul>
    </section>
  );
}
